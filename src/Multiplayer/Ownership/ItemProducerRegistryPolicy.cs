using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>What an audited producer site does with an item spec.</summary>
    internal enum ItemProducerSiteRole : byte
    {
        /// <summary>Not an audited carrier: no provenance may name it.</summary>
        Unknown = 0,

        /// <summary>
        /// The site hands a spec to a sink that materializes or re-derives item
        /// state. It can be the origin of a generation claim.
        /// </summary>
        Authoring,

        /// <summary>
        /// The site duplicates an item that already exists and propagates what the
        /// source carried. It is lossy, so it is a legitimate origin for a carried
        /// claim and never for state the native copy is proven to drop.
        /// </summary>
        Carry,

        /// <summary>
        /// The site reads, compares, displays or removes an item that already
        /// exists. It interrogates a spec; it never hands one to a materializing
        /// sink, so it can never be the producer of an install.
        /// </summary>
        Reference,

        /// <summary>
        /// The assets prove the site carries a spec; the decompiled
        /// implementation does not prove which role it has. Such a site is
        /// usable and never admissible as a producer.
        /// </summary>
        Unproven
    }

    /// <summary>
    /// An asset-derived site catalogue: which native sites carry an item spec,
    /// their reviewed role classification, and where each spec lives. This is
    /// not a provenance registry: resolving a name does not establish that an
    /// authenticated operation ran that site or produced any particular field.
    /// <para>
    /// The raw assets establish that a script-visible site carries a spec whose
    /// declared port contains the generation group. Independently pinned review
    /// expectations bind its role to an exact decompiled source anchor; token
    /// presence detects drift but cannot by itself prove code semantics. Native
    /// semantics rows have source anchors only, not asset-derived definitions.
    /// `scripts/audit-item-producer-registry.py` re-derives the carrier set from
    /// the assets, checks every declared spec port, every role token and every
    /// native source file, rejects changes to the reviewed role/field/token, and
    /// fails closed when an asset-proven carrier is unclassified or a declared
    /// site lost its evidence.
    /// </para>
    /// <para>
    /// The registry is deliberately not exhaustive and says so. The binary
    /// definition data (`game_data.dat`) yields the craft, item and object
    /// definition tables, but it does not attribute any particular output to a
    /// producer site. Per-site authorship of `craft_list` and
    /// `definition_table` therefore remains underivable and is named in
    /// <see cref="FieldsNotDerivable"/> instead of being guessed. An unclassified
    /// site is simply never a producer, so a claim is refused rather than
    /// attributed to a guess.
    /// </para>
    /// </summary>
    internal static class ItemProducerRegistryPolicy
    {
        internal const int MaxSiteNameLength = 96;

        /// <summary>
        /// The most a raw serialized type name may be. An assembly-qualified
        /// generic type name is far longer than the class it names, so the bound
        /// on the raw text is separate from the bound on the resolved name and
        /// exists only to keep the unwrap loop over a hostile string bounded.
        /// </summary>
        internal const int MaxRawSiteLength = 512;

        /// <summary>
        /// A wrapper around a wrapper is nonsense, but the unwrap loop must be
        /// bounded anyway because the input is attacker-influenced text.
        /// </summary>
        private const int MaxWrapperUnwrap = 8;

        private static readonly string[] WrapperNames =
        {
            "SimplexNodeWrapper",
            "RelayValueInput"
        };

        private const string DecompiledNodeFolder = "FlowCanvas/Nodes";

        /// <summary>
        /// Script-visible site name, role, the port that carries its item spec,
        /// and the exact decompiled token anchoring the reviewed role. The audit
        /// verifies all four against the assets and the decompiled nodes, and
        /// rejects a token that occurs in a source of the opposite role, so a
        /// reader token names the receiving call and not the bare member name.
        /// </summary>
        private static readonly string[] SiteTable =
        {
            "Flow_DropItem|Authoring|Item|DropItem(",
            "Flow_SetOverhead|Authoring|Item|SetOverheadItem(",
            "Flow_CanInsertItemIntoWGO|Reference|Item|CanInsertItem(",
            "Flow_HasItemInInventory|Reference|Item|worldGameObject.data.HasItemInInventory(",
            "Flow_HasItemCountInInventory|Reference|Item|in_item.value.id",
            "Flow_RemoveItemFromInventory|Reference|Item|worldGameObject.data.RemoveItem(in_item.value, 0, null);",
            "Flow_AddItemToWGO|Unproven|Item|",
            "Flow_Answer|Unproven|reward|",
            "Flow_AnswersArray|Unproven|<color=#A08030>#0</color>|",
            "Flow_CalculateGratitudePoints|Unproven|Healed Soul|",
            "Flow_GetItemParam|Unproven|Item|",
            "Flow_IsItemWorkerZombie|Unproven|Item|",
            "Flow_ItemNameCompare|Unproven|Item|",
            "Flow_MultipleAnswer|Unproven|reward|",
            "Flow_PutItemToZoneWGOs|Authoring|item|DropItems(",
            "Flow_SpawnNewWorker|Unproven|base_body|",
            "Flow_TransformedGetWorker|Unproven|on_ground_item|",
            "Identity|Unproven|value|",
            "MultipleAnswerData|Unproven|Value|",
            "ReflectedMethodNodeWrapper|Unproven|Item|"
        };

        /// <summary>
        /// Native semantics site name, role, the field it is evidence for, the
        /// decompiled source file and the exact token. These sites are not flow
        /// nodes, so the asset source cannot prove them; the decompiled
        /// implementation was reviewed for each one, and the audit pins the file,
        /// field, role and
        /// the token so a site cannot drift to another class.
        /// </summary>
        private static readonly string[] NativeSiteTable =
        {
            "ItemMultiqualityInit|Authoring|multiquality_items|Item.cs|" +
                "this.multiquality_items.Add(itemDefinition.id);",
            "CraftOrganQualityOutput|Authoring|min_value|CraftGUI.cs|" +
                "item2.min_value = new SmartExpression",
            "CraftOrganChanceOutput|Authoring|self_chance|CraftGUI.cs|" +
                "item2.self_chance = new SmartExpression",
            "SoulHealingQualityOutput|Authoring|min_value|SoulHealingWidget.cs|" +
                "item3.min_value = new SmartExpression",
            "SoulHealingChanceOutput|Authoring|self_chance|SoulHealingWidget.cs|" +
                "item3.self_chance = new SmartExpression",
            "ItemCopyLinkedId|Carry|linked_id|Item.cs|" +
                "this.linked_id = item.linked_id;",
            "ItemCopyUnique|Carry|is_unique|Item.cs|" +
                "this.is_unique = item.is_unique;",
            "DropChanceSelection|Reference|self_chance|ResModificator.cs|" +
                "item.self_chance.EvaluateChance(wgo, character)",
            "DropCommonChanceSelection|Reference|common_chance|ResModificator.cs|" +
                "item.common_chance.EvaluateFloat(wgo, character)",
            "MultiqualityDisplay|Reference|multiquality_items|BaseItemCellGUI.cs|" +
                "List<string> multiquality_items = item.multiquality_items;",
            "CraftMultiqualityDisplay|Reference|multiquality_items|CraftItemGUI.cs|" +
                "List<string> multiquality_items = item.multiquality_items;",
            // Operation sites. Each is the one native statement through which a
            // definition's declared items become the concrete items of a craft
            // completion, an autopsy extraction, a craft cancellation refund, an
            // item use or a world drop. They classify where an operation hands
            // items on; they attribute no field of the definition tables to a
            // producer, and they say nothing about which operation ran.
            "CraftCompletionOutput|Authoring|output|CraftComponent.cs|" +
                "list = ResModificator.ProcessItemsListBeforeDrop(this.current_craft.output, " +
                "base.wgo, this.other_obj, null);",
            "AutopsyExtractionOutput|Carry|_current_item|CraftComponent.cs|" +
                "list2.Add(this._current_item);",
            "CraftCancelRefund|Carry|_cur_craft_items_used|CraftComponent.cs|" +
                "base.wgo.DropItems(this._cur_craft_items_used, Direction.None);",
            "ItemUseDropOutput|Authoring|drop_on_use|Item.cs|" +
                ".DropItems(this.definition.drop_on_use, Direction.ToPlayer)",
            "WorldDropCreation|Carry|res|DropResGameObject.cs|" +
                "DropResGameObject.DoDrop(pos, item, parent, direction, force_factor, " +
                "selected_curve, check_walls)"
        };

        /// <summary>
        /// The definition tables this repository derives from the binary
        /// definition data, named so the asset derivation and the policy cannot
        /// drift apart. `craft_data` carries every craft's declared inputs, item
        /// outputs and cancellation resource-parameter effects, not item returns;
        /// `items_data` carries the item
        /// definitions those ids name, each item's declared use effect and the
        /// items a use drops; `objs_data` carries each world object's declared
        /// drop list and post-removal inventory drop. `scripts/audit-item-producer-registry.py`
        /// re-derives all three from `game_data.dat`, pins their measured counts
        /// and the asset digest, and cross-checks one recipe against the
        /// independent `CraftReader` decoder.
        /// <para>
        /// Deriving a declared input, output or drop is definition evidence only.
        /// It does not prove that an authenticated operation ran that producer,
        /// does not attribute either side to a native site, and does not make the
        /// per-site fields in <see cref="FieldsNotDerivable"/> derivable.
        /// </para>
        /// </summary>
        private static readonly string[] DerivedDefinitionTables =
        {
            "craft_data",
            "items_data",
            "objs_data"
        };

        /// <summary>
        /// Producer evidence this repository cannot derive, with what would make
        /// it derivable. The audit fails when this statement is dropped.
        /// <para>
        /// `craft_list` and `definition_table` remain underivable *as per-site
        /// authored fields*: the binary definition data carries the craft and item
        /// tables (see <see cref="DerivedDefinitionTables"/>), but nothing in the
        /// asset or the decompiled assembly attributes an authored output of those
        /// tables to one native site. `Item.craft_list` is a runtime per-item cache
        /// built from `craft_data` by `GameBalance.CreateCraftsCache`, so no site
        /// authors it either.
        /// </para>
        /// <para>
        /// `chance_group_origin` is the sharpest of these and was checked by
        /// exhaustion. Across the whole decompiled `Assembly-CSharp` the field has
        /// exactly two writers, both `= -1` in the two `Item` constructors, and
        /// exactly one reader, `ResModificator.ProcessItemsListBeforeDrop`. The
        /// native copy constructor resets it, so a non-negative `chance_group`
        /// can only arrive by deserialization or through the definition table.
        /// No audited site may therefore be credited with authoring it.
        /// </para>
        /// </summary>
        private static readonly string[] FieldsNotDerivable =
        {
            "craft_list",
            "definition_table",
            "chance_group_origin"
        };

        private static readonly Dictionary<string, Entry> Sites = BuildSites();

        private sealed class Entry
        {
            internal Entry(string name, ItemProducerSiteRole role, string specPort,
                string field, string sourceFile, string roleToken)
            {
                Name = name;
                Role = role;
                SpecPort = specPort;
                Field = field;
                SourceFile = sourceFile;
                RoleToken = roleToken;
            }

            internal string Name { get; }
            internal ItemProducerSiteRole Role { get; }
            internal string SpecPort { get; }
            internal string Field { get; }
            internal string SourceFile { get; }
            internal string RoleToken { get; }
        }

        private static Dictionary<string, Entry> BuildSites()
        {
            var sites = new Dictionary<string, Entry>(StringComparer.Ordinal);
            for (int i = 0; i < SiteTable.Length; i++)
            {
                string[] parts = SiteTable[i].Split('|');
                if (parts.Length != 4)
                    throw new InvalidOperationException("producer registry table entry is malformed");
                var entry = new Entry(parts[0], ParseRole(parts[1]), parts[2], null,
                    DecompiledNodeFolder, parts[3]);
                if (entry.Role != ItemProducerSiteRole.Unproven &&
                    string.IsNullOrEmpty(entry.RoleToken))
                {
                    throw new InvalidOperationException(
                        "an audited producer role requires its decompiled token");
                }
                Add(sites, entry);
            }
            for (int i = 0; i < NativeSiteTable.Length; i++)
            {
                string[] parts = NativeSiteTable[i].Split('|');
                if (parts.Length != 5)
                    throw new InvalidOperationException("native producer table entry is malformed");
                if (string.IsNullOrEmpty(parts[2]) || string.IsNullOrEmpty(parts[3]) ||
                    string.IsNullOrEmpty(parts[4]) ||
                    !parts[3].EndsWith(".cs", StringComparison.Ordinal) ||
                    parts[3].IndexOf('/') >= 0 || parts[3].IndexOf('\\') >= 0)
                {
                    throw new InvalidOperationException(
                        "a native producer row needs a field, a plain source file and a token");
                }
                Add(sites, new Entry(parts[0], ParseRole(parts[1]), null, parts[2],
                    parts[3], parts[4]));
            }
            return sites;
        }

        private static void Add(Dictionary<string, Entry> sites, Entry entry)
        {
            if (sites.ContainsKey(entry.Name))
            {
                throw new InvalidOperationException(
                    "a producer site is declared twice: " + entry.Name);
            }
            sites.Add(entry.Name, entry);
        }

        private static ItemProducerSiteRole ParseRole(string text)
        {
            switch (text)
            {
                case "Authoring": return ItemProducerSiteRole.Authoring;
                case "Carry": return ItemProducerSiteRole.Carry;
                case "Reference": return ItemProducerSiteRole.Reference;
                case "Unproven": return ItemProducerSiteRole.Unproven;
                default:
                    throw new InvalidOperationException("unknown producer site role: " + text);
            }
        }

        internal static string[] GetSiteTable() => (string[])SiteTable.Clone();

        internal static string[] GetNativeSiteTable() => (string[])NativeSiteTable.Clone();

        internal static string[] GetFieldsNotDerivable()
            => (string[])FieldsNotDerivable.Clone();

        /// <summary>
        /// The binary definition tables the audit derives and pins. Naming a table
        /// is not authority to attribute its definitions to a native site.
        /// </summary>
        internal static string[] GetDerivedDefinitionTables()
            => (string[])DerivedDefinitionTables.Clone();

        /// <summary>
        /// Normalizes one site name to the audited spelling. A wrapper node type
        /// names its inner producer; a fully qualified type names its own class.
        /// This deliberately accepts source-type spellings, not authenticated
        /// type identities. Namespace/assembly text is not attestation, and a
        /// caller must not obtain runtime authority just by supplying a name.
        /// <para>
        /// The order matters. FlowScript serializes most nodes as
        /// <c>SimplexNodeWrapper`1[[Actual.Type, Assembly, ...]]</c>, which says
        /// nothing about what the node does, so the wrapper is unwrapped first
        /// and only then are generic arguments dropped. Cutting at the first
        /// comma first truncates
        /// <c>SimplexNodeWrapper`1[[Identity`1[[Item, ...]]]</c> into
        /// <c>Identity`1[[Item</c>: neither the wrapper nor the real class.
        /// </para>
        /// </summary>
        internal static bool TryNormalizeSite(string site, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrEmpty(site) || site.Length > MaxRawSiteLength)
                return false;
            string text = site;
            for (int unwrap = 0; unwrap < MaxWrapperUnwrap; unwrap++)
            {
                string inner;
                if (!TryUnwrapWrapper(text, out inner)) break;
                text = inner;
            }
            int tick = text.IndexOf('`');
            if (tick >= 0) text = text.Substring(0, tick);
            int comma = text.IndexOf(',');
            if (comma >= 0) text = text.Substring(0, comma);
            int close = text.IndexOf(']');
            if (close >= 0) text = text.Substring(0, close);
            text = LastSegment(text.Trim());
            if (text.Length == 0 || text.Length > MaxSiteNameLength) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == '.';
                if (!allowed) return false;
            }
            normalized = text;
            return true;
        }

        /// <summary>
        /// Removes one leading <c>SimplexNodeWrapper`1[[</c> or
        /// <c>RelayValueInput`1[[</c> prefix, in either the bare or the
        /// <c>FlowCanvas.Nodes.</c>-qualified spelling.
        /// </summary>
        private static bool TryUnwrapWrapper(string text, out string inner)
        {
            inner = null;
            string rest = text;
            if (rest.StartsWith("FlowCanvas.Nodes.", StringComparison.Ordinal))
                rest = rest.Substring("FlowCanvas.Nodes.".Length);
            for (int i = 0; i < WrapperNames.Length; i++)
            {
                string name = WrapperNames[i];
                if (!rest.StartsWith(name, StringComparison.Ordinal)) continue;
                string suffix = rest.Substring(name.Length);
                if (!suffix.StartsWith("`1[[", StringComparison.Ordinal)) return false;
                inner = suffix.Substring(4);
                return true;
            }
            return false;
        }

        private static string LastSegment(string text)
        {
            int dot = text.LastIndexOf('.');
            int plus = text.LastIndexOf('+');
            int start = Math.Max(dot, plus);
            return start >= 0 ? text.Substring(start + 1) : text;
        }

        /// <summary>
        /// Resolves one site to its audited spelling and role in a single step, so
        /// an attribution can be validated and recorded without a second lookup.
        /// </summary>
        internal static bool TryResolve(string site, out string normalized,
            out ItemProducerSiteRole role)
        {
            normalized = null;
            role = ItemProducerSiteRole.Unknown;
            if (!TryGetEntry(site, out var entry)) return false;
            normalized = entry.Name;
            role = entry.Role;
            return true;
        }

        /// <summary>
        /// Resolves one site's role. An unaudited site is
        /// <see cref="ItemProducerSiteRole.Unknown"/>, so a fabricated or
        /// unclassified provenance claim is refused rather than trusted.
        /// </summary>
        internal static ItemProducerSiteRole GetRole(string site)
            => TryGetEntry(site, out var entry) ? entry.Role : ItemProducerSiteRole.Unknown;

        /// <summary>True when an audited source proves this site's role.</summary>
        internal static bool IsRegistered(string site) => TryGetEntry(site, out _);

        /// <summary>
        /// True only when the reviewed site classification can originate an
        /// install: it either hands a fresh spec to a materializing sink
        /// (<see cref="ItemProducerSiteRole.Authoring"/>) or duplicates an item
        /// that already exists (<see cref="ItemProducerSiteRole.Carry"/>). A
        /// site classified only to read, compare, display or remove an item, and a
        /// site with no reviewed role, cannot. This does not establish per-field
        /// authorship or that the site actually ran for a candidate item.
        /// </summary>
        internal static bool AdmitsClaim(string site)
        {
            ItemProducerSiteRole role = GetRole(site);
            return role == ItemProducerSiteRole.Authoring ||
                role == ItemProducerSiteRole.Carry;
        }

        /// <summary>The port that carries this script-visible site's item spec.</summary>
        internal static bool TryGetSpecPort(string site, out string port)
        {
            port = null;
            if (!TryGetEntry(site, out var entry) || string.IsNullOrEmpty(entry.SpecPort))
                return false;
            port = entry.SpecPort;
            return true;
        }

        /// <summary>
        /// The audited evidence for one site: the field it is evidence for (empty
        /// for a script-visible node), the decompiled source file, and the exact
        /// token. A site with no token has no proven role.
        /// </summary>
        internal static bool TryGetEvidence(string site, out string field,
            out string sourceFile, out string token)
        {
            field = null;
            sourceFile = null;
            token = null;
            if (!TryGetEntry(site, out var entry) ||
                string.IsNullOrEmpty(entry.RoleToken)) return false;
            field = entry.Field ?? string.Empty;
            sourceFile = entry.SourceFile;
            token = entry.RoleToken;
            return true;
        }

        /// <summary>The decompiled source file that carries this site's code.</summary>
        internal static bool TryGetSourceFile(string site, out string sourceFile)
        {
            sourceFile = null;
            if (!TryGetEntry(site, out var entry)) return false;
            sourceFile = entry.SourceFile;
            return true;
        }

        private static bool TryGetEntry(string site, out Entry entry)
        {
            entry = null;
            if (!TryNormalizeSite(site, out string normalized)) return false;
            return Sites.TryGetValue(normalized, out entry);
        }
    }
}
