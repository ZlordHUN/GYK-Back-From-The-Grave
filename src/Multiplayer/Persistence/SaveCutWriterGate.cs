using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Process-wide writer gate for one active stopped-save cut. While a cut is
    /// open, an ordinary manual, autosave or teardown writer must not cross it;
    /// only the cut owner's own writer scope may run. A cut that seals or aborts
    /// releases the gate, and a crashed process loses the in-memory activation
    /// with the rest of the session.
    /// <para>
    /// A host checkpoint outlives its cut: from the seal on it publishes and then
    /// materializes the native slot with the gate free. While such a checkpoint
    /// is in flight, or committed but not yet materialized, the checkpoint
    /// service registers a hold here, and an ordinary writer is refused exactly as
    /// it is during a cut. With no hold registered (the setting is off) the gate
    /// behaves as it always has.
    /// </para>
    /// </summary>
    internal static class SaveCutWriterGate
    {
        private static readonly object Sync = new object();
        private static object activeOwner;
        private static Func<bool> checkpointHold;
        private static Action writerRefusedNotice;

        [ThreadStatic]
        private static int writerDepth;

        [ThreadStatic]
        private static object writerOwner;

        internal static bool TryActivate(object owner)
        {
            if (owner == null) return false;
            lock (Sync)
            {
                if (activeOwner != null) return false;
                activeOwner = owner;
                return true;
            }
        }

        internal static void Release(object owner)
        {
            if (owner == null) return;
            lock (Sync)
            {
                if (ReferenceEquals(activeOwner, owner)) activeOwner = null;
            }
        }

        internal static bool IsActive
        {
            get { lock (Sync) return activeOwner != null; }
        }

        /// <summary>
        /// Admits the cut owner's own writer on this call stack. A refused owner
        /// or an inactive gate returns false and leaves the depth unchanged.
        /// </summary>
        internal static bool TryEnterOwnerWriter(object owner)
        {
            if (owner == null) return false;
            lock (Sync)
            {
                if (activeOwner == null || !ReferenceEquals(activeOwner, owner))
                    return false;
                if (writerDepth > 0 && !ReferenceEquals(writerOwner, owner))
                    return false;
                writerOwner = owner;
                writerDepth++;
            }
            return true;
        }

        internal static void ExitOwnerWriter(object owner)
        {
            if (owner == null || writerDepth <= 0 ||
                !ReferenceEquals(writerOwner, owner)) return;
            writerDepth--;
            if (writerDepth == 0) writerOwner = null;
        }

        internal static bool IsWriterAllowed
        {
            get
            {
                Func<bool> hold;
                lock (Sync)
                {
                    if (activeOwner != null)
                        return writerDepth > 0 && ReferenceEquals(writerOwner, activeOwner);
                    hold = checkpointHold;
                }
                return hold == null || !IsHeld(hold);
            }
        }

        /// <summary>
        /// True while a registered host checkpoint is in flight or committed and
        /// not yet materialized. It is read outside the gate's lock, so the
        /// provider may take its own locks.
        /// </summary>
        internal static bool IsCheckpointHeld
        {
            get
            {
                Func<bool> hold;
                lock (Sync) hold = checkpointHold;
                return hold != null && IsHeld(hold);
            }
        }

        /// <summary>
        /// Registers (or, with null, clears) the one host checkpoint hold: a
        /// provider that answers whether a checkpoint is in flight or owes its
        /// native slot. A provider that throws holds, because a writer must never
        /// cross a checkpoint whose state cannot be read.
        /// </summary>
        internal static void SetCheckpointHold(Func<bool> isHeld)
        {
            lock (Sync) checkpointHold = isHeld;
        }

        /// <summary>Clears the hold only if <paramref name="owner"/> is the registered one.</summary>
        internal static void ClearCheckpointHold(Func<bool> owner)
        {
            if (owner == null) return;
            lock (Sync)
            {
                if (ReferenceEquals(checkpointHold, owner)) checkpointHold = null;
            }
        }

        /// <summary>
        /// Registers (or clears) the visible notice shown when an ordinary writer
        /// is refused because of the checkpoint hold. The notice is shown only for
        /// that cause, never for a plain stopped-save cut.
        /// </summary>
        internal static void SetWriterRefusedNotice(Action notice)
        {
            lock (Sync) writerRefusedNotice = notice;
        }

        /// <summary>
        /// Called by an ordinary writer's refusal branch. It tells the player, once
        /// per refusal, that a host checkpoint is why; it never throws and never
        /// changes whether the writer is refused.
        /// </summary>
        internal static void NoteWriterRefused()
        {
            Func<bool> hold;
            Action notice;
            lock (Sync)
            {
                hold = checkpointHold;
                notice = writerRefusedNotice;
            }
            if (hold == null || notice == null || !IsHeld(hold)) return;
            try { notice(); }
            catch (Exception) { }
        }

        private static bool IsHeld(Func<bool> hold)
        {
            try { return hold(); }
            catch (Exception) { return true; }
        }
    }
}
