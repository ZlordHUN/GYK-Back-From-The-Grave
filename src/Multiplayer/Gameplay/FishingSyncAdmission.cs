using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Why one FishingSync frame was or was not taken, judged from the sub-type
    /// and four facts about this game and the sender before a body byte is read.
    /// The refused value is zero, so a verdict nobody set can never read as
    /// permission.
    /// </summary>
    internal enum FishingFrameVerdict : byte
    {
        /// <summary>No verdict was reached. Refused.</summary>
        None = 0,

        /// <summary>The sub-type may come from this sender to this game.</summary>
        Admit = 1,

        /// <summary>Nothing sends this sub-type, so nothing accepts it (the last-bait lists stay each player's own).</summary>
        RefuseDeadSubType = 2,

        /// <summary>The sub-type is not one this revision defines.</summary>
        RefuseUnknownSubType = 3,

        /// <summary>A host-authored sub-type reached the host: only the host writes it, and the host never takes it back.</summary>
        RefuseHostAuthoredAtHost = 4,

        /// <summary>A member's report reached a game that is not the host: only the host takes reports.</summary>
        RefuseReportAtMember = 5,

        /// <summary>The sender is not a remote player of this world that the lobby currently admits.</summary>
        RefuseSenderNotAdmitted = 6,

        /// <summary>A host-authored sub-type came from a sender that is not the host this session is bound to.</summary>
        RefuseSenderNotBoundHost = 7,

        /// <summary>A member's report claims the host's identity: the bound host sends no report.</summary>
        RefuseReportFromHost = 8
    }

    /// <summary>
    /// The three facts about a sender that FishingSync reads from the lobby and
    /// the transport. The default value describes nobody and is refused.
    /// </summary>
    internal readonly struct FishingSenderFacts
    {
        internal FishingSenderFacts(bool remotePlayer, bool admittedPeer, bool boundHost)
        {
            RemotePlayer = remotePlayer;
            AdmittedPeer = admittedPeer;
            BoundHost = boundHost;
        }

        /// <summary>A remote player of this world.</summary>
        internal bool RemotePlayer { get; }

        /// <summary>Listed in the lobby, not released and compatibility validated.</summary>
        internal bool AdmittedPeer { get; }

        /// <summary>The exact lobby owner this session is bound to.</summary>
        internal bool BoundHost { get; }
    }

    /// <summary>
    /// Who may author each FishingSync sub-type, as one pure function. The host
    /// writes the catch report (0) and its periodic fish knowledge (1), and a
    /// client takes them only from the host its session is bound to. A member
    /// writes the discovery report (3) and only the host takes it, from an
    /// admitted member that is not the host. Nothing sends the last-bait
    /// sub-type (2), so it is refused as a dead receiver. The vocabulary of
    /// the field manifest holds the same table and the manifest tests compare
    /// the two.
    /// </summary>
    internal static class FishingSyncAdmission
    {
        internal const byte SubFishCaught = 0;
        internal const byte SubFishDiscoverySync = 1;
        internal const byte SubLastBaitSync = 2;
        internal const byte SubFishDiscoveryReport = 3;

        /// <summary>The route of one sub-type; every value past the table is "Refused".</summary>
        internal static string RouteOf(byte subType)
        {
            switch (subType)
            {
                case SubFishCaught:
                case SubFishDiscoverySync:
                    return "HostToClient";
                case SubFishDiscoveryReport:
                    return "MemberToHost";
                default:
                    return "Refused";
            }
        }

        /// <summary>
        /// The verdict for one frame. <paramref name="senderIsRemotePlayer"/> is
        /// the sender being a remote player of this world,
        /// <paramref name="senderIsAdmittedPeer"/> the lobby currently admitting
        /// it (listed, not released, compatibility validated) and
        /// <paramref name="senderIsBoundHost"/> its being the exact lobby owner
        /// this session is bound to.
        /// </summary>
        internal static FishingFrameVerdict Judge(
            byte subType,
            bool localIsHost,
            bool senderIsRemotePlayer,
            bool senderIsAdmittedPeer,
            bool senderIsBoundHost)
        {
            switch (subType)
            {
                case SubFishCaught:
                case SubFishDiscoverySync:
                    if (localIsHost) return FishingFrameVerdict.RefuseHostAuthoredAtHost;
                    if (!senderIsRemotePlayer || !senderIsAdmittedPeer)
                        return FishingFrameVerdict.RefuseSenderNotAdmitted;
                    return senderIsBoundHost
                        ? FishingFrameVerdict.Admit
                        : FishingFrameVerdict.RefuseSenderNotBoundHost;

                case SubFishDiscoveryReport:
                    if (!localIsHost) return FishingFrameVerdict.RefuseReportAtMember;
                    if (!senderIsRemotePlayer || !senderIsAdmittedPeer)
                        return FishingFrameVerdict.RefuseSenderNotAdmitted;
                    return senderIsBoundHost
                        ? FishingFrameVerdict.RefuseReportFromHost
                        : FishingFrameVerdict.Admit;

                case SubLastBaitSync:
                    return FishingFrameVerdict.RefuseDeadSubType;

                default:
                    return FishingFrameVerdict.RefuseUnknownSubType;
            }
        }

        /// <summary>One stable word per verdict, for a bounded log line.</summary>
        internal static string Describe(FishingFrameVerdict verdict)
        {
            switch (verdict)
            {
                case FishingFrameVerdict.Admit: return "admitted";
                case FishingFrameVerdict.RefuseDeadSubType: return "no peer sends this sub-type";
                case FishingFrameVerdict.RefuseUnknownSubType: return "unknown sub-type";
                case FishingFrameVerdict.RefuseHostAuthoredAtHost: return "host-authored sub-type reached the host";
                case FishingFrameVerdict.RefuseReportAtMember: return "member report reached a game that is not the host";
                case FishingFrameVerdict.RefuseSenderNotAdmitted: return "sender is not an admitted remote player";
                case FishingFrameVerdict.RefuseSenderNotBoundHost: return "host-authored sub-type from a peer that is not the bound host";
                case FishingFrameVerdict.RefuseReportFromHost: return "report claims the host's identity";
                default: return "no verdict";
            }
        }
    }

    /// <summary>
    /// What the game's balance data holds about fish, as the receiver of a fish
    /// list sees it. The production reader is <c>FishCatalogs.Current</c>; the
    /// portable suites bring their own.
    /// </summary>
    internal interface IFishCatalog
    {
        /// <summary>The balance data is loaded, so "not found" means "not a fish" and not "not read yet".</summary>
        bool IsReady { get; }

        /// <summary>A fishing reservoir (a <c>ReservoirsDefinition</c> id).</summary>
        bool IsReservoir(string reservoirId);

        /// <summary>The reservoir offers casting at this distance (1, 2 or 3).</summary>
        bool OffersDistance(string reservoirId, int distance);

        /// <summary>A species: an item id of a fish definition without its quality suffix.</summary>
        bool IsFish(string nameWithoutQualitySuffix);
    }

    /// <summary>Why a fish discovery report or list entry was or was not taken.</summary>
    internal enum FishReportVerdict : byte
    {
        /// <summary>No verdict was reached. Refused.</summary>
        None = 0,
        Admit = 1,
        /// <summary>The balance data is not loaded, so no id can be judged.</summary>
        RefuseNoCatalog = 2,
        /// <summary>The report names neither a discovery nor a species.</summary>
        RefuseEmpty = 3,
        /// <summary>A string is longer than any fish id the game writes.</summary>
        RefuseOverlong = 4,
        /// <summary>The discovery is not "reservoir:distance:species" of a real reservoir, distance and fish.</summary>
        RefuseNotKnownFish = 5,
        /// <summary>The species is not a real fish.</summary>
        RefuseNotFish = 6,
        /// <summary>The species and the discovery's own species differ.</summary>
        RefuseSpeciesMismatch = 7
    }

    /// <summary>
    /// What <c>save.known_fishes</c> and <c>save.known_fishes_clear</c> hold, and
    /// the check that an entry names a real fish. The game adds one
    /// <c>"reservoir:distance:species"</c> string to the first list for each
    /// reservoir, distance and species a catch lands in and the bare species,
    /// the item id without its quality suffix, to the second
    /// (<c>FishingGUI.UpdateTakingOut</c>). Normal play never writes anything
    /// else, so an entry that is not one is not a fish discovery.
    /// </summary>
    internal static class FishDiscoveryRules
    {
        /// <summary>The longest "reservoir:distance:species" entry the game writes, with room to spare.</summary>
        internal const int MaxDiscoveryLength = 256;

        /// <summary>The longest species or recipe id the game writes, with room to spare.</summary>
        internal const int MaxNameLength = 128;

        /// <summary>The craft id a catch of this species unlocks, as <c>FishingGUI</c> derives it.</summary>
        internal static string FilletCraftIdFor(string clearName)
        {
            if (clearName == null) return string.Empty;
            return clearName.Contains("frog")
                ? "raw_meat_sliced_from_fish_frog_green"
                : (clearName + "_fillet");
        }

        /// <summary>
        /// Splits "reservoir:distance:species". The distance is exactly 1, 2 or 3
        /// and the species is whatever follows the second colon (a species name
        /// may hold further colons, as the game's own save repair reads it).
        /// </summary>
        internal static bool TryParseDiscovery(
            string entry, out string reservoir, out int distance, out string species)
        {
            reservoir = species = null;
            distance = 0;
            if (string.IsNullOrEmpty(entry) || entry.Length > MaxDiscoveryLength) return false;
            int first = entry.IndexOf(':');
            if (first <= 0) return false;
            int second = entry.IndexOf(':', first + 1);
            if (second != first + 2) return false;
            char digit = entry[first + 1];
            if (digit < '1' || digit > '3') return false;
            if (second + 1 >= entry.Length) return false;
            reservoir = entry.Substring(0, first);
            distance = digit - '0';
            species = entry.Substring(second + 1);
            return true;
        }

        /// <summary>The species a discovery entry names, or null when it is not a well-formed entry.</summary>
        internal static string SpeciesOf(string discovery) =>
            TryParseDiscovery(discovery, out _, out _, out string species) ? species : null;

        /// <summary>An entry of <c>known_fishes</c>: a real reservoir, a distance it offers and a real fish.</summary>
        internal static bool IsRealDiscovery(string entry, IFishCatalog catalog)
        {
            return catalog != null && catalog.IsReady &&
                TryParseDiscovery(entry, out string reservoir, out int distance, out string species) &&
                catalog.IsReservoir(reservoir) && catalog.OffersDistance(reservoir, distance) &&
                catalog.IsFish(species);
        }

        /// <summary>An entry of <c>known_fishes_clear</c>: a real species name.</summary>
        internal static bool IsRealSpecies(string name, IFishCatalog catalog)
        {
            return catalog != null && catalog.IsReady && !string.IsNullOrEmpty(name) &&
                name.Length <= MaxNameLength && catalog.IsFish(name);
        }

        /// <summary>
        /// Judges one member report: the new discovery, the new species or both,
        /// and the fillet craft id the sender derives (only its length is bound;
        /// the recipe pair travels on its own lane).
        /// </summary>
        internal static FishReportVerdict JudgeReport(
            string discovery, string species, string filletCraftId, IFishCatalog catalog)
        {
            discovery = discovery ?? string.Empty;
            species = species ?? string.Empty;
            filletCraftId = filletCraftId ?? string.Empty;
            if (catalog == null || !catalog.IsReady) return FishReportVerdict.RefuseNoCatalog;
            if (discovery.Length == 0 && species.Length == 0) return FishReportVerdict.RefuseEmpty;
            if (discovery.Length > MaxDiscoveryLength || species.Length > MaxNameLength ||
                filletCraftId.Length > MaxNameLength)
                return FishReportVerdict.RefuseOverlong;

            if (discovery.Length != 0)
            {
                if (!IsRealDiscovery(discovery, catalog)) return FishReportVerdict.RefuseNotKnownFish;
                if (species.Length != 0 &&
                    !string.Equals(species, SpeciesOf(discovery), StringComparison.Ordinal))
                    return FishReportVerdict.RefuseSpeciesMismatch;
                return FishReportVerdict.Admit;
            }
            return IsRealSpecies(species, catalog) ? FishReportVerdict.Admit : FishReportVerdict.RefuseNotFish;
        }

        /// <summary>One stable word per verdict, for a bounded log line.</summary>
        internal static string Describe(FishReportVerdict verdict)
        {
            switch (verdict)
            {
                case FishReportVerdict.Admit: return "admitted";
                case FishReportVerdict.RefuseNoCatalog: return "the fish catalogue is not loaded";
                case FishReportVerdict.RefuseEmpty: return "names no fish";
                case FishReportVerdict.RefuseOverlong: return "a string is longer than any fish id";
                case FishReportVerdict.RefuseNotKnownFish: return "not a reservoir, distance and fish of the game";
                case FishReportVerdict.RefuseNotFish: return "not a fish of the game";
                case FishReportVerdict.RefuseSpeciesMismatch: return "the species differs from the discovery's own";
                default: return "no verdict";
            }
        }
    }

    /// <summary>One report a member can make again: a discovery with its species, or a species alone.</summary>
    internal readonly struct FishReportEntry
    {
        internal FishReportEntry(string key, string fishId, string clearName)
        {
            Key = key;
            FishId = fishId;
            ClearName = clearName;
        }

        /// <summary>What the repair remembers the entry by: the discovery, or "species|" and the species.</summary>
        internal string Key { get; }

        /// <summary>The "reservoir:distance:species" discovery, or empty for a species alone.</summary>
        internal string FishId { get; }

        /// <summary>The species the report names.</summary>
        internal string ClearName { get; }
    }

    /// <summary>
    /// How a member repairs a report that never reached the host. A report can be
    /// lost on its way (no route to the host, a lease that ended, a frame that
    /// never arrived), and the host's fish snapshot is the proof of what the host
    /// holds. A member that receives a snapshot and holds a real species the
    /// snapshot lacks says it again through the same report. Its lists come from
    /// the host's world and its own catches, so only its own species are said, and
    /// only the ones that name a real fish of this game. The repair is bounded
    /// four ways, all inside the host's report budget (a burst of 8 and 2 a
    /// second): a few reports for each snapshot, a few for each minute, a growing
    /// wait before the same entry is said again, and a few attempts for each
    /// entry. A report that left starts its entry's first wait, so a snapshot that
    /// crosses it on the way does not repeat it.
    /// </summary>
    internal sealed class FishReportHealing
    {
        /// <summary>The most reports one snapshot can cause.</summary>
        internal const int PerSnapshot = 4;

        /// <summary>The most repair reports in any minute, whatever number of snapshots arrive.</summary>
        internal const int PerMinute = 6;

        /// <summary>The most times one entry is said again in a sync session.</summary>
        internal const int MaxAttemptsPerEntry = 5;

        /// <summary>The wait before an entry is said again; it doubles with each attempt.</summary>
        internal const double FirstWaitSeconds = 5d;

        /// <summary>The span the minute cap is counted over.</summary>
        internal const double WindowSeconds = 60d;

        /// <summary>The most entries remembered at once (the game has at most 35 discoveries and 16 species).</summary>
        internal const int MaxTracked = 128;

        /// <summary>The key prefix of a species said without a discovery.</summary>
        internal const string SpeciesKeyPrefix = "species|";

        private sealed class Tracked
        {
            internal int Attempts;
            internal double NextAllowed;
        }

        private readonly Dictionary<string, Tracked> entries = new Dictionary<string, Tracked>(StringComparer.Ordinal);
        private readonly Queue<double> window = new Queue<double>();

        /// <summary>Entries remembered now.</summary>
        internal int TrackedCount => entries.Count;

        /// <summary>Repair attempts made for one entry in this session.</summary>
        internal int AttemptsFor(string key) =>
            key != null && entries.TryGetValue(key, out Tracked tracked) ? tracked.Attempts : 0;

        /// <summary>The key of a report: the discovery when it has one, else the species.</summary>
        internal static string KeyOf(string fishId, string clearName) =>
            string.IsNullOrEmpty(fishId) ? SpeciesKeyPrefix + (clearName ?? string.Empty) : fishId;

        /// <summary>
        /// The real discoveries and species a member holds that the host's snapshot
        /// lacks, newest first (the entry a member added last is the one a lost
        /// report most likely carried). A species that a missing discovery already
        /// names is not listed on its own. Nothing is listed while the game's fish
        /// data is not loaded.
        /// </summary>
        internal static List<FishReportEntry> Missing(
            IList<string> knownFishes,
            IList<string> knownFishesClear,
            ICollection<string> snapshotKnown,
            ICollection<string> snapshotClear,
            IFishCatalog catalog)
        {
            var missing = new List<FishReportEntry>();
            if (knownFishes == null || knownFishesClear == null || snapshotKnown == null || snapshotClear == null ||
                catalog == null || !catalog.IsReady)
                return missing;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var named = new HashSet<string>(StringComparer.Ordinal);
            for (int i = knownFishes.Count - 1; i >= 0; i--)
            {
                string entry = knownFishes[i];
                if (entry == null || snapshotKnown.Contains(entry) || !FishDiscoveryRules.IsRealDiscovery(entry, catalog)) continue;
                if (!seen.Add(entry)) continue;
                string species = FishDiscoveryRules.SpeciesOf(entry);
                missing.Add(new FishReportEntry(entry, entry, species));
                named.Add(species);
            }
            for (int i = knownFishesClear.Count - 1; i >= 0; i--)
            {
                string species = knownFishesClear[i];
                if (species == null || snapshotClear.Contains(species) || named.Contains(species) ||
                    !FishDiscoveryRules.IsRealSpecies(species, catalog)) continue;
                if (!seen.Add(SpeciesKeyPrefix + species)) continue;
                missing.Add(new FishReportEntry(SpeciesKeyPrefix + species, string.Empty, species));
            }
            return missing;
        }

        /// <summary>
        /// Whether the entry may be said now: the minute has room, the entry is
        /// waited out and has attempts left, and the table has room for a new one.
        /// </summary>
        internal bool CanReport(string key, double now)
        {
            if (string.IsNullOrEmpty(key)) return false;
            DropOld(now);
            if (window.Count >= PerMinute) return false;
            if (!entries.TryGetValue(key, out Tracked tracked)) return entries.Count < MaxTracked;
            return tracked.Attempts < MaxAttemptsPerEntry && now >= tracked.NextAllowed;
        }

        /// <summary>A report for this entry left (a catch, or a repair): its first wait starts, and no attempt is counted.</summary>
        internal void NoteSent(string key, double now)
        {
            if (string.IsNullOrEmpty(key)) return;
            double until = now + FirstWaitSeconds;
            if (entries.TryGetValue(key, out Tracked tracked))
            {
                if (tracked.NextAllowed < until) tracked.NextAllowed = until;
            }
            else if (entries.Count < MaxTracked)
            {
                entries[key] = new Tracked { NextAllowed = until };
            }
        }

        /// <summary>A repair report left: it takes a place in the minute and counts as an attempt, and the entry waits twice as long as before.</summary>
        internal void Commit(string key, double now)
        {
            if (string.IsNullOrEmpty(key)) return;
            DropOld(now);
            while (window.Count >= PerMinute) window.Dequeue();
            window.Enqueue(now);
            if (!entries.TryGetValue(key, out Tracked tracked)) return;
            if (tracked.Attempts < MaxAttemptsPerEntry) tracked.Attempts++;
            double until = now + FirstWaitSeconds * Math.Pow(2d, tracked.Attempts - 1);
            if (tracked.NextAllowed < until) tracked.NextAllowed = until;
        }

        /// <summary>Forgets every entry the host's snapshot no longer lacks.</summary>
        internal void Keep(List<FishReportEntry> stillMissing)
        {
            if (entries.Count == 0) return;
            var keep = new HashSet<string>(StringComparer.Ordinal);
            if (stillMissing != null)
                for (int i = 0; i < stillMissing.Count; i++) keep.Add(stillMissing[i].Key);
            var gone = new List<string>();
            foreach (string key in entries.Keys)
                if (!keep.Contains(key)) gone.Add(key);
            for (int i = 0; i < gone.Count; i++) entries.Remove(gone[i]);
        }

        /// <summary>Starts a new sync session: nothing is waited for or counted.</summary>
        internal void Reset()
        {
            entries.Clear();
            window.Clear();
        }

        private void DropOld(double now)
        {
            while (window.Count > 0 && now - window.Peek() >= WindowSeconds) window.Dequeue();
        }
    }
}
