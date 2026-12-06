using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>Closed reasons for an item atom or metadata-tuple refusal.</summary>
    internal enum ItemSemanticsFailure : byte
    {
        None,
        InvalidKey,
        UnclassifiedAtom,
        ForeignPersonalState,
        DeviceLocalState,
        DerivedState,
        SessionState,
        ShadowedScalar,
        ValueOutOfDomain,
        CrossAtomMismatch,
        InvalidSentinel,
        InvalidChanceRange,
        InvalidValueRange,
        InvalidMultiqualityFamily,
        WorkerReferenceInProjection,

        /// <summary>
        /// The tuple carries generation metadata that only a trusted producer
        /// may author. Coherent, but installing it needs the producer evidence.
        /// </summary>
        ProducerClaimNeedsAuthority,

        /// <summary>
        /// The tuple names a campaign worker. Installing it needs the exact
        /// worker custody reference to resolve.
        /// </summary>
        WorkerCustodyUnresolved
    }

    /// <summary>Where an item's atom or metadata claim came from.</summary>
    internal enum ItemAtomScope : byte
    {
        /// <summary>No item-specific proof: structurally admitted, never grants authority.</summary>
        Unknown = 0,

        /// <summary>The atom follows the container holding the item.</summary>
        ContainerOwned,

        /// <summary>An item-only flag or scratch atom proven in the game code.</summary>
        ItemScoped,

        /// <summary>A shared player-GameRes key resolved by the key policy.</summary>
        SharedParameter
    }

    /// <summary>
    /// One classified atom of an item's <c>_params</c> bag. Ownership is resolved
    /// in the item's concrete context: the same key can be a character value in a
    /// character record and have no owner at all in a shared campaign container.
    /// </summary>
    internal sealed class ItemAtomRule
    {
        internal ItemAtomRule(
            string key,
            StateOwnershipKind ownership,
            StateFieldLane lane,
            ItemAtomScope scope,
            string anchorName)
        {
            Key = key;
            Ownership = ownership;
            Lane = lane;
            Scope = scope;
            AnchorName = anchorName;
        }

        internal string Key { get; }
        internal StateOwnershipKind Ownership { get; }
        internal StateFieldLane Lane { get; }
        internal ItemAtomScope Scope { get; }

        /// <summary>
        /// The key-policy anchor this atom resolves against, or the empty string
        /// for an item-scoped atom with no shared-key owner.
        /// </summary>
        internal string AnchorName { get; }

        /// <summary>
        /// True when the atom is owned by the item's container rather than by a
        /// character or the campaign directly. Calls/installs must resolve the
        /// container's owner first; the classifier never assumes one.
        /// </summary>
        internal bool IsContainerScoped => Scope == ItemAtomScope.ContainerOwned;

        internal bool IsClassified => Scope != ItemAtomScope.Unknown;
    }

    /// <summary>
    /// Classifies every atom of an item's <c>_params</c> bag in the item's
    /// concrete context. This is the value-level companion of the field-level
    /// item policy: the field manifest already proves that <c>_params</c> exists
    /// and recurses into children, and this table says which owner each child
    /// resolves to and which child has no owner in that context.
    /// <para>
    /// The item vocabulary is not exhaustive. Unknown atoms are diagnosed and
    /// structurally admitted. Player-root key ownership cannot classify an
    /// arbitrary item or WGO bag: the same spelling may have another meaning.
    /// Caller-side actor/container/producer checks still decide install authority.
    /// </para>
    /// </summary>
    internal static class ItemParameterAtomPolicy
    {
        internal const int MaxReportedUnclassifiedAtoms = 32;
        internal const int MaxParameterAtoms = 512;
        internal const int MaxMultiqualityItems = 64;
        // Native object definitions go well past 999 (mf_alchemy_survey is
        // 9999); the bound only keeps the value an exact float integer.
        internal const int MaxInventorySize = 999999;
        internal const float MaxAtomMagnitude = 1000000000f;

        private static readonly object Sync = new object();
        private static Action<string, ItemSemanticsFailure> diagnosticHook;
        private static readonly HashSet<string> ReportedUnclassifiedKeys =
            new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Atoms the decompiled game writes into or reads from an item's own
        /// parameter bag. Each entry is corroborated by an exact game reference:
        /// <list type="bullet">
        /// <item><c>Item.INVENTORY_SIZE</c>, <c>RAT_SPEED</c>,
        /// <c>RAT_OBEDIENCE</c>, <c>TAKEN_FROM_PLAYER_INV</c>, and the two skull
        /// modifiers <c>WHITE_SKULL_MOD_RES_NAME</c>/<c>RED_SKULL_MOD_RES_NAME</c>
        /// are public item constants.</item>
        /// <item><c>Item.GetItemQuality</c> reads <c>min_quality</c> and
        /// <c>max_quality</c> for body items; <c>Item.GetItemQualityMultiplyer</c>
        /// reads the two modifiers.</item>
        /// <item><c>damage</c> and <c>hp_inited</c> appear in every serialized
        /// scene item literal emitted by the game's own scene flow
        /// (<c>Scene1037_To_Scene1100.cs</c>, <c>Scene1100_To_SceneHelloween.cs</c>).</item>
        /// </list>
        /// </summary>
        private static readonly string[] ContainerOwnedAtomKeys =
        {
            "damage",
            "hp_inited",
            "inventory_size",
            "max_quality",
            "min_quality",
            "rat_obedience",
            "rat_speed",
            "taken_from_player_inventory"
        };

        private static readonly string[] ItemScopedAtomKeys =
        {
            "bp_minus_mod",
            "bp_plus_mod"
        };

        private static readonly HashSet<string> ContainerOwnedAtoms =
            new HashSet<string>(ContainerOwnedAtomKeys, StringComparer.Ordinal);

        private static readonly HashSet<string> ItemScopedAtoms =
            new HashSet<string>(ItemScopedAtomKeys, StringComparer.Ordinal);

        internal static Action<string, ItemSemanticsFailure> DiagnosticHook
        {
            get
            {
                lock (Sync)
                    return diagnosticHook;
            }
            set
            {
                lock (Sync)
                    diagnosticHook = value;
            }
        }

        internal static string[] GetContainerOwnedAtomKeys()
        {
            return (string[])ContainerOwnedAtomKeys.Clone();
        }

        internal static string[] GetItemScopedAtomKeys()
        {
            return (string[])ItemScopedAtomKeys.Clone();
        }

        /// <summary>
        /// Resolves one atom key in the item's concrete context. A <c>false</c>
        /// result still reports the rule (with <see cref="ItemAtomScope.Unknown"/>)
        /// so the caller can admit the atom structurally and report it.
        /// </summary>
        internal static bool TryClassifyAtom(
            ItemOwnershipContext context,
            string key,
            out ItemAtomRule rule,
            out ItemSemanticsFailure failure)
        {
            rule = null;
            failure = ItemSemanticsFailure.None;
            // Native GameRes.Get/Set compare item keys exactly. Player-root
            // aliases and whitespace normalization do not apply to an item bag.
            string canonical = key;
            if (string.IsNullOrWhiteSpace(canonical) ||
                canonical.Length > StateOwnershipPolicy.MaxReplicatedKeyLength)
            {
                failure = ItemSemanticsFailure.InvalidKey;
                return false;
            }

            if (context == ItemOwnershipContext.SessionActorProjection)
            {
                // A remote overhead projection carries identity and presence
                // only; it has no parameter bag and can carry no atom.
                rule = new ItemAtomRule(
                    canonical,
                    StateOwnershipKind.SessionRuntime,
                    StateFieldLane.SenderSessionRuntime,
                    ItemAtomScope.Unknown,
                    string.Empty);
                failure = ItemSemanticsFailure.SessionState;
                return false;
            }

            if (ContainerOwnedAtoms.Contains(canonical))
            {
                // The atom follows the container, so its ownership is the
                // container's ownership. The campaign-resolved kind is reported
                // here; a character container resolves the same atom to the
                // character without changing the atom's scope.
                StateOwnershipKind containerKind = context ==
                        ItemOwnershipContext.CampaignWorldState
                    ? StateOwnershipKind.Campaign
                    : StateOwnershipKind.Character;
                rule = new ItemAtomRule(
                    canonical,
                    containerKind,
                    context == ItemOwnershipContext.CampaignWorldState
                        ? StateFieldLane.SharedCampaign
                        : StateFieldLane.CharacterRecord,
                    ItemAtomScope.ContainerOwned,
                    string.Empty);
                return true;
            }

            if (ItemScopedAtoms.Contains(canonical))
            {
                rule = new ItemAtomRule(
                    canonical,
                    context == ItemOwnershipContext.CampaignWorldState
                        ? StateOwnershipKind.Campaign : StateOwnershipKind.Character,
                    context == ItemOwnershipContext.CampaignWorldState
                        ? StateFieldLane.SharedCampaign
                        : StateFieldLane.CharacterRecord,
                    ItemAtomScope.ItemScoped,
                    string.Empty);
                return true;
            }

            // Do not borrow player-root ownership or domains here. In
            // particular MovementComponent reads speed_buff from any WGO's
            // Item, and inventory snapshots serialize non-player WGO data too.
            rule = new ItemAtomRule(
                canonical,
                StateOwnershipKind.Unclassified,
                StateFieldLane.LocalDerived,
                ItemAtomScope.Unknown,
                string.Empty);
            failure = ItemSemanticsFailure.UnclassifiedAtom;
            ReportUnclassified(canonical);
            return false;
        }

        /// <summary>
        /// Classifies a decoded <c>_params</c> bag. Every atom is classified
        /// first; session projections refuse parameter bags, while unknown item
        /// atoms remain bounded, admitted and reported once. This does not prove
        /// their producer or ownership. Cross-atom coherence follows the pass.
        /// </summary>
        internal static bool TryValidateAtoms(
            ItemOwnershipContext context,
            IList<string> keys,
            IList<float> values,
            out string error)
            => TryValidateAtoms(context, keys, values, out _, out error);

        /// <summary>
        /// Classifies a decoded <c>_params</c> bag. Every atom is classified
        /// first; session projections refuse parameter bags, while unknown item
        /// atoms remain bounded, admitted and reported once. This does not prove
        /// their producer or ownership. Cross-atom coherence follows the pass.
        /// <paramref name="unclassifiedAtoms"/> counts the atoms no policy
        /// classifies so a caller can carry them into a producer claim; a count
        /// never grants an owner, an operation or install authority.
        /// </summary>
        internal static bool TryValidateAtoms(
            ItemOwnershipContext context,
            IList<string> keys,
            IList<float> values,
            out int unclassifiedAtoms,
            out string error)
        {
            unclassifiedAtoms = 0;
            error = string.Empty;
            if (keys == null || values == null || keys.Count != values.Count)
            {
                error = "item parameter vectors do not have exact parity";
                return false;
            }

            float minQuality = 0f;
            float maxQuality = 0f;
            bool hasMinQuality = false;
            bool hasMaxQuality = false;
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                float value = values[i];
                if (!IsFinite(value) ||
                    Math.Abs((double)value) > MaxAtomMagnitude)
                {
                    error = "item parameter value is outside its storage range";
                    return false;
                }

                ItemAtomRule rule;
                ItemSemanticsFailure failure;
                if (!TryClassifyAtom(context, key, out rule, out failure))
                {
                    switch (failure)
                    {
                        case ItemSemanticsFailure.DeviceLocalState:
                        case ItemSemanticsFailure.DerivedState:
                        case ItemSemanticsFailure.SessionState:
                            error =
                                "item parameter has no owner in this context";
                            return false;
                        case ItemSemanticsFailure.UnclassifiedAtom:
                            // Reported above; admitted structurally so an
                            // unknown native or DLC atom cannot refuse a real
                            // item. A decoder result grants no install authority.
                            unclassifiedAtoms++;
                            continue;
                        default:
                            error = "item parameter key is invalid";
                            return false;
                    }
                }

                if (!TryValidateAtomValue(context, rule, key, value, out error))
                    return false;

                if (string.Equals(key, "min_quality", StringComparison.Ordinal))
                {
                    minQuality = value;
                    hasMinQuality = true;
                }
                else if (string.Equals(key, "max_quality", StringComparison.Ordinal))
                {
                    maxQuality = value;
                    hasMaxQuality = true;
                }
            }

            if (hasMinQuality && hasMaxQuality && maxQuality < minQuality)
            {
                error = "item quality bounds are inverted";
                return false;
            }

            return true;
        }

        private static bool TryValidateAtomValue(
            ItemOwnershipContext context,
            ItemAtomRule rule,
            string key,
            float value,
            out string error)
        {
            error = string.Empty;
            if (IsIntegerCounterAtom(key) &&
                (value < 0f || value != Math.Truncate(value) ||
                 value > MaxInventorySize))
            {
                error = "item parameter " + Bound(key) +
                        " is not a bounded non-negative integer";
                return false;
            }

            if (string.Equals(key, "taken_from_player_inventory", StringComparison.Ordinal) &&
                value != 0f && value != 1f)
            {
                error = "item provenance flag is not a boolean";
                return false;
            }

            return true;
        }

        private static bool IsIntegerCounterAtom(string key)
        {
            switch (key)
            {
                case "inventory_size":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static string Bound(string key)
        {
            return StateOwnershipPolicy.BoundDiagnosticKey(key);
        }

        private static void ReportUnclassified(string key)
        {
            Action<string, ItemSemanticsFailure> hook;
            lock (Sync)
            {
                if (ReportedUnclassifiedKeys.Count >=
                        MaxReportedUnclassifiedAtoms &&
                    !ReportedUnclassifiedKeys.Contains(key))
                {
                    return;
                }
                if (!ReportedUnclassifiedKeys.Add(key))
                    return;
                hook = diagnosticHook;
            }

            try
            {
                hook?.Invoke(key, ItemSemanticsFailure.UnclassifiedAtom);
            }
            catch (Exception)
            {
                // A diagnostic callback never decides admission.
            }
        }

        /// <summary>
        /// Clears the bounded unclassified-atom report set. Intended for a new
        /// application session or deterministic tests.
        /// </summary>
        internal static void ResetDiagnosticHistory()
        {
            lock (Sync)
            {
                ReportedUnclassifiedKeys.Clear();
                diagnosticHook = null;
            }
        }
    }
}
