using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Keeps repeated storage checks from costing disk time every call.
    /// <para>
    /// Currentness checks (campaign head, native save receipt, committed head)
    /// take file leases, reread the store and hash whole save files. Gameplay
    /// and join code ask them per message and inside loops, and the cost froze
    /// the host for seconds at a time. This class supplies the hooks the store
    /// code calls; the store code stays free of Unity and of this class, so the
    /// harnesses compile it unchanged and, with the hooks unset, run every
    /// check in full.
    /// </para>
    /// <list type="bullet">
    /// <item>Memo stamp: a positive currentness answer is reused only within
    /// one Unity main-thread frame, and only while no store write and no
    /// native save write has happened since. A check's own maintenance writes
    /// do not count (see OnStoreWrite). Negative answers are never
    /// reused.</item>
    /// <item>Verified-file gate: a file that passed an exact check (content
    /// hash, or a durable reaffirm) is not checked again while its length and
    /// write time are unchanged and this process has not written it. A hashed
    /// file written in the last two seconds is not kept, so a coarse file
    /// clock cannot hide a rewrite.</item>
    /// <item>Lease watch: logs the call stack, a few times per run, when one
    /// frame takes many store leases, so the next hot caller shows up in the
    /// first log instead of as a freeze.</item>
    /// </list>
    /// </summary>
    internal static class PersistenceHotPathCache
    {
        private const int MaxVerifiedEntries = 512;
        private const long RecentWriteTicks = 2 * TimeSpan.TicksPerSecond;
        private const int LeaseWatchThreshold = 40;
        private const int MaxLeaseWatchStacks = 40;
        private const int MaxLeaseWatchLogs = 12;

        private static readonly object Sync = new object();
        private static readonly Dictionary<string, VerifiedEntry> verified =
            new Dictionary<string, VerifiedEntry>(PathComparer());

        // Main thread only.
        private static object stamp;
        private static int stampFrame = -1;
        private static long stampGeneration = -1;

        // Main thread only.
        private static int leaseFrame = -1;
        private static int leaseCount;
        private static int leaseStacksTaken;
        private static int leaseLogsWritten;
        private static readonly HashSet<string> leaseSignatures = new HashSet<string>();

        private static bool installed;

        private sealed class VerifiedEntry
        {
            internal string Identity;
            internal long Length;
            internal long WriteTicks;
        }

        /// <summary>
        /// Connects the hooks. Call once on the Unity main thread after the
        /// main thread is recorded (SessionLogContext.InitializeProcess).
        /// </summary>
        internal static void Install()
        {
            if (installed) return;
            installed = true;
            CampaignOperationBinding.MemoStampSource = CurrentStamp;
            CampaignOperationBinding.MemoCheckScope = EnterCheck;
            CheckpointNativeMaterializationReadReceipt.MemoStampSource = CurrentStamp;
            CheckpointNativeMaterializationReadReceipt.MemoCheckScope = EnterCheck;
            CheckpointCommittedSnapshot.MemoStampSource = CurrentStamp;
            CheckpointCommittedSnapshot.MemoCheckScope = EnterCheck;
            CheckpointNativeMaterializationStore.VerifiedFileGate = VerifiedFileGate;
            CheckpointStagingStore.VerifiedFileGate = VerifiedFileGate;
            CheckpointPublicationStore.VerifiedFileGate = VerifiedFileGate;
            CheckpointRevisionIndexStore.VerifiedFileGate = VerifiedFileGate;
            CheckpointPublicationStore.LocalWriteObserver = OnStoreWrite;
            CheckpointPublicationDurability.WriteObserver = OnStoreWrite;
            CheckpointPublicationLease.LeaseAcquiredObserver = OnLeaseAcquired;
        }

        /// <summary>
        /// The token a memo keeps: the same object for the whole main-thread
        /// frame while no store write happens; a new one after any write or in
        /// the next frame. Null off the main thread, so nothing is kept there.
        /// </summary>
        internal static object CurrentStamp()
        {
            if (!CheckpointNativeCaptureGate.IsUnityMainThread) return null;
            int frame;
            try { frame = UnityEngine.Time.frameCount; }
            catch (Exception) { return null; }
            long generation = CheckpointPublicationStore.DurableWriteGeneration;
            if (stamp == null || frame != stampFrame || generation != stampGeneration)
            {
                stamp = new object();
                stampFrame = frame;
                stampGeneration = generation;
            }
            return stamp;
        }

        /// <summary>
        /// Runs <paramref name="verify"/> unless this exact file already passed
        /// the same check (<paramref name="identity"/>) and is unchanged since.
        /// A content check records the file only if it did not change while it
        /// was read; a reaffirm (<paramref name="stampAfter"/>) records the file
        /// it just wrote. A failed check forgets the file.
        /// </summary>
        internal static bool VerifiedFileGate(string path, string identity,
            bool stampAfter, Func<bool> verify)
        {
            if (verify == null) return false;
            string key = TryNormalize(path);
            if (key == null || string.IsNullOrEmpty(identity)) return verify();

            bool haveBefore = TryStat(key, out long beforeLength, out long beforeTicks);
            if (haveBefore)
            {
                lock (Sync)
                {
                    if (verified.TryGetValue(key, out VerifiedEntry entry) &&
                        string.Equals(entry.Identity, identity, StringComparison.Ordinal) &&
                        entry.Length == beforeLength && entry.WriteTicks == beforeTicks)
                        return true;
                }
            }

            bool passed = verify();
            if (!passed)
            {
                lock (Sync) verified.Remove(key);
                return false;
            }

            if (!TryStat(key, out long afterLength, out long afterTicks)) return true;
            // A content check keeps only a file that did not change while it
            // was read and was not written in the last two seconds. A reaffirm
            // has just written the file itself, and its identity carries the
            // exact bytes, which the caller reads again on every call.
            if (!stampAfter && (!haveBefore || afterLength != beforeLength ||
                    afterTicks != beforeTicks ||
                    DateTime.UtcNow.Ticks - afterTicks < RecentWriteTicks)) return true;

            lock (Sync)
            {
                if (verified.Count >= MaxVerifiedEntries) verified.Clear();
                verified[key] = new VerifiedEntry
                {
                    Identity = identity,
                    Length = afterLength,
                    WriteTicks = afterTicks
                };
            }
            return true;
        }

        /// <summary>
        /// A store write (a durable rename or replacement by any store, or a
        /// create or delete through the store's file adapter), noted before and
        /// after: the file is forgotten, and the store counts as changed unless
        /// this thread is inside a currentness check. A check's own writes are
        /// maintenance that keeps the answer it is computing (a same-bytes
        /// reaffirm, a missing index written from verified content); counting
        /// them voided the check's memo every call, and the host froze again for
        /// 4-10 s in the inventory capture. Head and selection replacements
        /// count always (CheckpointPublicationStore.NoteDurableWrite is called
        /// for them directly), as do writes on other threads.
        /// </summary>
        private static void OnStoreWrite(string path)
        {
            if (checkDepth == 0) CheckpointPublicationStore.NoteDurableWrite();
            Forget(path);
        }

        [ThreadStatic] private static int checkDepth;

        /// <summary>Opens the scope one currentness check runs in.</summary>
        internal static IDisposable EnterCheck() => new CheckScope();

        private sealed class CheckScope : IDisposable
        {
            private readonly int thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            private bool disposed;

            internal CheckScope() { checkDepth++; }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (thread == System.Threading.Thread.CurrentThread.ManagedThreadId &&
                    checkDepth > 0)
                    checkDepth--;
            }
        }

        /// <summary>A write through the store's file adapter: forget that file.</summary>
        internal static void Forget(string path)
        {
            string key = TryNormalize(path);
            if (key == null) return;
            lock (Sync) verified.Remove(key);
        }

        /// <summary>
        /// The game writes or deletes a native save: every kept answer is
        /// dropped, since a receipt covers the native files.
        /// </summary>
        internal static void NoteNativeSaveWrite()
        {
            CheckpointPublicationStore.NoteDurableWrite();
            lock (Sync) verified.Clear();
        }

        private static void OnLeaseAcquired()
        {
            if (!CheckpointNativeCaptureGate.IsUnityMainThread) return;
            int frame;
            try { frame = UnityEngine.Time.frameCount; }
            catch (Exception) { return; }
            if (frame != leaseFrame)
            {
                leaseFrame = frame;
                leaseCount = 0;
            }
            if (++leaseCount != LeaseWatchThreshold) return;
            if (leaseStacksTaken >= MaxLeaseWatchStacks ||
                leaseLogsWritten >= MaxLeaseWatchLogs) return;
            leaseStacksTaken++;

            string stack = TrimStack(Environment.StackTrace);
            if (!leaseSignatures.Add(stack)) return;
            leaseLogsWritten++;
            CoopMod.Logger.LogWarning(
                $"[DiskWatch] {LeaseWatchThreshold} store leases in one frame; " +
                "a storage check is running inside a loop or per message. Caller:\n" + stack);
        }

        private static string TrimStack(string stack)
        {
            if (string.IsNullOrEmpty(stack)) return "(no stack)";
            var sb = new StringBuilder();
            int kept = 0;
            foreach (string raw in stack.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 ||
                    line.Contains("System.Environment") ||
                    line.Contains("PersistenceHotPathCache") ||
                    line.Contains("NotifyLeaseAcquired")) continue;
                // Drop file and IL offsets so the same caller dedupes.
                int at = line.IndexOf(" [0x", StringComparison.Ordinal);
                if (at > 0) line = line.Substring(0, at);
                int inFile = line.IndexOf(" in ", StringComparison.Ordinal);
                if (inFile > 0) line = line.Substring(0, inFile);
                sb.Append("  ").Append(line).Append('\n');
                if (++kept >= 28) break;
            }
            return sb.ToString();
        }

        private static string TryNormalize(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try { return Path.GetFullPath(path); }
            catch (Exception) { return null; }
        }

        private static bool TryStat(string path, out long length, out long writeTicks)
        {
            length = 0;
            writeTicks = 0;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return false;
                length = info.Length;
                writeTicks = info.LastWriteTimeUtc.Ticks;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static StringComparer PathComparer() =>
            Path.DirectorySeparatorChar == '\\'
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
    }

    /// <summary>
    /// The game's own save writes and slot deletes change native save files
    /// that a receipt covers; they drop every kept answer before and after.
    /// </summary>
    [HarmonyPatch]
    internal static class PersistenceHotPathNativeSavePatches
    {
        [HarmonyPatch(typeof(PlatformSpecific), "SaveSlotInfoAndData")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void SaveSlotInfoAndData_Prefix() => Note();

        [HarmonyPatch(typeof(PlatformSpecific), "SaveSlotInfoAndData")]
        [HarmonyFinalizer]
        private static Exception SaveSlotInfoAndData_Finalizer(Exception __exception)
        {
            Note();
            return __exception;
        }

        [HarmonyPatch(typeof(PlatformSpecific), nameof(PlatformSpecific.DeleteSlot))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void DeleteSlot_Prefix() => Note();

        [HarmonyPatch(typeof(PlatformSpecific), nameof(PlatformSpecific.DeleteSlot))]
        [HarmonyFinalizer]
        private static Exception DeleteSlot_Finalizer(Exception __exception)
        {
            Note();
            return __exception;
        }

        private static void Note()
        {
            try { PersistenceHotPathCache.NoteNativeSaveWrite(); }
            catch (Exception) { }
        }
    }
}
