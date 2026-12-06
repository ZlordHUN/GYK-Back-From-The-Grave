using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// One durable, process-independent claim on a native save slot ID.
    /// <para>
    /// A claim is a marker containing a random owner token, created with
    /// <see cref="FileMode.CreateNew"/>, which is the atomic collision boundary
    /// between cooperating processes. It is deliberately retained after a
    /// failed, cancelled or uncertain native write: burning the ID is safer
    /// than handing the same slot to a second writer. The claim covers the
    /// first write and every later overwrite of the same slot because the
    /// marker is never removed while that slot exists.
    /// </para>
    /// <para>
    /// A claim constrains only callers of this contract. It cannot stop a native
    /// or third-party writer that ignores the marker, so a claimed slot must
    /// still be revalidated before its content is treated as this session's own.
    /// </para>
    /// </summary>
    internal static class ExclusiveSaveSlotClaim
    {
        /// <summary>The existing manual-save reservation marker suffix.</summary>
        internal const string MarkerSuffix = ".gyk-coop-reservation";
        /// <summary>The numeric namespace used by other multiplayer saves.</summary>
        internal const string CoopSlotNamespace = "coop_";
        /// <summary>The highest coop_N number the native allocator will offer.</summary>
        internal const int MaximumCoopSlotNumber = 1000;

        internal enum Result
        {
            /// <summary>This call created the marker and owns the slot.</summary>
            Claimed,

            /// <summary>Another writer already holds the slot; choose another one.</summary>
            AlreadyClaimed
        }

        /// <summary>
        /// Opaque proof of one successful claim. It is tied to the canonical
        /// native folder, namespace, number, and random owner token written to
        /// the marker. An empty legacy marker still occupies the ID but cannot
        /// be used as proof by a redirected overwrite.
        /// </summary>
        internal sealed class Receipt
        {
            internal readonly string folder;
            internal readonly string prefix;
            internal readonly int number;
            internal readonly string ownerToken;

            internal Receipt(string folder, string prefix, int number,
                string ownerToken)
            {
                this.folder = folder;
                this.prefix = prefix;
                this.number = number;
                this.ownerToken = ownerToken;
            }
        }

#if SAVE_SLOT_CLAIM_TEST_SEAM
        // Compiled only by the portable test harness, which defines the symbol.
        // Production builds contain neither this field nor any call to the
        // notification method, so a claim has no callback path.
        internal static Action<string> OperationObserverForTesting;
#endif

        [System.Diagnostics.Conditional("SAVE_SLOT_CLAIM_TEST_SEAM")]
        private static void NotifyOperationForTesting(string operation)
        {
#if SAVE_SLOT_CLAIM_TEST_SEAM
            OperationObserverForTesting?.Invoke(operation);
#endif
        }

        /// <summary>
        /// The custody of one slot name that the native <c>GetNewSlotFilename</c>
        /// allocator has just claimed. The game receives only the name, so the
        /// receipt that proves this attempt's claim travels here instead, to the
        /// one native slot-writer entry that follows the allocation on the same
        /// call stack. That entry takes the pending offer whether or not it uses
        /// it, so an offer never outlives the writer it was made for and a
        /// matching filename alone never proves ownership: the entry must also
        /// present the same thread, folder and save context, and the receipt must
        /// still be held.
        /// </summary>
        internal sealed class AllocationOffer
        {
            internal readonly string Folder;
            internal readonly string Prefix;
            internal readonly int Number;
            internal readonly Receipt Claim;
            internal readonly int ThreadId;
            internal readonly bool MultiplayerSaveMode;
            internal readonly bool MultiplayerSaveContext;

            internal AllocationOffer(string folder, string prefix, int number,
                Receipt claim, int threadId, bool multiplayerSaveMode,
                bool multiplayerSaveContext)
            {
                Folder = folder;
                Prefix = prefix;
                Number = number;
                Claim = claim;
                ThreadId = threadId;
                MultiplayerSaveMode = multiplayerSaveMode;
                MultiplayerSaveContext = multiplayerSaveContext;
            }

            internal string Filename =>
                Prefix + Number.ToString(CultureInfo.InvariantCulture);

            /// <summary>
            /// Whether this offer was made for the writer entry naming exactly
            /// this slot, in this namespace, on this thread.
            /// </summary>
            internal bool IsFor(string filename, string prefix, int number) =>
                Claim != null && number == Number &&
                string.Equals(prefix, Prefix, StringComparison.Ordinal) &&
                string.Equals(filename, Filename, StringComparison.Ordinal) &&
                System.Threading.Thread.CurrentThread.ManagedThreadId == ThreadId;

            /// <summary>Whether the receipt still matches the marker in this folder.</summary>
            internal bool IsHeld(string folder) =>
                ExclusiveSaveSlotClaim.IsHeld(Claim, folder, Prefix, Number);
        }

        private static readonly object AllocationSync = new object();
        private static AllocationOffer pendingAllocation;

        /// <summary>
        /// Offers the receipt of a name the native allocator just claimed to the
        /// next native slot-writer entry. A newer allocation replaces an unused
        /// older one; a claim without a receipt offers nothing.
        /// </summary>
        internal static void PublishAllocation(string folder, string prefix,
            int number, Receipt claim, bool multiplayerSaveMode,
            bool multiplayerSaveContext)
        {
            lock (AllocationSync)
            {
                pendingAllocation = claim == null ? null : new AllocationOffer(
                    folder, prefix, number, claim,
                    System.Threading.Thread.CurrentThread.ManagedThreadId,
                    multiplayerSaveMode, multiplayerSaveContext);
            }
        }

        /// <summary>
        /// Takes (and clears) the pending offer. Every native slot-writer entry
        /// calls this first, so an offer lives for exactly one entry.
        /// </summary>
        internal static AllocationOffer TakePendingAllocation()
        {
            lock (AllocationSync)
            {
                AllocationOffer offer = pendingAllocation;
                pendingAllocation = null;
                return offer;
            }
        }

        private const string MarkerPayloadPrefix = "GYK-SAVE-CLAIM-v1:";
        private const int OwnerTokenHexLength = 32;
        // Prefix bytes plus the fixed hexadecimal Guid token.
        private const int MarkerPayloadLength = 50;

        /// <summary>
        /// Exact marker path for one numeric slot in one namespace. The folder
        /// is joined with <see cref="Path.Combine"/>, so it does not need a
        /// trailing separator.
        /// </summary>
        internal static string MarkerPath(string folder, string prefix, int number)
        {
            if (string.IsNullOrEmpty(folder))
                throw new ArgumentException("A native save folder is required.", nameof(folder));
            if (string.IsNullOrEmpty(prefix))
                throw new ArgumentException("A slot namespace prefix is required.", nameof(prefix));
            if (number <= 0)
                throw new ArgumentOutOfRangeException(nameof(number));

            return Path.Combine(folder,
                prefix + number.ToString(CultureInfo.InvariantCulture) + MarkerSuffix);
        }

        /// <summary>
        /// Takes the claim for one slot. A pre-existing marker keeps the slot
        /// with its earlier owner; any other marker-creation failure is thrown
        /// because the caller cannot know whether the ID is free.
        /// </summary>
        internal static Result TryClaim(string folder, string prefix, int number) =>
            TryClaim(folder, prefix, number, out _);

        /// <summary>
        /// Takes the claim for one slot and returns its opaque receipt only
        /// after the owner token has been written and flushed. A legacy empty
        /// marker remains a collision and is never treated as an owned claim.
        /// </summary>
        internal static Result TryClaim(string folder, string prefix, int number,
            out Receipt receipt)
        {
            receipt = null;
            string canonicalFolder = CanonicalFolder(folder);
            string marker = MarkerPath(folder, prefix, number);
            string ownerToken = Guid.NewGuid().ToString("N");
            FileStream reservation;
            try
            {
                NotifyOperationForTesting("marker-create");
                // CreateNew is the atomic collision boundary between
                // cooperating processes.
                reservation = new FileStream(marker, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None);
            }
            catch (IOException exception)
            {
                if (File.Exists(marker) || Directory.Exists(marker))
                    return Result.AlreadyClaimed;
                throw new IOException(
                    "Unable to create the native save slot reservation.", exception);
            }

            // Flush marker bytes before native save dispatch, then close the
            // handle. Failures after CreateNew propagate and burn this ID; they
            // are not mistaken for a competing allocator. This does not fsync
            // the containing directory or certify power-loss durability.
            using (reservation)
            {
                NotifyOperationForTesting("marker-created");
                byte[] payload = Encoding.ASCII.GetBytes(
                    MarkerPayloadPrefix + ownerToken);
                NotifyOperationForTesting("marker-write");
                reservation.Write(payload, 0, payload.Length);
                NotifyOperationForTesting("marker-written");
                reservation.Flush(true);
                NotifyOperationForTesting("marker-flushed");
            }

            receipt = new Receipt(canonicalFolder, prefix, number, ownerToken);
            return Result.Claimed;
        }

        /// <summary>
        /// Whether the exact owner receipt still matches the marker at the
        /// caller's current native folder. A deleted/recreated marker, empty
        /// legacy marker, namespace/number mismatch, or save-folder drift fails
        /// closed.
        /// </summary>
        internal static bool IsHeld(Receipt receipt, string folder, string prefix,
            int number)
        {
            try
            {
                if (receipt == null || string.IsNullOrEmpty(folder) ||
                    !string.Equals(receipt.prefix, prefix, StringComparison.Ordinal) ||
                    receipt.number != number ||
                    receipt.ownerToken == null ||
                    receipt.ownerToken.Length != OwnerTokenHexLength ||
                    !PathEquals(receipt.folder, CanonicalFolder(folder)))
                    return false;

                string marker = MarkerPath(folder, prefix, number);
                if (!File.Exists(marker)) return false;
                string expected = MarkerPayloadPrefix + receipt.ownerToken;
                var bytes = new byte[MarkerPayloadLength];
                using (var stream = new FileStream(marker, FileMode.Open,
                    FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != MarkerPayloadLength) return false;
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset,
                            bytes.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                }
                string actual = Encoding.ASCII.GetString(bytes);
                return string.Equals(actual, expected, StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Claims the first numbered slot in one namespace that no entry occupies.
        /// Every top-level entry naming the slot — payload, backup, sidecar,
        /// directory or marker — keeps its ID, so a new save never inherits an
        /// earlier one's companion files. The folder must already exist. A
        /// listing or claim failure returns false with a bounded reason instead
        /// of throwing into a native callback.
        /// </summary>
        internal static bool TryClaimFirstFree(string folder, string prefix,
            int maximum, out int number, out Receipt receipt, out string error)
        {
            number = 0;
            receipt = null;
            error = "a native save folder, slot namespace and positive slot bound are required";
            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(prefix) ||
                maximum <= 0)
                return false;

            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(folder);
            }
            catch (Exception exception)
            {
                error = "the native save folder could not be listed: " +
                    exception.GetType().Name;
                return false;
            }

            var occupied = new bool[maximum + 1];
            for (int index = 0; index < entries.Length; index++)
            {
                if (TryReadSlotNumber(Path.GetFileName(entries[index]), prefix,
                        maximum, out int used))
                    occupied[used] = true;
            }

            for (int candidate = 1; candidate <= maximum; candidate++)
            {
                if (occupied[candidate]) continue;
                Result result;
                Receipt claim;
                try
                {
                    result = TryClaim(folder, prefix, candidate, out claim);
                }
                catch (Exception exception)
                {
                    error = "the native save slot claim could not be created: " +
                        exception.GetType().Name;
                    return false;
                }
                if (result == Result.AlreadyClaimed) continue;
                number = candidate;
                receipt = claim;
                error = null;
                return true;
            }

            error = "every numbered slot in the namespace is occupied";
            return false;
        }

        private static string CanonicalFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
                throw new ArgumentException("A native save folder is required.", nameof(folder));
            string full = Path.GetFullPath(folder);
            string root = Path.GetPathRoot(full) ?? string.Empty;
            while (full.Length > root.Length &&
                (full[full.Length - 1] == Path.DirectorySeparatorChar ||
                 full[full.Length - 1] == Path.AltDirectorySeparatorChar))
                full = full.Substring(0, full.Length - 1);
            return full;
        }

        private static bool PathEquals(string left, string right) =>
            string.Equals(left, right, Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        /// <summary>
        /// Reads the positive slot number one top-level entry name belongs to in
        /// one namespace. Every payload, backup, sidecar and marker of that name
        /// occupies the ID, so an allocator cannot hand a slot to a second save
        /// while an earlier write's companion file still names it.
        /// <para>
        /// The digits must run to the end of the name or to a following '.'. That
        /// keeps longer native names which merely begin with digits (for example a
        /// 32-character campaign basename) from being mistaken for a numeric slot,
        /// and it keeps the separate <c>coop_manual_save_</c> namespace out.
        /// </para>
        /// </summary>
        internal static bool TryReadSlotNumber(string entryName, string prefix,
            int maximum, out int number)
        {
            number = 0;
            if (string.IsNullOrEmpty(entryName) || string.IsNullOrEmpty(prefix) ||
                maximum <= 0 ||
                !entryName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            int start = prefix.Length;
            int end = start;
            while (end < entryName.Length &&
                entryName[end] >= '0' && entryName[end] <= '9')
                end++;

            int digits = end - start;
            if (digits == 0 || digits > 9) return false;
            if (end < entryName.Length && entryName[end] != '.') return false;
            if (!int.TryParse(entryName.Substring(start, digits), NumberStyles.None,
                    CultureInfo.InvariantCulture, out number))
                return false;
            if (number <= 0 || number > maximum)
            {
                number = 0;
                return false;
            }
            return true;
        }
    }
}
