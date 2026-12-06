using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable description of one host-issued native load attempt. It binds a
    /// wire cycle and frozen required roster, not a persisted campaign revision,
    /// checkpoint receipt, or permission to replace an already running campaign.
    /// </summary>
    public sealed class WorldEntryLoadAttempt
    {
        public const int MaxRosterCount = 4;
        public const int MaxSaveSlotNameLength = 128;
        public const int MaxSaveSlotBytes = 512;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly ulong[] members;
        private readonly ReadOnlyCollection<ulong> roster;

        private WorldEntryLoadAttempt(
            ulong lobbyId, ulong hostSteamId, ulong epoch,
            ulong worldGenerationId, ulong loadId,
            bool isNewGame, string slot, ulong[] orderedMembers)
        {
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = epoch;
            WorldGenerationId = worldGenerationId;
            LoadId = loadId;
            IsNewGame = isNewGame;
            SaveSlotName = slot;
            members = (ulong[])orderedMembers.Clone();
            roster = Array.AsReadOnly(members);
        }

        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong SessionEpoch { get; }
        public ulong WorldGenerationId { get; }
        public ulong LoadId { get; }
        public bool IsNewGame { get; }
        public string SaveSlotName { get; }
        public IReadOnlyList<ulong> Roster => roster;

        public bool Contains(ulong steamId) =>
            steamId != 0UL && Array.BinarySearch(members, steamId) >= 0;

        public bool MatchesSession(ActorOperationSessionBinding binding)
        {
            if (binding == null || binding.LobbyId != LobbyId ||
                binding.HostSteamId != HostSteamId || binding.Epoch != SessionEpoch ||
                !Contains(binding.LocalActorSteamId))
                return false;
            return binding.Role == ActorOperationSessionRole.Host
                ? binding.LocalActorSteamId == HostSteamId
                : binding.Role == ActorOperationSessionRole.Client &&
                  binding.LocalActorSteamId != HostSteamId;
        }

        /// <summary>Compare the whole immutable descriptor, not only its load ID.</summary>
        public bool SameIdentity(WorldEntryLoadAttempt other)
        {
            if (other == null || LobbyId != other.LobbyId ||
                HostSteamId != other.HostSteamId || SessionEpoch != other.SessionEpoch ||
                WorldGenerationId != other.WorldGenerationId ||
                LoadId != other.LoadId || IsNewGame != other.IsNewGame ||
                !string.Equals(SaveSlotName, other.SaveSlotName, StringComparison.Ordinal) ||
                members.Length != other.members.Length)
                return false;
            for (int i = 0; i < members.Length; i++)
                if (members[i] != other.members[i]) return false;
            return true;
        }

        internal static bool EnsureRecordTypeCoverage() =>
            WorldEntryLoadAttemptWireProtocolVocabulary.EnsureRecordTypeCoverage(typeof(WorldEntryLoadAttempt));

        public static bool TryCreate(
            ActorOperationSessionBinding binding, ulong loadId, bool isNewGame,
            string slot, IEnumerable<ulong> roster, out WorldEntryLoadAttempt attempt)
        {
            // Compatibility for non-authoritative fixtures and existing callers:
            // production host paths supply an independently minted generation.
            return TryCreate(binding, loadId, loadId, isNewGame, slot, roster,
                out attempt);
        }

        public static bool TryCreate(
            ActorOperationSessionBinding binding, ulong worldGenerationId,
            ulong loadId, bool isNewGame, string slot, IEnumerable<ulong> roster,
            out WorldEntryLoadAttempt attempt)
        {
            attempt = null;
            if (!EnsureRecordTypeCoverage() || binding == null ||
                !TryCreateDecoded(binding.LobbyId, binding.HostSteamId, binding.Epoch,
                    worldGenerationId, loadId, isNewGame, slot, roster,
                    out WorldEntryLoadAttempt candidate) ||
                !EnsureRecordTypeCoverage() || !candidate.MatchesSession(binding))
                return false;
            attempt = candidate;
            return true;
        }

        // Parsing a descriptor does not authenticate it. The transport must
        // validate the sender and current session before adopting this value.
        internal static bool TryCreateDecoded(
            ulong lobbyId, ulong hostSteamId, ulong epoch,
            ulong worldGenerationId, ulong loadId,
            bool isNewGame, string slot, IEnumerable<ulong> roster,
            out WorldEntryLoadAttempt attempt)
        {
            attempt = null;
            if (!EnsureRecordTypeCoverage() ||
                lobbyId == 0UL || hostSteamId == 0UL || epoch == 0UL ||
                worldGenerationId == 0UL || loadId == 0UL ||
                roster == null || !IsValidSlot(isNewGame, slot))
                return false;

            var unique = new HashSet<ulong>();
            try
            {
                foreach (ulong member in roster)
                {
                    if (member == 0UL || !unique.Add(member) || unique.Count > MaxRosterCount)
                        return false;
                }
            }
            catch (Exception)
            {
                return false;
            }
            if (!EnsureRecordTypeCoverage() || unique.Count == 0 || !unique.Contains(hostSteamId))
                return false;

            var ordered = new ulong[unique.Count];
            unique.CopyTo(ordered);
            Array.Sort(ordered);
            attempt = new WorldEntryLoadAttempt(
                lobbyId, hostSteamId, epoch, worldGenerationId, loadId,
                isNewGame, slot, ordered);
            return true;
        }

        private static bool IsValidSlot(bool isNewGame, string slot)
        {
            if (slot == null || slot.Length > MaxSaveSlotNameLength ||
                (isNewGame ? slot.Length != 0 : slot.Length == 0))
                return false;
            try
            {
                return StrictUtf8.GetByteCount(slot) <= MaxSaveSlotBytes;
            }
            catch (EncoderFallbackException)
            {
                return false;
            }
        }
    }
}
