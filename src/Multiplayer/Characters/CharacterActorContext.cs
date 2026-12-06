using System;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Characters
{
    /// <summary>
    /// Immutable identity binding for synchronous actor-sensitive work. It
    /// captures one exact lobby/admission incarnation and the thread on which the
    /// work originated. It does not grant mutation authority or provide an
    /// operation receipt.
    /// </summary>
    public sealed class CharacterActorContext
    {
        private readonly SteamIdCharacterRegistry registry;
        private readonly CharacterHandleContinuation continuation;
        private readonly int originatingThreadId;

        internal CharacterActorContext(
            SteamIdCharacterRegistry registry,
            CharacterHandleContinuation continuation)
        {
            this.registry = registry;
            this.continuation = continuation;
            originatingThreadId = Thread.CurrentThread.ManagedThreadId;
        }

        public ulong SteamId => continuation.SteamId;
        public ulong SessionGeneration => continuation.SessionGeneration;
        public ulong AdmissionGeneration => continuation.AdmissionGeneration;

        /// <summary>
        /// Revalidate the exact character admission and enter it for the current
        /// synchronous call. Same-actor nesting is supported. Cross-actor nesting,
        /// stale admissions, cross-thread use, and a damaged scope stack fail
        /// closed instead of replacing the active actor.
        /// </summary>
        public bool TryEnter(
            out CharacterActorScope scope,
            out CharacterHandleFailure failure)
        {
            scope = null;
            if (Thread.CurrentThread.ManagedThreadId != originatingThreadId)
            {
                failure = CharacterHandleFailure.ActorContextWrongThread;
                return false;
            }

            if (!registry.TryResume(
                    continuation,
                    out SteamIdCharacterHandle handle,
                    out failure))
            {
                return false;
            }

            return CharacterActorScope.TryEnter(
                this,
                registry,
                continuation,
                handle,
                out scope,
                out failure);
        }

        /// <summary>
        /// Bind a delayed callback to this exact actor identity. The callback is
        /// entered only for its synchronous invocation and may be called more
        /// than once; authoritative mutations additionally require a one-shot
        /// operation continuation and receipt.
        /// </summary>
        public Action Bind(
            Action<SteamIdCharacterHandle> callback,
            Action<CharacterHandleFailure> rejected = null)
        {
            if (callback == null)
                throw new ArgumentNullException(nameof(callback));

            return delegate
            {
                if (!TryEnter(
                        out CharacterActorScope scope,
                        out CharacterHandleFailure failure))
                {
                    rejected?.Invoke(failure);
                    return;
                }

                using (scope)
                    callback(scope.Handle);
            };
        }

        /// <summary>
        /// Bind a one-argument delayed callback without changing its scheduling
        /// or replay semantics.
        /// </summary>
        public Action<T> Bind<T>(
            Action<SteamIdCharacterHandle, T> callback,
            Action<CharacterHandleFailure> rejected = null)
        {
            if (callback == null)
                throw new ArgumentNullException(nameof(callback));

            return value =>
            {
                if (!TryEnter(
                        out CharacterActorScope scope,
                        out CharacterHandleFailure failure))
                {
                    rejected?.Invoke(failure);
                    return;
                }

                using (scope)
                    callback(scope.Handle, value);
            };
        }

        internal bool TryResume(
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            if (Thread.CurrentThread.ManagedThreadId != originatingThreadId)
            {
                failure = CharacterHandleFailure.ActorContextWrongThread;
                return false;
            }

            return registry.TryResume(continuation, out handle, out failure);
        }

        /// <summary>
        /// Compare two independently captured contexts for the same exact live
        /// admission. Steam IDs and generation values alone are insufficient:
        /// registry identity and the resumed canonical handle must also match.
        /// </summary>
        internal bool IsSameCurrentAdmissionAs(CharacterActorContext other)
        {
            if (other == null || !ReferenceEquals(registry, other.registry) ||
                continuation.RegistryId != other.continuation.RegistryId ||
                continuation.SteamId != other.continuation.SteamId ||
                continuation.SessionGeneration != other.continuation.SessionGeneration ||
                continuation.AdmissionGeneration != other.continuation.AdmissionGeneration ||
                !TryResume(out SteamIdCharacterHandle left, out _) ||
                !other.TryResume(out SteamIdCharacterHandle right, out _))
            {
                return false;
            }

            return ReferenceEquals(left, right) &&
                   left.SteamId == right.SteamId;
        }
    }

    /// <summary>
    /// Thread-local, strictly nested actor identity scope. Callers must dispose
    /// the returned scope in a finally block (or with using). A malformed disposal
    /// poisons and clears the ambient stack so later work cannot inherit a stale
    /// actor accidentally.
    /// </summary>
    public sealed class CharacterActorScope : IDisposable
    {
        private sealed class Frame
        {
            public CharacterActorContext Context;
            public SteamIdCharacterRegistry Registry;
            public CharacterHandleContinuation Continuation;
            public SteamIdCharacterHandle Handle;
            public Frame Parent;
            public int ThreadId;
            public volatile bool Poisoned;
            public bool DisposeRequested;
        }

        [ThreadStatic]
        private static Frame current;

        private readonly Frame frame;
        private int disposed;

        private CharacterActorScope(Frame frame)
        {
            this.frame = frame;
        }

        public SteamIdCharacterHandle Handle => frame.Handle;
        public ulong SteamId => frame.Handle.SteamId;

        public static bool TryGetCurrent(
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            Frame active = current;
            if (active == null)
            {
                failure = CharacterHandleFailure.MissingActorContext;
                return false;
            }
            if (!TryValidateFrame(active, out handle, out failure))
            {
                // Keep the invalid frame chain installed as a rejection barrier
                // until its original scopes unwind. Clearing it here makes the
                // next lookup look like a genuinely absent context, which can
                // accidentally authorize a local fallback during the same
                // rejected callback stack.
                Poison(active);
                return false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

        public static bool IsCurrentActor(SteamIdCharacterHandle expected)
        {
            return expected != null &&
                   TryGetCurrent(
                       out SteamIdCharacterHandle currentHandle,
                       out CharacterHandleFailure _) &&
                   object.ReferenceEquals(expected, currentHandle);
        }

        internal static bool TryEnter(
            CharacterActorContext context,
            SteamIdCharacterRegistry registry,
            CharacterHandleContinuation continuation,
            SteamIdCharacterHandle handle,
            out CharacterActorScope scope,
            out CharacterHandleFailure failure)
        {
            scope = null;
            Frame parent = current;
            if (parent != null)
            {
                if (!TryValidateFrame(
                        parent,
                        out SteamIdCharacterHandle parentHandle,
                        out CharacterHandleFailure _))
                {
                    Poison(parent);
                    failure =
                        CharacterHandleFailure.ActorContextStackCorrupted;
                    return false;
                }
                if (!object.ReferenceEquals(parent.Registry, registry) ||
                    !object.ReferenceEquals(parentHandle, handle))
                {
                    failure = CharacterHandleFailure.ActorContextMismatch;
                    return false;
                }
            }

            var frame = new Frame
            {
                Context = context,
                Registry = registry,
                Continuation = continuation,
                Handle = handle,
                Parent = parent,
                ThreadId = Thread.CurrentThread.ManagedThreadId
            };
            current = frame;
            scope = new CharacterActorScope(frame);
            failure = CharacterHandleFailure.None;
            return true;
        }

        public void Dispose()
        {
            if (Thread.CurrentThread.ManagedThreadId != frame.ThreadId)
            {
                // The foreign thread may taint this admission, but it cannot
                // consume the owner thread's structured cleanup. Otherwise the
                // owner would retain a poisoned thread-static frame until a
                // later actor lookup happened to discover it.
                frame.Poisoned = true;
                return;
            }

            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            frame.DisposeRequested = true;
            if (!object.ReferenceEquals(current, frame))
            {
                // Preserve the chain while out-of-order frames unwind. A frame
                // whose Dispose was already requested is popped when descendants
                // above it are eventually disposed.
                Poison(current ?? frame);
                Poison(frame);
                TrimDisposedFrames();
                return;
            }

            PopCurrentFrame();
        }

        private static bool TryValidateFrame(
            Frame frame,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            if (frame == null || frame.Poisoned ||
                frame.ThreadId != Thread.CurrentThread.ManagedThreadId)
            {
                failure = CharacterHandleFailure.ActorContextStackCorrupted;
                return false;
            }
            if (!frame.Context.TryResume(out handle, out failure))
                return false;
            if (!object.ReferenceEquals(handle, frame.Handle))
            {
                handle = null;
                failure = CharacterHandleFailure.ActorContextStackCorrupted;
                return false;
            }

            return true;
        }

        private static void Poison(Frame frame)
        {
            while (frame != null)
            {
                frame.Poisoned = true;
                frame = frame.Parent;
            }
        }

        private static void PopCurrentFrame()
        {
            Frame popped = current;
            if (popped == null)
                return;
            current = popped.Parent;
            popped.Parent = null;
            popped.Poisoned = true;
            TrimDisposedFrames();
        }

        private static void TrimDisposedFrames()
        {
            while (current != null && current.DisposeRequested)
            {
                Frame popped = current;
                current = popped.Parent;
                popped.Parent = null;
                popped.Poisoned = true;
            }
        }
    }
}
