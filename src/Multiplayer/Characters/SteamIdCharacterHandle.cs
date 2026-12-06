using System;
using System.Collections.Generic;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Characters
{
    /// <summary>
    /// Closed failure reasons for canonical character lookup and continuation
    /// resumption. They deliberately contain no peer-controlled text.
    /// </summary>
    public enum CharacterHandleFailure
    {
        None,
        InvalidSteamId,
        SessionNotActive,
        SessionAlreadyActive,
        DifferentLocalActor,
        NotAdmitted,
        InvalidHandle,
        RegistryMismatch,
        SessionChanged,
        AdmissionChanged,
        CannotRevokeLocalActor,
        GenerationExhausted,
        NotLocalCharacter,
        LiveCharacterUnavailable,
        SaveCharacterUnavailable,
        MissingActorContext,
        ActorContextMismatch,
        ActorContextStackCorrupted,
        ActorContextWrongThread
    }

    /// <summary>
    /// Canonical durable identity for one Steam character. The handle is
    /// intentionally data-free: it never retains a gameplay object, inventory,
    /// profile, transport peer, session generation, or presentation avatar.
    /// Runtime admission incarnation belongs to a continuation, not this value.
    /// Only its creating registry can mint an instance.
    /// </summary>
    public sealed class SteamIdCharacterHandle :
        IEquatable<SteamIdCharacterHandle>
    {
        internal SteamIdCharacterHandle(
            ulong registryId,
            ulong steamId)
        {
            RegistryId = registryId;
            SteamId = steamId;
        }

        public ulong SteamId { get; }

        internal ulong RegistryId { get; }

        public bool Equals(SteamIdCharacterHandle other)
        {
            return !object.ReferenceEquals(other, null) &&
                   SteamId == other.SteamId;
        }

        public override bool Equals(object obj)
        {
            return Equals(obj as SteamIdCharacterHandle);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = CombineHash(hash, SteamId);
                return hash;
            }
        }

        public static bool operator ==(
            SteamIdCharacterHandle left,
            SteamIdCharacterHandle right)
        {
            if (object.ReferenceEquals(left, right))
                return true;
            return !object.ReferenceEquals(left, null) && left.Equals(right);
        }

        public static bool operator !=(
            SteamIdCharacterHandle left,
            SteamIdCharacterHandle right)
        {
            return !(left == right);
        }

        private static int CombineHash(int hash, ulong value)
        {
            unchecked
            {
                return (hash * 31) ^ (int)value ^ (int)(value >> 32);
            }
        }
    }

    /// <summary>
    /// An explicit, immutable continuation token for one canonical character
    /// handle. Resumption succeeds only while the same registry session and the
    /// same admission incarnation remain current. This token propagates identity
    /// only: it is repeatable and provides no mutation authority, operation
    /// receipt, character revision check, at-most-once guarantee, or thread
    /// dispatch. Mutation boundaries must enforce those separately.
    /// </summary>
    public sealed class CharacterHandleContinuation
    {
        internal CharacterHandleContinuation(
            SteamIdCharacterHandle handle,
            ulong registryId,
            ulong sessionGeneration,
            ulong admissionGeneration)
        {
            Handle = handle;
            RegistryId = registryId;
            SessionGeneration = sessionGeneration;
            AdmissionGeneration = admissionGeneration;
        }

        internal SteamIdCharacterHandle Handle { get; }

        public ulong SteamId => Handle.SteamId;
        public ulong SessionGeneration { get; }
        public ulong AdmissionGeneration { get; }

        internal ulong RegistryId { get; }

        public bool TryResume(
            SteamIdCharacterRegistry registry,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            if (registry == null)
            {
                handle = null;
                failure = CharacterHandleFailure.RegistryMismatch;
                return false;
            }

            return registry.TryResume(this, out handle, out failure);
        }

        /// <summary>
        /// Bind a parameterless delayed callback to this exact character. The
        /// callback receives the revalidated canonical handle; rejection is
        /// explicit and never substitutes another character. The returned action
        /// is intentionally repeatable and is not an authorization receipt.
        /// </summary>
        public Action Bind(
            SteamIdCharacterRegistry registry,
            Action<SteamIdCharacterHandle> callback,
            Action<CharacterHandleFailure> rejected = null)
        {
            if (registry == null)
                throw new ArgumentNullException(nameof(registry));
            if (callback == null)
                throw new ArgumentNullException(nameof(callback));

            return delegate
            {
                if (registry.TryResume(this, out SteamIdCharacterHandle handle,
                        out CharacterHandleFailure failure))
                {
                    callback(handle);
                    return;
                }

                rejected?.Invoke(failure);
            };
        }

        /// <summary>
        /// Bind a one-argument delayed callback without placing actor identity in
        /// ambient state. This can be composed repeatedly for nested callbacks.
        /// </summary>
        public Action<T> Bind<T>(
            SteamIdCharacterRegistry registry,
            Action<SteamIdCharacterHandle, T> callback,
            Action<CharacterHandleFailure> rejected = null)
        {
            if (registry == null)
                throw new ArgumentNullException(nameof(registry));
            if (callback == null)
                throw new ArgumentNullException(nameof(callback));

            return value =>
            {
                if (registry.TryResume(this, out SteamIdCharacterHandle handle,
                        out CharacterHandleFailure failure))
                {
                    callback(handle, value);
                    return;
                }

                rejected?.Invoke(failure);
            };
        }
    }

    /// <summary>
    /// Session-scoped binding registry for canonical Steam-ID handles. A handle
    /// remains the same durable identity across sessions, while leaving and
    /// re-entering mints a new opaque admission binding so stale continuations
    /// cannot target the returning character accidentally. Admission here is a
    /// structural binding only; callers must first authenticate the Steam lobby
    /// roster and must not treat registry membership as mutation authority.
    /// </summary>
    public sealed class SteamIdCharacterRegistry
    {
        private sealed class CurrentAdmission
        {
            public SteamIdCharacterHandle Handle;
            public ulong AdmissionGeneration;
        }

        private static long nextRegistryId;

        private readonly object sync = new object();
        private readonly Dictionary<ulong, SteamIdCharacterHandle>
            canonicalHandles =
            new Dictionary<ulong, SteamIdCharacterHandle>();
        private readonly Dictionary<ulong, CurrentAdmission> admissions =
            new Dictionary<ulong, CurrentAdmission>();
        private readonly ulong registryId;

        private ulong sessionGeneration;
        private ulong admissionGeneration;
        private ulong localSteamId;
        private bool sessionActive;

        public SteamIdCharacterRegistry()
        {
            long id = Interlocked.Increment(ref nextRegistryId);
            if (id == 0)
                id = Interlocked.Increment(ref nextRegistryId);
            registryId = unchecked((ulong)id);
        }

        public bool IsSessionActive
        {
            get
            {
                lock (sync)
                    return sessionActive;
            }
        }

        // Ending a session does not advance this stamp; a new admission does,
        // even if that replacement session has already ended again.
        internal ulong SessionGeneration
        {
            get { lock (sync) return sessionGeneration; }
        }

        public ulong LocalSteamId
        {
            get
            {
                lock (sync)
                    return localSteamId;
            }
        }

        public bool TryBeginSession(
            ulong localActorSteamId,
            out SteamIdCharacterHandle localHandle,
            out CharacterHandleFailure failure)
        {
            lock (sync)
            {
                localHandle = null;
                if (localActorSteamId == 0UL)
                {
                    failure = CharacterHandleFailure.InvalidSteamId;
                    return false;
                }
                if (sessionActive)
                {
                    failure = CharacterHandleFailure.SessionAlreadyActive;
                    return false;
                }
                if (!TryAdvanceGeneration(
                        ref sessionGeneration,
                        out failure))
                {
                    return false;
                }

                admissions.Clear();
                admissionGeneration = 0UL;
                localSteamId = localActorSteamId;
                sessionActive = true;
                if (!TryMintAdmission(localActorSteamId, out localHandle,
                        out failure))
                {
                    sessionActive = false;
                    localSteamId = 0UL;
                    admissions.Clear();
                    return false;
                }

                return true;
            }
        }

        public bool TryEnsureSession(
            ulong localActorSteamId,
            out SteamIdCharacterHandle localHandle,
            out CharacterHandleFailure failure)
        {
            lock (sync)
            {
                if (!sessionActive)
                    return TryBeginSession(
                        localActorSteamId,
                        out localHandle,
                        out failure);
                if (localActorSteamId == 0UL)
                {
                    localHandle = null;
                    failure = CharacterHandleFailure.InvalidSteamId;
                    return false;
                }
                if (localSteamId != localActorSteamId)
                {
                    localHandle = null;
                    failure = CharacterHandleFailure.DifferentLocalActor;
                    return false;
                }

                localHandle = admissions[localSteamId].Handle;
                failure = CharacterHandleFailure.None;
                return true;
            }
        }

        public void EndSession()
        {
            lock (sync)
            {
                admissions.Clear();
                localSteamId = 0UL;
                sessionActive = false;
            }
        }

        public bool TryAdmit(
            ulong actorSteamId,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            lock (sync)
            {
                handle = null;
                if (!sessionActive)
                {
                    failure = CharacterHandleFailure.SessionNotActive;
                    return false;
                }
                if (actorSteamId == 0UL)
                {
                    failure = CharacterHandleFailure.InvalidSteamId;
                    return false;
                }
                if (admissions.TryGetValue(
                        actorSteamId,
                        out CurrentAdmission current))
                {
                    handle = current.Handle;
                    failure = CharacterHandleFailure.None;
                    return true;
                }

                return TryMintAdmission(actorSteamId, out handle, out failure);
            }
        }

        public bool TryResolve(
            ulong actorSteamId,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            lock (sync)
            {
                handle = null;
                if (!sessionActive)
                {
                    failure = CharacterHandleFailure.SessionNotActive;
                    return false;
                }
                if (actorSteamId == 0UL)
                {
                    failure = CharacterHandleFailure.InvalidSteamId;
                    return false;
                }
                if (!admissions.TryGetValue(
                        actorSteamId,
                        out CurrentAdmission current))
                {
                    failure = CharacterHandleFailure.NotAdmitted;
                    return false;
                }

                handle = current.Handle;
                failure = CharacterHandleFailure.None;
                return true;
            }
        }

        public bool TryResolve(
            SteamIdCharacterHandle candidate,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            lock (sync)
                return TryResolveCanonical(candidate, out handle, out failure);
        }

        public bool TryRevoke(
            ulong actorSteamId,
            out CharacterHandleFailure failure)
        {
            lock (sync)
            {
                if (!sessionActive)
                {
                    failure = CharacterHandleFailure.SessionNotActive;
                    return false;
                }
                if (actorSteamId == 0UL)
                {
                    failure = CharacterHandleFailure.InvalidSteamId;
                    return false;
                }
                if (actorSteamId == localSteamId)
                {
                    failure = CharacterHandleFailure.CannotRevokeLocalActor;
                    return false;
                }
                if (!admissions.Remove(actorSteamId))
                {
                    failure = CharacterHandleFailure.NotAdmitted;
                    return false;
                }

                failure = CharacterHandleFailure.None;
                return true;
            }
        }

        public bool TryCapture(
            SteamIdCharacterHandle candidate,
            out CharacterHandleContinuation continuation,
            out CharacterHandleFailure failure)
        {
            lock (sync)
            {
                continuation = null;
                if (!TryResolveCanonical(candidate, out SteamIdCharacterHandle handle,
                        out failure))
                {
                    return false;
                }

                CurrentAdmission current = admissions[handle.SteamId];
                continuation = new CharacterHandleContinuation(
                    handle,
                    registryId,
                    sessionGeneration,
                    current.AdmissionGeneration);
                return true;
            }
        }

        public bool TryCaptureActorContext(
            SteamIdCharacterHandle candidate,
            out CharacterActorContext context,
            out CharacterHandleFailure failure)
        {
            context = null;
            if (!TryCapture(candidate, out CharacterHandleContinuation continuation,
                    out failure))
            {
                return false;
            }

            context = new CharacterActorContext(this, continuation);
            failure = CharacterHandleFailure.None;
            return true;
        }

        public bool TryResume(
            CharacterHandleContinuation continuation,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            lock (sync)
            {
                handle = null;
                if (continuation == null || continuation.Handle == null)
                {
                    failure = CharacterHandleFailure.InvalidHandle;
                    return false;
                }

                if (continuation.RegistryId != registryId)
                {
                    failure = CharacterHandleFailure.RegistryMismatch;
                    return false;
                }
                if (!sessionActive)
                {
                    failure = CharacterHandleFailure.SessionNotActive;
                    return false;
                }
                if (continuation.SessionGeneration != sessionGeneration)
                {
                    failure = CharacterHandleFailure.SessionChanged;
                    return false;
                }
                if (!admissions.TryGetValue(
                        continuation.SteamId,
                        out CurrentAdmission current))
                {
                    failure = CharacterHandleFailure.NotAdmitted;
                    return false;
                }
                if (!object.ReferenceEquals(
                        current.Handle,
                        continuation.Handle) ||
                    current.AdmissionGeneration !=
                        continuation.AdmissionGeneration)
                {
                    failure = CharacterHandleFailure.AdmissionChanged;
                    return false;
                }

                handle = current.Handle;
                failure = CharacterHandleFailure.None;
                return true;
            }
        }

        private bool TryMintAdmission(
            ulong actorSteamId,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            if (!TryAdvanceGeneration(
                    ref admissionGeneration,
                    out failure))
            {
                return false;
            }

            if (!canonicalHandles.TryGetValue(actorSteamId, out handle))
            {
                handle = new SteamIdCharacterHandle(
                    registryId,
                    actorSteamId);
                canonicalHandles.Add(actorSteamId, handle);
            }
            admissions.Add(
                actorSteamId,
                new CurrentAdmission
                {
                    Handle = handle,
                    AdmissionGeneration = admissionGeneration
                });
            failure = CharacterHandleFailure.None;
            return true;
        }

        private bool TryResolveCanonical(
            SteamIdCharacterHandle candidate,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            handle = null;
            if (candidate == null)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }
            if (candidate.RegistryId != registryId)
            {
                failure = CharacterHandleFailure.RegistryMismatch;
                return false;
            }
            if (!sessionActive)
            {
                failure = CharacterHandleFailure.SessionNotActive;
                return false;
            }
            if (!admissions.TryGetValue(
                    candidate.SteamId,
                    out CurrentAdmission current))
            {
                failure = CharacterHandleFailure.NotAdmitted;
                return false;
            }
            if (!object.ReferenceEquals(current.Handle, candidate))
            {
                failure = CharacterHandleFailure.AdmissionChanged;
                return false;
            }

            handle = current.Handle;
            failure = CharacterHandleFailure.None;
            return true;
        }

        private static bool TryAdvanceGeneration(
            ref ulong generation,
            out CharacterHandleFailure failure)
        {
            if (generation == ulong.MaxValue)
            {
                failure = CharacterHandleFailure.GenerationExhausted;
                return false;
            }

            generation++;
            failure = CharacterHandleFailure.None;
            return true;
        }
    }
}
