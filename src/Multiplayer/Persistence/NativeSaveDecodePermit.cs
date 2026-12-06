using System;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// A process-wide, nonreentrant, one-call allowance for the online native
    /// GameSave decoder. The caller reserves it before pure preflight and binds
    /// it to the exact input object and its captured attempt fence.
    /// </summary>
    internal sealed class NativeSaveDecodePermit : IDisposable
    {
        private enum Stage
        {
            Preflight,
            Ready,
            Consumed,
            Completed,
            Closed
        }

        private static readonly object Sync = new object();
        private static NativeSaveDecodePermit active;

        /// <summary>
        /// Called once for each granted permit, after its preflight passed and
        /// immediately before the native decode it allows, on the thread that
        /// asked for the permit (every caller is on the main thread today). The
        /// transport sets it to announce a loading hold to the members it probes,
        /// because the decode and the native load after it can keep the main
        /// thread from servicing packets; the preflight before it is not covered.
        /// An exception from it is contained here, so the hook can never refuse
        /// or break a decode.
        /// </summary>
        internal static Action BeforeNativeDecode { get; set; }

        private readonly object input;
        private readonly Func<bool> isCurrent;
        private readonly int ownerThreadId;
        private Stage stage;
        private object result;
        private bool disposed;

        private NativeSaveDecodePermit(object input, Func<bool> isCurrent)
        {
            this.input = input;
            this.isCurrent = isCurrent;
            ownerThreadId = Thread.CurrentThread.ManagedThreadId;
            stage = Stage.Preflight;
        }

        internal static bool TryBegin(object input, Func<bool> isCurrent,
            Func<bool> preflight, out NativeSaveDecodePermit permit, out string error)
            => TryBegin(input, isCurrent, preflight, true, out permit, out error);

        /// <summary>
        /// The same permit with the loading-hold announcement under the caller's
        /// control. A caller that only preflights bytes and never decodes them (a
        /// save being published) has no decode to announce, so it asks for none.
        /// Every other behavior, the exclusion and both fences included, is
        /// identical.
        /// </summary>
        internal static bool TryBegin(object input, Func<bool> isCurrent,
            Func<bool> preflight, bool announceLoadingHold,
            out NativeSaveDecodePermit permit, out string error)
        {
            permit = null;
            error = "native save decode permit is unavailable";
            if (input == null || isCurrent == null || preflight == null)
            {
                error = "native save decode permit has no exact input or currentness fence";
                return false;
            }

            var candidate = new NativeSaveDecodePermit(input, isCurrent);
            lock (Sync)
            {
                if (active != null)
                {
                    error = "another native save decode or preflight is already active";
                    return false;
                }
                active = candidate;
            }

            try
            {
                // Each refusal names its own check, so a caller can tell a fence that was
                // already stale from a preflight that refused and from a fence lost meanwhile.
                if (!candidate.IsCurrent())
                {
                    candidate.Dispose();
                    error = "the captured attempt fence was not current before the preflight";
                    return false;
                }
                if (!preflight())
                {
                    candidate.Dispose();
                    error = "the preflight refused";
                    return false;
                }
                if (!candidate.IsCurrent())
                {
                    candidate.Dispose();
                    error = "the captured attempt fence was lost during the preflight";
                    return false;
                }

                lock (Sync)
                {
                    if (!ReferenceEquals(active, candidate) || candidate.stage != Stage.Preflight ||
                        candidate.disposed)
                    {
                        error = "native save decode permit changed during preflight";
                        candidate.Dispose();
                        return false;
                    }
                    candidate.stage = Stage.Ready;
                }

                if (announceLoadingHold) NotifyBeforeNativeDecode();
                permit = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                candidate.Dispose();
                error = "the preflight threw before native decoding (" +
                    exception.GetType().Name + ": " + Brief(exception.Message) + ")";
                return false;
            }
        }

        private static string Brief(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string clean = text.Replace('\r', ' ').Replace('\n', ' ');
            return clean.Length > 80 ? clean.Substring(0, 80) : clean;
        }

        private static void NotifyBeforeNativeDecode()
        {
            Action hook = BeforeNativeDecode;
            if (hook == null)
                return;
            try
            {
                hook();
            }
            catch (Exception)
            {
                // A best-effort side channel: the decode it precedes goes on.
            }
        }

        /// <summary>Consume the one ready permit from the exact native argument.</summary>
        internal static bool TryConsume(object decoderInput, out string error)
        {
            error = "online native GameSave decoding has no admitted ingress permit";
            NativeSaveDecodePermit candidate;
            lock (Sync)
            {
                candidate = active;
                if (candidate == null || candidate.disposed || candidate.stage != Stage.Ready ||
                    candidate.ownerThreadId != Thread.CurrentThread.ManagedThreadId ||
                    !ReferenceEquals(candidate.input, decoderInput))
                    return false;
                // Consume before evaluating the fence so reentrant native calls
                // cannot reuse this allowance during callbacks.
                candidate.stage = Stage.Consumed;
            }

            if (!candidate.IsCurrent())
            {
                candidate.Close();
                error = "native save decode permit lost its captured attempt fence";
                return false;
            }

            error = string.Empty;
            return true;
        }

        internal bool TryComplete(object decodedSave, out string error)
        {
            error = "native save decoder did not return an admitted result";
            if (decodedSave == null || ownerThreadId != Thread.CurrentThread.ManagedThreadId ||
                !IsCurrent())
            {
                Close();
                return false;
            }

            lock (Sync)
            {
                if (!ReferenceEquals(active, this) || disposed || stage != Stage.Consumed)
                    return false;
                result = decodedSave;
                stage = Stage.Completed;
            }

            error = string.Empty;
            return true;
        }

        internal bool CompletedWith(object decodedSave)
        {
            lock (Sync)
                return !disposed && stage == Stage.Completed && ReferenceEquals(result, decodedSave);
        }

        private bool IsCurrent()
        {
            try { return isCurrent(); }
            catch { return false; }
        }

        private void Close()
        {
            lock (Sync)
            {
                if (disposed) return;
                disposed = true;
                stage = Stage.Closed;
                result = null;
                if (ReferenceEquals(active, this)) active = null;
            }
        }

        public void Dispose() => Close();
    }
}
