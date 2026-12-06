using System;
using System.Globalization;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        // Kept in a narrow partial, next to its pure rule, so the boundary
        // suite executes the same retire decision as the full-snapshot apply.

        /// <summary>
        /// The facts of one drop the table does not describe. The route and the
        /// withheld term are read by the loop in ApplyDrops. The custody facts
        /// are read here, cheapest first: the host's two records are read only
        /// of a drop that is registered under a name this machine minted and
        /// announced, because only then can they change the verdict.
        /// Reads only; an instance method because the host-acceptance record
        /// it reads belongs to this component.
        /// </summary>
        private SnapshotDropRetirementFacts ReadSnapshotDropRetirementFacts(
            DropResGameObject drop,
            bool onWorldRoute,
            bool withheld,
            SnapshotReceiveLease receiveLease)
        {
            var facts = new SnapshotDropRetirementFacts
            {
                OnWorldRoute = onWorldRoute,
                Withheld = withheld
            };
            CombatSync combat = CombatSync.Instance;
            string knownNetId = combat?.GetKnownDropNetId(drop);
            if (combat == null || !CombatSync.IsValidDropNetId(knownNetId) ||
                !combat.TryGetSnapshotDropRegistration(
                    knownNetId, out DropResGameObject bound, out _) ||
                !ReferenceEquals(bound, drop))
                return facts;
            facts.Registered = true;
            if (receiveLease?.Session == null)
                return facts;
            facts.LocallyMinted = DropNetIdOwnership.IsLocallyMinted(
                knownNetId, receiveLease.Session.LocalActorSteamId);
            facts.Announced = combat.IsAnnouncedDropCreate(knownNetId);
            if (!SnapshotDropRetirementRule.InLocalCustody(facts))
                return facts;
            facts.HostAccepted = HasCurrentHostAcceptedDropCustody(
                knownNetId, drop, combat, receiveLease);
            facts.HostCreated = combat.HasSnapshotDropHostCreateCustody(
                knownNetId, drop, receiveLease.Session, receiveLease.Save,
                receiveLease.WorldRoot, receiveLease.DropList, receiveLease.DropObjects);
            return facts;
        }
    }

    /// <summary>
    /// What one drop that the table does not describe is to this machine.
    /// </summary>
    internal struct SnapshotDropRetirementFacts
    {
        /// <summary>
        /// The drop is on the world snapshot route: it is not floor-owned.
        /// </summary>
        internal bool OnWorldRoute;

        /// <summary>
        /// The host withholds the drop (P1-02): its absence from the table
        /// says nothing about it.
        /// </summary>
        internal bool Withheld;

        /// <summary>A name is bound to this exact drop in this session's registry.</summary>
        internal bool Registered;

        /// <summary>
        /// The name was minted on this machine: its owner is this machine's
        /// Steam id.
        /// </summary>
        internal bool LocallyMinted;

        /// <summary>
        /// This machine handed the drop's create to the transport
        /// (CombatSync's announced-create mark).
        /// </summary>
        internal bool Announced;

        /// <summary>
        /// A host frame named this registration and was published
        /// (InventorySync.hostAcceptedDropCustody).
        /// </summary>
        internal bool HostAccepted;

        /// <summary>
        /// The authenticated host's create, or its repeat of this machine's,
        /// was recorded for this registration
        /// (CombatSync.authenticatedHostDropCreates).
        /// </summary>
        internal bool HostCreated;
    }

    /// <summary>Whether the stale-snapshot cleanup may retire one drop.</summary>
    internal enum SnapshotDropRetirementVerdict : byte
    {
        /// <summary>
        /// The drop stays, untouched. The zero value, so facts that were never
        /// read retire nothing.
        /// </summary>
        Keep = 0,

        /// <summary>The table does not describe the drop and nothing holds it here.</summary>
        Retire = 1
    }

    /// <summary>
    /// Pure rule of the full-snapshot cleanup that retires local drops the
    /// host's table does not describe. Such a drop is retired unless it is
    /// off the world route, or withheld (P1-02: the host never described a
    /// drop it cannot serialize), or in local custody. A drop is in local
    /// custody when it is this machine's own announced create and the host
    /// has not ruled on it: registered under a name this machine minted,
    /// announced to the host, and neither named yet by a published host frame
    /// nor confirmed by the host's own create. A frame the host captured
    /// before it processed that create does not name the drop, and that must
    /// not collect and destroy it. Everything else is retired as it always
    /// was: a drop that was never announced, such as a joining machine's
    /// save-restored drop whose name a snapshot capture minted, and a drop
    /// the host has accepted or created.
    /// </summary>
    internal static class SnapshotDropRetirementRule
    {
        /// <summary>
        /// This machine's own announced create that the host has not ruled on.
        /// </summary>
        internal static bool InLocalCustody(SnapshotDropRetirementFacts facts) =>
            facts.Registered && facts.LocallyMinted && facts.Announced &&
            !facts.HostAccepted && !facts.HostCreated;

        internal static SnapshotDropRetirementVerdict Decide(SnapshotDropRetirementFacts facts) =>
            facts.OnWorldRoute && !facts.Withheld && !InLocalCustody(facts)
                ? SnapshotDropRetirementVerdict.Retire
                : SnapshotDropRetirementVerdict.Keep;
    }

    /// <summary>
    /// Who minted a drop's network id. A canonical id is "owner:serial", where
    /// the owner is the Steam id of the machine that minted it
    /// (DropIdentityLifetimeState's allocator). Shared by
    /// CombatSync.NotifyLocalDropCreated, which marks an announced create only
    /// for a name this machine minted, and by the stale-snapshot rule.
    /// </summary>
    internal static class DropNetIdOwnership
    {
        /// <summary>
        /// Whether the id is canonical (CombatSync.IsValidDropNetId) and its
        /// owner is <paramref name="localSteamId"/>.
        /// </summary>
        internal static bool IsLocallyMinted(string netId, ulong localSteamId)
        {
            if (localSteamId == 0UL || !CombatSync.IsValidDropNetId(netId))
                return false;
            string owner = localSteamId.ToString(CultureInfo.InvariantCulture) + ":";
            return netId.Length > owner.Length &&
                   netId.StartsWith(owner, StringComparison.Ordinal);
        }
    }
}
