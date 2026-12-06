using System;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// Allocates manual-save IDs by inspecting top-level entry names in the
    /// platform-owned save folder and permanently claiming the selected ID.
    /// The marker coordinates callers using this allocator; it cannot prevent a
    /// native or third-party writer that ignores the marker from using the same ID.
    /// </summary>
    internal static class ManualSaveSlotAllocator
    {
        internal const string ManualSavePrefix = "manual_save_";
        internal const string MultiplayerManualSavePrefix = "coop_manual_save_";
        private const int MaximumReservationCollisions = 64;

        /// <summary>
        /// Reserves and returns the next positive slot number. Existing native
        /// files, directories, sidecars and reservation markers all occupy IDs.
        /// A successfully created marker is deliberately retained forever, even
        /// when the later native save callback fails or reports no saved slot.
        /// </summary>
        internal static int ReserveNext(string nativeSaveFolder)
        {
            return ReserveCore(nativeSaveFolder, ManualSavePrefix, out _);
        }

        /// <summary>
        /// One reservation: the claimed slot, the opaque receipt that proves this
        /// caller created the claim, and the authenticated attempt the reservation
        /// was made for. The native writer and its completion re-prove the receipt
        /// (<see cref="IsHeld"/>) and compare the attempt, so a marker that was
        /// deleted, replaced by another owner or inherited by a different attempt
        /// never passes for this save.
        /// </summary>
        internal sealed class Reservation
        {
            internal Reservation(string folder, string prefix, int number,
                ExclusiveSaveSlotClaim.Receipt claim, object attempt)
            {
                Folder = folder;
                Prefix = prefix;
                Number = number;
                Claim = claim;
                Attempt = attempt;
            }

            internal string Folder { get; }
            internal string Prefix { get; }
            internal int Number { get; }
            internal ExclusiveSaveSlotClaim.Receipt Claim { get; }
            internal object Attempt { get; }

            internal string Filename =>
                Prefix + Number.ToString(CultureInfo.InvariantCulture);

            /// <summary>Whether the receipt still matches the marker in this folder.</summary>
            internal bool IsHeld(string currentFolder) =>
                ExclusiveSaveSlotClaim.IsHeld(Claim, currentFolder, Prefix, Number);
        }

        /// <summary>
        /// Reserves the next manual slot of the active namespace and returns the
        /// receipt with the attempt it was reserved for. The marker is retained
        /// forever, as with <see cref="ReserveNext(string, bool)"/>.
        /// </summary>
        internal static Reservation Reserve(string nativeSaveFolder, bool multiplayer,
            object attempt)
        {
            string prefix = multiplayer ? MultiplayerManualSavePrefix : ManualSavePrefix;
            int number = ReserveCore(nativeSaveFolder, prefix,
                out ExclusiveSaveSlotClaim.Receipt claim);
            return new Reservation(claim.folder, prefix, number, claim, attempt);
        }

        /// <summary>
        /// Reserves a manual slot in the namespace used by the active save list.
        /// Co-op names keep the native "coop_" discriminator so vanilla slot
        /// filtering continues to hide them from solo campaigns.
        /// </summary>
        internal static int ReserveNext(string nativeSaveFolder, bool multiplayer)
        {
            return ReserveCore(nativeSaveFolder,
                multiplayer ? MultiplayerManualSavePrefix : ManualSavePrefix, out _);
        }

        private static int ReserveCore(string nativeSaveFolder, string prefix,
            out ExclusiveSaveSlotClaim.Receipt claim)
        {
            claim = null;
            string folder = NormalizeAndValidateFolder(nativeSaveFolder);
            if (prefix != ManualSavePrefix && prefix != MultiplayerManualSavePrefix)
                throw new ArgumentException("Unsupported manual save namespace.", nameof(prefix));
            Directory.CreateDirectory(folder);

            string[] entries = Directory.GetFileSystemEntries(folder);
            int maxSlot = 0;
            foreach (string entry in entries)
            {
                int slotNumber;
                if (TryReadSlotNumber(Path.GetFileName(entry), prefix, out slotNumber) &&
                    slotNumber > maxSlot)
                {
                    maxSlot = slotNumber;
                }
            }

            int candidate;
            try
            {
                candidate = checked(maxSlot + 1);
            }
            catch (OverflowException ex)
            {
                throw new OverflowException("Manual save slot numbering is exhausted.", ex);
            }

            for (int attempt = 0; attempt < MaximumReservationCollisions; attempt++)
            {
                if (ExclusiveSaveSlotClaim.TryClaim(folder, prefix, candidate,
                        out claim) == ExclusiveSaveSlotClaim.Result.Claimed)
                {
                    return candidate;
                }

                if (candidate == int.MaxValue)
                {
                    throw new OverflowException("Manual save slot numbering is exhausted.");
                }

                candidate = checked(candidate + 1);
            }

            throw new IOException("Could not reserve a manual save slot after bounded collision retries.");
        }

        private static string NormalizeAndValidateFolder(string nativeSaveFolder)
        {
            if (string.IsNullOrWhiteSpace(nativeSaveFolder))
            {
                throw new ArgumentException("The native save folder is empty.", nameof(nativeSaveFolder));
            }

            if (!Path.IsPathRooted(nativeSaveFolder))
            {
                throw new ArgumentException("The native save folder must be an absolute path.",
                    nameof(nativeSaveFolder));
            }

            string folder = Path.GetFullPath(nativeSaveFolder);
            string root = Path.GetPathRoot(folder);
            if (IsRootPath(folder, root))
            {
                throw new ArgumentException("The filesystem root cannot be used as a native save folder.",
                    nameof(nativeSaveFolder));
            }

            return folder;
        }

        private static bool IsRootPath(string folder, string root)
        {
            if (string.IsNullOrEmpty(root)) return false;

            char directorySeparator = Path.DirectorySeparatorChar;
            char alternateSeparator = Path.AltDirectorySeparatorChar;
            string normalizedFolder = folder.TrimEnd(directorySeparator, alternateSeparator);
            string normalizedRoot = root.TrimEnd(directorySeparator, alternateSeparator);
            return string.Equals(normalizedFolder, normalizedRoot, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryReadSlotNumber(string entryName, string prefix, out int slotNumber)
        {
            slotNumber = 0;
            if (string.IsNullOrEmpty(entryName) ||
                !entryName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int firstDigit = prefix.Length;
            int endDigits = firstDigit;
            while (endDigits < entryName.Length &&
                entryName[endDigits] >= '0' && entryName[endDigits] <= '9')
            {
                endDigits++;
            }

            if (endDigits == firstDigit) return false;

            string digits = entryName.Substring(firstDigit, endDigits - firstDigit);
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture,
                out slotNumber))
            {
                throw new OverflowException("A manual save entry exceeds the supported slot number range: " +
                    entryName);
            }

            // Slot zero is not a generated manual-save ID. Any suffix after a
            // positive numeric stem is treated as a native payload, backup,
            // sidecar, reservation, or other conservative conflict.
            return slotNumber > 0;
        }
    }
}
