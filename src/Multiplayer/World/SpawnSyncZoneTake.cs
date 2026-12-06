using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One container's share of a building cost that the builder's native take removed
    /// from zone storage (decision EE). Only zone containers appear here.
    /// </summary>
    internal struct ZoneTakeEntry
    {
        public long ContainerUniqueId;
        public string ContainerObjId;
        public string ItemId;
        public int Count;
    }

    /// <summary>One native removal observed around the approved placement, by source.</summary>
    internal struct ZoneTakeRow
    {
        public bool FromZoneContainer;
        public long ContainerUniqueId;
        public string ContainerObjId;
        public string ItemId;
        public int Count;
    }

    internal enum ZoneTakeRefusal : byte
    {
        None = 0,
        Shape = 1,
        Repeated = 2,
        ContainerMissing = 3,
        ContainerNotAdmitted = 4,
        ContainerOutsideZone = 5,
        ItemAbsent = 6,
        CountAboveHeld = 7,
    }

    /// <summary>The host's view of one named container, read once before any removal.</summary>
    internal sealed class ZoneTakeContainerView
    {
        public bool Found;
        public bool Admitted;
        public string ObjId = string.Empty;
        public string ZoneId = string.Empty;
        public Func<string, int> HeldCount;
    }

    /// <summary>
    /// Pure rules for the shared take (decision EE): how a native take splits by source, how
    /// the take is written and read inside the spawn-sync placement request, and how the host
    /// checks it. Nothing here touches the game; the production glue calls these rules.
    /// </summary>
    internal static class SpawnSyncZoneTakeRules
    {
        internal const int MaxEntries = 64;
        internal const int MaxCount = 100000;
        internal const int MaxTextBytes = 256;

        /// <summary>
        /// Splits the native rows. The personal part (player inventory and bags) is what the
        /// builder may be refunded; the zone part is only ever taken by the host check.
        /// </summary>
        internal static void Split(
            IList<ZoneTakeRow> rows,
            List<KeyValuePair<string, int>> personalOut,
            List<ZoneTakeEntry> zoneOut)
        {
            personalOut.Clear();
            zoneOut.Clear();
            if (rows == null) return;
            for (int i = 0; i < rows.Count; i++)
            {
                ZoneTakeRow row = rows[i];
                if (row.Count <= 0) continue;
                if (row.FromZoneContainer)
                {
                    zoneOut.Add(new ZoneTakeEntry
                    {
                        ContainerUniqueId = row.ContainerUniqueId,
                        ContainerObjId = row.ContainerObjId,
                        ItemId = row.ItemId,
                        Count = row.Count
                    });
                }
                else
                {
                    personalOut.Add(new KeyValuePair<string, int>(row.ItemId, row.Count));
                }
            }
        }

        /// <summary>
        /// Plans the concrete item ids a native take can remove, one set per cost line. A cost line
        /// with several quality levels has one set of concrete ids (its quality members); a plain
        /// cost line has its own id. The split is exact only when no id belongs to two lines; then
        /// false, and the caller keeps today's flow for that recipe (it is never declined).
        /// </summary>
        internal static bool TryPlanCandidates(IList<string[]> sets, out List<string> ids)
        {
            ids = new List<string>();
            if (sets == null) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < sets.Count; i++)
            {
                string[] set = sets[i];
                if (set == null || set.Length == 0) return false;
                for (int j = 0; j < set.Length; j++)
                {
                    if (!IsText(set[j]) || !seen.Add(set[j])) return false;
                    ids.Add(set[j]);
                }
            }
            return true;
        }

        /// <summary>
        /// The host's check, run before any removal. Every named container must be admitted,
        /// lie in the placement's zone, be the named object, and hold the named count. Each
        /// container and item pair may appear once per placement.
        /// </summary>
        internal static ZoneTakeRefusal Evaluate(
            IList<ZoneTakeEntry> entries,
            string placementZoneId,
            Func<long, ZoneTakeContainerView> resolve)
        {
            if (entries == null || entries.Count == 0) return ZoneTakeRefusal.None;
            if (entries.Count > MaxEntries || resolve == null || string.IsNullOrEmpty(placementZoneId))
                return ZoneTakeRefusal.Shape;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < entries.Count; i++)
            {
                ZoneTakeEntry entry = entries[i];
                if (!IsText(entry.ContainerObjId) || !IsText(entry.ItemId) ||
                    entry.Count <= 0 || entry.Count > MaxCount)
                    return ZoneTakeRefusal.Shape;
                if (!seen.Add(entry.ContainerUniqueId.ToString() + "\u0001" + entry.ItemId))
                    return ZoneTakeRefusal.Repeated;

                ZoneTakeContainerView view = resolve(entry.ContainerUniqueId);
                if (view == null || !view.Found || view.HeldCount == null)
                    return ZoneTakeRefusal.ContainerMissing;
                if (!view.Admitted)
                    return ZoneTakeRefusal.ContainerNotAdmitted;
                if (!string.Equals(view.ZoneId, placementZoneId, StringComparison.Ordinal))
                    return ZoneTakeRefusal.ContainerOutsideZone;
                if (!string.Equals(view.ObjId, entry.ContainerObjId, StringComparison.Ordinal))
                    return ZoneTakeRefusal.ContainerMissing;
                int held = view.HeldCount(entry.ItemId);
                if (held <= 0) return ZoneTakeRefusal.ItemAbsent;
                if (held < entry.Count) return ZoneTakeRefusal.CountAboveHeld;
            }
            return ZoneTakeRefusal.None;
        }

        internal static void Write(BinaryWriter writer, IList<ZoneTakeEntry> entries)
        {
            int count = entries == null ? 0 : entries.Count;
            writer.Write(count);
            for (int i = 0; i < count; i++)
            {
                ZoneTakeEntry entry = entries[i];
                writer.Write(entry.ContainerUniqueId);
                WriteText(writer, entry.ContainerObjId);
                WriteText(writer, entry.ItemId);
                writer.Write(entry.Count);
            }
        }

        /// <summary>Reads the take list; false when the frame is malformed or out of bounds.</summary>
        internal static bool TryRead(BinaryReader reader, out List<ZoneTakeEntry> entries)
        {
            entries = new List<ZoneTakeEntry>();
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxEntries) return false;
            for (int i = 0; i < count; i++)
            {
                var entry = new ZoneTakeEntry();
                entry.ContainerUniqueId = reader.ReadInt64();
                if (!TryReadText(reader, out entry.ContainerObjId)) return false;
                if (!TryReadText(reader, out entry.ItemId)) return false;
                entry.Count = reader.ReadInt32();
                entries.Add(entry);
            }
            return true;
        }

        private static bool IsText(string value) =>
            !string.IsNullOrEmpty(value) && Encoding.UTF8.GetByteCount(value) <= MaxTextBytes;

        private static void WriteText(BinaryWriter writer, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static bool TryReadText(BinaryReader reader, out string value)
        {
            value = null;
            int length = reader.ReadInt32();
            if (length < 0 || length > MaxTextBytes) return false;
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) return false;
            value = Encoding.UTF8.GetString(bytes);
            return true;
        }
    }

    /// <summary>
    /// The builder's hold on the zone containers it took from (decision EG). From the native take until the
    /// host answers the placement, the builder keeps those containers out of its own inventory snapshots, so a
    /// short local copy never reaches the host. A refusal hands back the exact taken entries for restoring; an
    /// acceptance, a timeout, or a session change ends the hold. Only the table is pure; the glue calls it.
    /// </summary>
    internal sealed class ZoneTakeHoldTable
    {
        internal const double BoundSeconds = 10.0;

        private sealed class HoldRecord
        {
            public List<ZoneTakeEntry> Entries;
            public double DeadlineAt;
        }

        private readonly Dictionary<long, HoldRecord> holds = new Dictionary<long, HoldRecord>();
        private readonly SharedContainerHoldRegistry registry;

        /// <summary>A table with its own registry (tests and any caller that needs a private table).</summary>
        internal ZoneTakeHoldTable() : this(new SharedContainerHoldRegistry())
        {
        }

        /// <summary>
        /// A table that writes its holds into a shared registry (part a of the craft slice). The production
        /// placement table uses the one shared registry, so the one bound snapshot probe also sees craft holds.
        /// </summary>
        internal ZoneTakeHoldTable(SharedContainerHoldRegistry sharedRegistry)
        {
            registry = sharedRegistry ?? throw new ArgumentNullException(nameof(sharedRegistry));
        }

        internal int Count => holds.Count;

        /// <summary>Starts the hold of one placement's taken containers. False for an empty take or a repeated id.</summary>
        internal bool Hold(long placementId, IList<ZoneTakeEntry> entries, double now)
        {
            if (entries == null || entries.Count == 0 || holds.ContainsKey(placementId)) return false;
            var copy = new List<ZoneTakeEntry>(entries);
            holds.Add(placementId, new HoldRecord { Entries = copy, DeadlineAt = now + BoundSeconds });
            foreach (ZoneTakeEntry entry in copy) registry.Add(entry.ContainerUniqueId);
            return true;
        }

        /// <summary>True while any hold in the registry names this container; the snapshot capture skips it.</summary>
        internal bool IsHeld(long containerUniqueId) => registry.IsHeld(containerUniqueId);

        /// <summary>The host accepted the placement: the hold ends and nothing is restored.</summary>
        internal bool Accept(long placementId) => Remove(placementId, out _);

        /// <summary>The host refused the placement: the hold ends and the exact taken entries come back for restoring.</summary>
        internal bool Refuse(long placementId, out List<ZoneTakeEntry> restore)
        {
            if (Remove(placementId, out restore)) return true;
            restore = new List<ZoneTakeEntry>();
            return false;
        }

        /// <summary>Ends the holds past their bound, without restoring. Returns the released ids.</summary>
        internal int Expire(double now, List<long> released)
        {
            int count = 0;
            var due = new List<long>();
            foreach (KeyValuePair<long, HoldRecord> pair in holds)
                if (now >= pair.Value.DeadlineAt) due.Add(pair.Key);
            foreach (long id in due)
            {
                Remove(id, out _);
                released?.Add(id);
                count++;
            }
            return count;
        }

        /// <summary>Session end or a peer leaving: every hold ends, nothing is restored.</summary>
        internal void Clear()
        {
            foreach (HoldRecord hold in holds.Values)
                foreach (ZoneTakeEntry entry in hold.Entries) registry.Release(entry.ContainerUniqueId);
            holds.Clear();
        }

        private bool Remove(long placementId, out List<ZoneTakeEntry> entries)
        {
            entries = null;
            HoldRecord hold;
            if (!holds.TryGetValue(placementId, out hold)) return false;
            holds.Remove(placementId);
            entries = hold.Entries;
            foreach (ZoneTakeEntry entry in hold.Entries) registry.Release(entry.ContainerUniqueId);
            return true;
        }
    }
}
