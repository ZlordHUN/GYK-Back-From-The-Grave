using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The kind of site to which the caller attributes an item's producer claim.
    /// This vocabulary names a lane; the exact site, its assets and its
    /// decompiled evidence come from
    /// <see cref="ItemProducerRegistryPolicy"/>.
    /// </summary>
    internal enum ItemProducerKind : byte
    {
        /// <summary>No trusted producer. Never authorizes a claim.</summary>
        Unknown = 0,

        /// <summary>
        /// The item's own native definition asset. It authors the definition
        /// fields (<c>is_unique</c>, <c>multiquality_items</c>) and the shape of
        /// the four generation expressions.
        /// </summary>
        NativeDefinition,

        /// <summary>A drop/loot table entry, including organ and soul templates.</summary>
        DropTable,

        /// <summary>A craft recipe's output definition.</summary>
        CraftRecipe,

        /// <summary>A quest, milestone or story reward definition.</summary>
        QuestReward,

        /// <summary>A named expression evaluated at a generation site.</summary>
        SmartExpression,

        /// <summary>
        /// A move of an already-authored item between containers (chest, autopsy
        /// table, inventory). It carries a claim but never authors one.
        /// </summary>
        ContainerTransfer,

        /// <summary>An accepted trade settlement.</summary>
        Trade,

        /// <summary>A world drop or drop claim.</summary>
        WorldDrop,

        /// <summary>An autopsy extraction.</summary>
        Autopsy,

        /// <summary>
        /// The overhead identity/presence projection. It carries an item id and a
        /// synthetic count of one, and can carry no claim at all.
        /// </summary>
        SessionProjection
    }

    /// <summary>Closed reasons a producer-custody decision refused an install.</summary>
    internal enum ItemProducerFailure : byte
    {
        None,

        /// <summary>The target has no ownership context or no owner identity.</summary>
        UnspecifiedTarget,

        /// <summary>The claim names no producer at all.</summary>
        MissingProducer,

        /// <summary>The producer is not one of the audited authoring sites.</summary>
        UnknownProducer,

        /// <summary>The producer's owner is missing or is not a real identity.</summary>
        UnresolvedProducerOwner,

        /// <summary>The producer belongs to another campaign than the target.</summary>
        ForeignCampaign,

        /// <summary>A character-scoped producer cannot target another character.</summary>
        ForeignCharacter,

        /// <summary>
        /// The attributed site's audited role cannot originate an item install:
        /// it is proven only to read, compare, display or remove an item, or no
        /// source proves its role at all.
        /// </summary>
        ProducerSiteNotAuthoring,

        /// <summary>
        /// A worker reference was not resolved through its worker custody. One
        /// tree may name several workers, and every one of them must resolve.
        /// </summary>
        WorkerCustodyUnresolved,

        /// <summary>The resolved worker custody belongs to another campaign.</summary>
        WorkerCustodyOutOfCampaign,

        /// <summary>A projection or a projected target can carry no claim.</summary>
        ProjectionCarriesNoClaim,

        /// <summary>The aggregated claim exceeded its audited bound.</summary>
        ClaimBoundExceeded,

        /// <summary>The claim counters or worker identities contradict one another.</summary>
        InvalidClaim
    }

    /// <summary>
    /// The bounded aggregate of the producer claims of one decoded item tree.
    /// Counts are bounded so a hostile document cannot grow the claim without
    /// limit, and the worker identities are remembered exactly because custody
    /// is resolved by identity, never by a count.
    /// </summary>
    internal struct ItemProducerClaim
    {
        /// <summary>Items in the tree that carry at least one claim.</summary>
        public int Nodes;

        /// <summary>Generation fields: <c>linked_id</c>, <c>chance_group</c>.</summary>
        public int GenerationFields;

        /// <summary>
        /// Definition fields that describe a generator: <c>is_unique</c> and a
        /// non-empty <c>multiquality_items</c> family.
        /// </summary>
        public int DefinitionFields;

        /// <summary>Numerically resolved roll values (chance/range constants).</summary>
        public int RollFields;

        /// <summary>
        /// Unresolved producer expression text. It is never evaluated and always
        /// needs a generation site. (The decode path refuses to evaluate it.)
        /// </summary>
        public int ProducerTextFields;

        /// <summary>
        /// Atoms no policy classifies. Structurally admitted by the atom policy
        /// and reported here, but they never acquire an owner or authority.
        /// </summary>
        public int UnclassifiedAtoms;

        /// <summary>How many items referenced a worker.</summary>
        public int WorkerReferences;

        /// <summary>
        /// Every distinct worker identity the tree references, ascending and
        /// strictly increasing, or null when it references none. One character
        /// inventory can legitimately hold items from several workers, so this
        /// is a bounded set and not a single id.
        /// <para>
        /// This is descriptive, caller-owned data, not an immutable receipt.
        /// Consumers revalidate it before deciding custody. Merging never lends
        /// an input array to the output, so changing an operand cannot silently
        /// change an already aggregated claim.
        /// </para>
        /// </summary>
        public long[] WorkerIds;

        /// <summary>The lowest referenced worker identity, or 0 for none.</summary>
        public long WorkerUniqueId =>
            WorkerIds == null || WorkerIds.Length == 0 ? 0L : WorkerIds[0];

        /// <summary>How many distinct workers the tree references.</summary>
        public int WorkerCount => WorkerIds == null ? 0 : WorkerIds.Length;

        /// <summary>
        /// The tree names several distinct workers. This is ordinary descriptive
        /// state for a container that holds items from more than one worker; the
        /// strict install gate then requires every identity to resolve.
        /// </summary>
        public bool MultipleWorkerIds => WorkerCount > 1;

        /// <summary>True when the tree claims anything a producer must author.</summary>
        public bool HasClaim => ClaimsGeneration || ClaimsWorkerCustody;

        /// <summary>True when the claim carries generation metadata or expression text.</summary>
        public bool ClaimsGeneration =>
            GenerationFields > 0 || DefinitionFields > 0 || RollFields > 0 ||
            ProducerTextFields > 0;

        /// <summary>True when the claim names a campaign worker.</summary>
        public bool ClaimsWorkerCustody => WorkerReferences > 0;
    }

    /// <summary>
    /// Where a decoded item tree is about to be installed. The owner identity is
    /// part of the target, so "install the host's item onto another character"
    /// is expressible and refusable rather than implicit in a caller's intent.
    /// </summary>
    internal struct ItemInstallTarget
    {
        public ItemOwnershipContext Context;

        /// <summary>The campaign that owns the target container or record.</summary>
        public Guid CampaignId;

        /// <summary>The exact character record owner, or 0 for a campaign container.</summary>
        public ulong CharacterSteamId;

        internal bool IsCharacterRecord => CharacterSteamId != 0;

        /// <summary>
        /// Builds a target. A character-record context requires the character
        /// identity; a campaign context requires it to be absent; every context
        /// requires the owning campaign, because cross-campaign custody is
        /// refusable only if the target names its campaign.
        /// </summary>
        internal static bool TryCreate(
            ItemOwnershipContext context,
            Guid campaignId,
            ulong characterSteamId,
            out ItemInstallTarget target,
            out ItemProducerFailure failure)
        {
            target = default(ItemInstallTarget);
            failure = ItemProducerFailure.UnspecifiedTarget;
            if ((context != ItemOwnershipContext.CampaignWorldState &&
                 context != ItemOwnershipContext.SteamIdCharacterState &&
                 context != ItemOwnershipContext.SessionActorProjection) ||
                campaignId == Guid.Empty)
                return false;
            if (context == ItemOwnershipContext.SteamIdCharacterState)
            {
                if (characterSteamId == 0) return false;
            }
            else if (characterSteamId != 0)
            {
                return false;
            }
            target = new ItemInstallTarget
            {
                Context = context,
                CampaignId = campaignId,
                CharacterSteamId = characterSteamId
            };
            failure = ItemProducerFailure.None;
            return true;
        }
    }

    /// <summary>
    /// Bounded per-tree aggregation. Collect identities once and publish one
    /// sorted array, avoiding quadratic immutable unions in large inventories.
    /// A failed add poisons the builder so a partial result cannot escape.
    /// </summary>
    internal sealed class ItemProducerClaimBuilder
    {
        private ItemProducerClaim counters;
        // The sum of each admitted node's distinct IDs cannot exceed its worker
        // reference count (and therefore the total 8192-node bound). Accumulate
        // those bounded values and sort once: peer-chosen Int64 IDs can all have
        // the same default hash, making a HashSet quadratic under hostile input.
        private readonly List<long> workers = new List<long>();
        private ItemProducerFailure refusal;

        internal bool TryAdd(in ItemProducerClaim node, out ItemProducerFailure failure)
        {
            failure = refusal;
            if (refusal != ItemProducerFailure.None) return false;
            if (!ItemProducerCustodyPolicy.TryValidateClaim(in node, out failure))
            {
                refusal = failure;
                return false;
            }
            // All other counter bounds follow from the per-node invariants and
            // total node bound; diagnostic atoms also occur on claim-free nodes.
            if (counters.Nodes + node.Nodes > ItemProducerCustodyPolicy.MaxClaimNodes ||
                counters.UnclassifiedAtoms + node.UnclassifiedAtoms >
                    ItemProducerCustodyPolicy.MaxUnclassifiedAtoms)
            {
                refusal = failure = ItemProducerFailure.ClaimBoundExceeded;
                return false;
            }
            counters.Nodes += node.Nodes;
            counters.GenerationFields += node.GenerationFields;
            counters.DefinitionFields += node.DefinitionFields;
            counters.RollFields += node.RollFields;
            counters.ProducerTextFields += node.ProducerTextFields;
            counters.UnclassifiedAtoms += node.UnclassifiedAtoms;
            counters.WorkerReferences += node.WorkerReferences;
            if (node.WorkerIds != null)
                for (int i = 0; i < node.WorkerIds.Length; i++)
                    workers.Add(node.WorkerIds[i]);
            failure = ItemProducerFailure.None;
            return true;
        }

        internal bool TryBuild(out ItemProducerClaim claim, out ItemProducerFailure failure)
        {
            claim = default(ItemProducerClaim);
            failure = refusal;
            if (refusal != ItemProducerFailure.None) return false;
            ItemProducerClaim candidate = counters;
            if (workers.Count > 0)
            {
                candidate.WorkerIds = workers.ToArray();
                Array.Sort(candidate.WorkerIds);
                int unique = 1;
                for (int i = 1; i < candidate.WorkerIds.Length; i++)
                    if (candidate.WorkerIds[i] != candidate.WorkerIds[unique - 1])
                        candidate.WorkerIds[unique++] = candidate.WorkerIds[i];
                if (unique != candidate.WorkerIds.Length)
                    Array.Resize(ref candidate.WorkerIds, unique);
            }
            if (!ItemProducerCustodyPolicy.TryValidateClaim(in candidate, out failure))
                return false;
            claim = candidate;
            return true;
        }
    }

    /// <summary>
    /// The worker custody one operation resolved, or failed to resolve, for the
    /// worker references an item claims. The caller supplies the campaign and the
    /// native worker identities it resolved. Construction checks their mutual
    /// consistency; it does not query a registry or independently prove the
    /// resolution.
    /// <para>
    /// One custody tuple covers a bounded set of identities because a single
    /// container may hold items referencing several native workers. The
    /// resolution flag is one flag for the whole set: a caller that resolved only
    /// some of the identities it carries must pass <c>false</c>, and the install
    /// then fails on coverage rather than silently installing the rest.
    /// </para>
    /// <para>
    /// The identities are private and copied on the way in, so no holder of a
    /// custody value can shrink, reorder or extend the set after construction and
    /// no caller's scratch array can change a custody it already published. A
    /// directly initialized value therefore carries no identities at all. The
    /// public campaign/resolution fields remain caller assertions, not registry
    /// evidence: changing them does not establish actual worker ownership.
    /// </para>
    /// </summary>
    internal struct ItemWorkerCustody
    {
        /// <summary>The campaign the registry says owns these workers.</summary>
        public Guid CampaignId;

        /// <summary>True only when the registry resolved every id in this record.</summary>
        public bool Resolved;

        private long[] _ids;

        /// <summary>The lowest resolved worker identity, or 0 for none.</summary>
        internal long WorkerUniqueId => _ids == null || _ids.Length == 0 ? 0L : _ids[0];

        /// <summary>How many distinct worker identities this custody carries.</summary>
        internal int WorkerCount => _ids == null ? 0 : _ids.Length;

        /// <summary>
        /// True only when this custody resolved the identity and holds it. A
        /// custody record that never resolved anything covers nothing.
        /// </summary>
        internal bool Covers(long workerUniqueId)
        {
            if (!Resolved || _ids == null) return false;
            return Array.BinarySearch(_ids, workerUniqueId) >= 0;
        }

        /// <summary>
        /// True only when this custody resolved every supplied identity. A tree
        /// that names no worker needs no coverage; a tree that names any worker
        /// needs all of them, so a mixed-worker container cannot be installed on
        /// the strength of one resolved identity.
        /// </summary>
        internal bool CoversAll(long[] workerUniqueIds)
        {
            if (workerUniqueIds == null || workerUniqueIds.Length == 0) return true;
            if (!Resolved || _ids == null) return false;
            for (int i = 0; i < workerUniqueIds.Length; i++)
            {
                if (!Covers(workerUniqueIds[i])) return false;
            }
            return true;
        }

        /// <summary>Rechecks this record's shape before it authorizes anything.</summary>
        internal bool IsValidShape()
            => IsValidSet(CampaignId, _ids, Resolved);

        internal static bool TryCreate(
            Guid campaignId,
            long workerUniqueId,
            bool resolved,
            out ItemWorkerCustody custody,
            out ItemProducerFailure failure)
        {
            if (workerUniqueId < 0)
            {
                custody = default(ItemWorkerCustody);
                failure = ItemProducerFailure.UnresolvedProducerOwner;
                return false;
            }
            long[] ids = workerUniqueId > 0 ? new[] { workerUniqueId } : null;
            return TryCreateSet(campaignId, ids, resolved, out custody, out failure);
        }

        internal static bool TryCreateSet(
            Guid campaignId,
            long[] workerUniqueIds,
            bool resolved,
            out ItemWorkerCustody custody,
            out ItemProducerFailure failure)
        {
            custody = default(ItemWorkerCustody);
            failure = ItemProducerFailure.UnresolvedProducerOwner;
            if (!IsValidSet(campaignId, workerUniqueIds, resolved)) return false;
            custody = new ItemWorkerCustody
            {
                CampaignId = campaignId,
                Resolved = resolved,
                _ids = workerUniqueIds == null || workerUniqueIds.Length == 0
                    ? null : (long[])workerUniqueIds.Clone()
            };
            failure = ItemProducerFailure.None;
            return true;
        }

        internal static bool IsValid(Guid campaignId, long workerUniqueId, bool resolved)
        {
            if (workerUniqueId < 0) return false;
            long[] ids = workerUniqueId > 0 ? new[] { workerUniqueId } : null;
            return IsValidSet(campaignId, ids, resolved);
        }

        /// <summary>
        /// Checks the shape of one custody record: an absent set needs no
        /// campaign and cannot claim resolution, a present set needs its campaign
        /// and must be bounded, ascending and strictly increasing.
        /// </summary>
        internal static bool IsValidSet(Guid campaignId, long[] workerUniqueIds,
            bool resolved)
        {
            if (workerUniqueIds == null || workerUniqueIds.Length == 0)
                return campaignId == Guid.Empty && !resolved;
            if (campaignId == Guid.Empty) return false;
            if (workerUniqueIds.Length > ItemProducerCustodyPolicy.MaxWorkerIds)
                return false;
            long previous = 0L;
            for (int i = 0; i < workerUniqueIds.Length; i++)
            {
                long id = workerUniqueIds[i];
                if (id <= previous) return false;
                previous = id;
            }
            return true;
        }
    }

    /// <summary>
    /// One caller-supplied producer tuple: the exact audited site, the campaign
    /// it acts for, the character it acts as (0 for a campaign-wide action) and,
    /// when it carries worker-bearing items, the exact worker custody it
    /// resolved. The caller must establish this attribution from the operation it
    /// performed. Construction checks the tuple's shape and that the named site
    /// is audited; it cannot prove that the operation happened or that a live
    /// worker registry resolved the claimed custody.
    /// </summary>
    internal sealed class ItemProducerEvidence
    {
        private ItemProducerEvidence(
            ItemProducerKind kind, string site, ItemProducerSiteRole siteRole,
            Guid campaignId, ulong characterSteamId, in ItemWorkerCustody workerCustody)
        {
            Kind = kind;
            Site = site;
            SiteRole = siteRole;
            CampaignId = campaignId;
            CharacterSteamId = characterSteamId;
            WorkerCustody = workerCustody;
        }

        internal ItemProducerKind Kind { get; }

        /// <summary>The audited site name this attribution resolves to.</summary>
        internal string Site { get; }

        /// <summary>The role both audited sources prove for <see cref="Site"/>.</summary>
        internal ItemProducerSiteRole SiteRole { get; }

        internal Guid CampaignId { get; }
        internal ulong CharacterSteamId { get; }
        internal ItemWorkerCustody WorkerCustody { get; }

        internal long WorkerUniqueId => WorkerCustody.WorkerUniqueId;

        /// <summary>
        /// True only when the worker registry resolved this exact id inside its
        /// campaign. A caller that has no registry integration must pass false,
        /// and a worker-carrying claim is then refused instead of guessed.
        /// </summary>
        internal bool WorkerCustodyResolved => WorkerCustody.Resolved;

        internal Guid WorkerCustodyCampaignId => WorkerCustody.CampaignId;

        internal bool IsCharacterScoped => CharacterSteamId != 0;

        /// <summary>
        /// True only when the audited role of <see cref="Site"/> proves the site
        /// can hand an item spec to a materializing sink or duplicate an existing
        /// item. A site proven only to interrogate, and a site with no role proof,
        /// return false.
        /// </summary>
        internal bool AdmitsClaim =>
            SiteRole == ItemProducerSiteRole.Authoring ||
            SiteRole == ItemProducerSiteRole.Carry;

        /// <summary>True only when this custody resolved every supplied worker.</summary>
        internal bool CoversWorkers(long[] workerUniqueIds)
            => WorkerCustody.CoversAll(workerUniqueIds);

        internal static bool TryCreate(
            ItemProducerKind kind,
            string site,
            Guid campaignId,
            ulong characterSteamId,
            out ItemProducerEvidence evidence,
            out ItemProducerFailure failure)
            => TryCreate(kind, site, campaignId, characterSteamId,
                default(ItemWorkerCustody), out evidence, out failure);

        internal static bool TryCreate(
            ItemProducerKind kind,
            string site,
            Guid campaignId,
            ulong characterSteamId,
            in ItemWorkerCustody workerCustody,
            out ItemProducerEvidence evidence,
            out ItemProducerFailure failure)
        {
            evidence = null;
            failure = ItemProducerFailure.UnknownProducer;
            if (!IsKnownKind(kind)) return false;

            // The attribution must name a site one audited source proves. A
            // fabricated, misspelled or unclassified site is refused here so no
            // later rule can credit it with a claim.
            if (!ItemProducerRegistryPolicy.TryResolve(site, out string normalized,
                    out ItemProducerSiteRole role))
                return false;

            failure = ItemProducerFailure.UnresolvedProducerOwner;
            if (campaignId == Guid.Empty || !workerCustody.IsValidShape()) return false;
            evidence = new ItemProducerEvidence(kind, normalized, role, campaignId,
                characterSteamId, workerCustody);
            failure = ItemProducerFailure.None;
            return true;
        }

        internal static bool IsKnownKind(ItemProducerKind kind)
        {
            switch (kind)
            {
                case ItemProducerKind.NativeDefinition:
                case ItemProducerKind.DropTable:
                case ItemProducerKind.CraftRecipe:
                case ItemProducerKind.QuestReward:
                case ItemProducerKind.SmartExpression:
                case ItemProducerKind.ContainerTransfer:
                case ItemProducerKind.Trade:
                case ItemProducerKind.WorldDrop:
                case ItemProducerKind.Autopsy:
                case ItemProducerKind.SessionProjection:
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Decides whether a producer claim may be installed into an exact
    /// target. This is custody, not value semantics: the decoder already
    /// proved the claim coherent and never evaluated its expressions. This
    /// policy checks the supplied attribution against the install target.
    /// <para>
    /// The rules are deliberately attribution-first and deliberately narrow.
    /// A claim with no producer is refused rather than trusted; the producer's
    /// site must be one the assets and the decompiled implementation both prove
    /// can originate an item; a producer may act only inside its own campaign; a
    /// character-scoped producer may act only as itself; and every worker
    /// reference installs only through the worker custody the registry resolved
    /// for this exact campaign. An item that claims nothing needs no producer,
    /// but still needs a valid target and a consistent claim summary.
    /// </para>
    /// <para>
    /// What this does not prove: which roll produced a particular value. A
    /// generation field or an unevaluated expression is carried state that
    /// legitimate copies, trades and saves preserve, so the gate admits it from
    /// any site whose role can originate an install. It never evaluates the
    /// expression, and it does not claim a per-field author for
    /// <c>chance_group</c> or for the two chance expressions, which
    /// <see cref="ItemProducerRegistryPolicy.GetFieldsNotDerivable"/> records as
    /// not derivable here.
    /// </para>
    /// </summary>
    internal static class ItemProducerCustodyPolicy
    {
        /// <summary>Matches the decoder's own item node bound.</summary>
        internal const int MaxClaimNodes = 8192;

        /// <summary>
        /// At most one worker identity occurs per item node. Use that existing
        /// structural limit, not an unrelated smaller custody limit: ordinary
        /// save decoding also aggregates these claims and must keep accepting
        /// trees that already satisfy its node/byte/depth bounds.
        /// </summary>
        internal const int MaxWorkerIds = MaxClaimNodes;

        /// <summary>
        /// The two generation fields and two definition fields per item.
        /// </summary>
        internal const int MaxClaimFields = 2 * MaxClaimNodes;

        /// <summary>The four SmartExpression fields per item.</summary>
        internal const int MaxExpressionClaimFields = 4 * MaxClaimNodes;

        /// <summary>
        /// Every structurally admitted node may contain a full unknown atom bag.
        /// Counting diagnostics must not narrow the decoder's existing bounds.
        /// </summary>
        internal const int MaxUnclassifiedAtoms =
            ItemParameterAtomPolicy.MaxParameterAtoms * MaxClaimNodes;

        /// <summary>
        /// Aggregates claims without imposing install authority on structural
        /// admission. Several worker identities are remembered exactly and
        /// decided by the strict custody gate. A failure publishes no partial
        /// aggregate.
        /// </summary>
        internal static bool TryCombine(
            in ItemProducerClaim accumulated,
            in ItemProducerClaim node,
            out ItemProducerClaim combined,
            out ItemProducerFailure failure)
        {
            // Callers may combine into either input variable. Copy both before
            // clearing the out parameter so an aliased input is not erased.
            ItemProducerClaim left = accumulated;
            ItemProducerClaim right = node;
            combined = default(ItemProducerClaim);
            if (!TryValidateClaim(in left, out failure) ||
                !TryValidateClaim(in right, out failure))
                return false;

            // Valid input counters are small enough that pairwise addition
            // cannot overflow Int32. The final validation checks group bounds.
            bool bounded = TryMergeWorkerIds(left.WorkerIds, right.WorkerIds,
                out long[] workerIds);
            var candidate = new ItemProducerClaim
            {
                Nodes = left.Nodes + right.Nodes,
                GenerationFields = left.GenerationFields + right.GenerationFields,
                DefinitionFields = left.DefinitionFields + right.DefinitionFields,
                RollFields = left.RollFields + right.RollFields,
                ProducerTextFields = left.ProducerTextFields + right.ProducerTextFields,
                UnclassifiedAtoms = left.UnclassifiedAtoms + right.UnclassifiedAtoms,
                WorkerReferences = left.WorkerReferences + right.WorkerReferences,
                WorkerIds = workerIds
            };
            if (!bounded)
            {
                failure = ItemProducerFailure.ClaimBoundExceeded;
                return false;
            }
            if (!TryValidateClaim(in candidate, out failure))
                return false;
            combined = candidate;
            return true;
        }

        /// <summary>
        /// Copies the sorted union without sharing either caller-owned input
        /// array. Returns false when the union exceeds the structural bound.
        /// </summary>
        private static bool TryMergeWorkerIds(long[] left, long[] right,
            out long[] merged)
        {
            if (left == null)
            {
                merged = right == null ? null : (long[])right.Clone();
                return true;
            }
            if (right == null)
            {
                merged = (long[])left.Clone();
                return true;
            }
            if (ContainsAll(left, right))
            {
                merged = (long[])left.Clone();
                return true;
            }
            int capacity = Math.Min(left.Length + right.Length, MaxWorkerIds + 1);
            var scratch = new long[capacity];
            int count = 0;
            int i = 0;
            int j = 0;
            while (i < left.Length || j < right.Length)
            {
                long next;
                if (j >= right.Length || (i < left.Length && left[i] < right[j]))
                {
                    next = left[i++];
                }
                else if (i >= left.Length || right[j] < left[i])
                {
                    next = right[j++];
                }
                else
                {
                    next = left[i];
                    i++;
                    j++;
                }
                if (count >= capacity)
                {
                    merged = null;
                    return false;
                }
                scratch[count++] = next;
            }
            var union = new long[count];
            Array.Copy(scratch, union, count);
            merged = union;
            return true;
        }

        private static bool ContainsAll(long[] haystack, long[] needles)
        {
            int at = 0;
            for (int i = 0; i < needles.Length; i++)
            {
                while (at < haystack.Length && haystack[at] < needles[i]) at++;
                if (at >= haystack.Length || haystack[at] != needles[i]) return false;
                at++;
            }
            return true;
        }

        /// <summary>
        /// Checks the shape of a descriptive claim, including its worker
        /// identity set. This does not bind a claim to an Item; an install caller
        /// must obtain it from that exact tree.
        /// </summary>
        internal static bool TryValidateClaim(in ItemProducerClaim claim,
            out ItemProducerFailure failure)
        {
            failure = ItemProducerFailure.InvalidClaim;
            if (claim.Nodes < 0 || claim.GenerationFields < 0 ||
                claim.DefinitionFields < 0 || claim.RollFields < 0 ||
                claim.ProducerTextFields < 0 || claim.UnclassifiedAtoms < 0 ||
                claim.WorkerReferences < 0)
                return false;

            if (claim.Nodes > MaxClaimNodes ||
                claim.GenerationFields > MaxClaimFields ||
                claim.DefinitionFields > MaxClaimFields ||
                claim.RollFields > MaxExpressionClaimFields ||
                claim.ProducerTextFields > MaxExpressionClaimFields ||
                claim.UnclassifiedAtoms > MaxUnclassifiedAtoms ||
                claim.WorkerReferences > MaxClaimNodes ||
                claim.WorkerCount > MaxWorkerIds)
            {
                failure = ItemProducerFailure.ClaimBoundExceeded;
                return false;
            }

            if (claim.GenerationFields > 2 * claim.Nodes ||
                claim.DefinitionFields > 2 * claim.Nodes ||
                claim.RollFields + claim.ProducerTextFields > 4 * claim.Nodes ||
                claim.WorkerReferences > claim.Nodes ||
                claim.Nodes > claim.GenerationFields + claim.DefinitionFields +
                    claim.RollFields + claim.ProducerTextFields + claim.WorkerReferences ||
                (claim.WorkerReferences == 0) != (claim.WorkerCount == 0) ||
                claim.WorkerCount > claim.WorkerReferences ||
                !IsAscendingDistinct(claim.WorkerIds))
                return false;

            failure = ItemProducerFailure.None;
            return true;
        }

        private static bool IsAscendingDistinct(long[] ids)
        {
            if (ids == null) return true;
            long previous = 0L;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] <= previous) return false;
                previous = ids[i];
            }
            return true;
        }

        /// <summary>
        /// The custody decision for one claim. Rules are evaluated in this exact
        /// order, and every refusal names what was missing rather than what the
        /// caller wanted.
        /// </summary>
        internal static bool Decide(
            in ItemProducerClaim claim,
            in ItemInstallTarget target,
            ItemProducerEvidence producer,
            out ItemProducerFailure failure)
        {
            failure = ItemProducerFailure.None;

            // Targets and claim summaries are mutable value types. Recheck
            // their invariants here, even for a claim-free installation.
            if (!ItemInstallTarget.TryCreate(target.Context, target.CampaignId,
                    target.CharacterSteamId, out _, out failure) ||
                !TryValidateClaim(in claim, out failure))
                return false;

            // 1. An item that claims nothing needs no producer. Structural
            //    admission of an unclassified atom also stays authority-free:
            //    it is reported in the claim, never promoted into a producer.
            if (!claim.HasClaim) return true;

            // 2. A projection is identity and presence only. It can carry no
            //    claim, and a claim can never install into it.
            if (target.Context == ItemOwnershipContext.SessionActorProjection)
            {
                failure = ItemProducerFailure.ProjectionCarriesNoClaim;
                return false;
            }

            // 3. A claim must name a producer.
            if (producer == null)
            {
                failure = ItemProducerFailure.MissingProducer;
                return false;
            }
            if (!ItemProducerEvidence.IsKnownKind(producer.Kind))
            {
                failure = ItemProducerFailure.UnknownProducer;
                return false;
            }
            if (producer.CampaignId == Guid.Empty ||
                !producer.WorkerCustody.IsValidShape())
            {
                failure = ItemProducerFailure.UnresolvedProducerOwner;
                return false;
            }
            if (producer.Kind == ItemProducerKind.SessionProjection)
            {
                failure = ItemProducerFailure.ProjectionCarriesNoClaim;
                return false;
            }

            // 4. The producer must act for the target's campaign.
            if (producer.CampaignId != target.CampaignId)
            {
                failure = ItemProducerFailure.ForeignCampaign;
                return false;
            }

            // 5. A character-scoped producer may act only as itself. A
            //    campaign-wide producer may deliver to any of its characters.
            if (producer.IsCharacterScoped &&
                producer.CharacterSteamId != target.CharacterSteamId)
            {
                failure = ItemProducerFailure.ForeignCharacter;
                return false;
            }

            // 6. The attribution must name a site an audited source classifies as
            //    originate an install. A site proven only to read, compare,
            //    display or remove an item interrogates a spec; it never hands
            //    one to a materializing sink, so crediting it with a claim would
            //    be a mis-attribution. A site with no role proof at all is
            //    refused rather than guessed at. This is site classification
            //    only, not proof that this operation ran the site or that the
            //    site can author every field in this item. Per-field attribution
            //    and actual worker-registry lookup remain separate requirements.
            if (!producer.AdmitsClaim)
            {
                failure = ItemProducerFailure.ProducerSiteNotAuthoring;
                return false;
            }

            // 7. Every worker reference installs only through the exact worker
            //    custody its registry resolved inside this campaign. A container
            //    that holds items from several workers must have resolved all of
            //    them; one resolved identity never covers the others.
            if (claim.ClaimsWorkerCustody)
            {
                if (!producer.CoversWorkers(claim.WorkerIds))
                {
                    failure = ItemProducerFailure.WorkerCustodyUnresolved;
                    return false;
                }
                if (producer.WorkerCustodyCampaignId != target.CampaignId)
                {
                    failure = ItemProducerFailure.WorkerCustodyOutOfCampaign;
                    return false;
                }
            }

            return true;
        }

        /// <summary>Short token for logs and error strings. Never includes user text.</summary>
        internal static string Describe(ItemProducerFailure failure)
        {
            switch (failure)
            {
                case ItemProducerFailure.None: return "none";
                case ItemProducerFailure.UnspecifiedTarget: return "unspecified_target";
                case ItemProducerFailure.MissingProducer: return "missing_producer";
                case ItemProducerFailure.UnknownProducer: return "unknown_producer";
                case ItemProducerFailure.UnresolvedProducerOwner: return "unresolved_producer_owner";
                case ItemProducerFailure.ForeignCampaign: return "foreign_campaign";
                case ItemProducerFailure.ForeignCharacter: return "foreign_character";
                case ItemProducerFailure.ProducerSiteNotAuthoring:
                    return "producer_site_not_authoring";
                case ItemProducerFailure.WorkerCustodyUnresolved: return "worker_custody_unresolved";
                case ItemProducerFailure.WorkerCustodyOutOfCampaign: return "worker_custody_out_of_campaign";
                case ItemProducerFailure.ProjectionCarriesNoClaim: return "projection_carries_no_claim";
                case ItemProducerFailure.ClaimBoundExceeded: return "claim_bound_exceeded";
                case ItemProducerFailure.InvalidClaim: return "invalid_claim";
                default: return "unknown";
            }
        }
    }
}
