using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Why a technology plan was refused. A refusal is decided before any
    /// effect is listed, so a refused request never yields a partial plan.
    /// Zero is the value of an accepted plan and of a forgotten assignment; a
    /// caller must read it together with the boolean result.
    /// </summary>
    internal enum TechnologyUnlockRefusal : byte
    {
        None = 0,
        /// <summary>No definition was supplied, or a named parent has none.</summary>
        UnknownTechnology = 1,
        AlreadyUnlocked = 2,
        ParentLocked = 3,
        InsufficientBalance = 4,
        /// <summary>The price the requester saw is not the price the authority holds.</summary>
        PriceMismatch = 5,
        /// <summary>A reveal was asked for a technology that is not hidden.</summary>
        NotRevealable = 6,
        /// <summary>The native tree would not offer the technology for purchase.</summary>
        HiddenOrInvisible = 7,
        DlcUnavailable = 8,
        /// <summary>
        /// A collaborator is missing or the parent links cannot be walked (a
        /// cycle, a resolver that answers with another technology, or more
        /// ancestors than the planner will follow).
        /// </summary>
        MalformedInput = 9
    }

    /// <summary>
    /// One native mutation a committed technology plan performs. The numbers
    /// are part of the digest, so they are fixed. Zero is not an effect.
    /// </summary>
    internal enum TechnologyEffectKind : byte
    {
        None = 0,
        AddUnlockedTech = 1,
        AddRevealedTech = 2,
        AddVisibleTech = 3,
        AddCraft = 4,
        AddWork = 5,
        AddPhrase = 6,
        /// <summary>
        /// Adds the perk id to the campaign's unlocked perks. The parameter
        /// bonus native <c>UnlockPerk</c> also gives the local player is not
        /// part of a plan; each character receives it from the perk projection.
        /// </summary>
        UnlockPerk = 7,
        RunScript = 8
    }

    /// <summary>Which native entry point a plan reproduces. Zero is not a plan.</summary>
    internal enum TechnologyPlanKind : byte
    {
        None = 0,
        Purchase = 1,
        ForcedUnlock = 2,
        Reveal = 3
    }

    /// <summary>
    /// One priced parameter. The value is kept as its IEEE-754 bit pattern so
    /// two peers that agree on a price agree on every bit of it, and so a
    /// digest never depends on how a float is printed.
    /// </summary>
    internal struct TechnologyPriceEntry : IEquatable<TechnologyPriceEntry>
    {
        private readonly string key;
        private readonly int valueBits;

        internal TechnologyPriceEntry(string key, int valueBits)
        {
            this.key = key;
            this.valueBits = valueBits;
        }

        public string Key { get { return key ?? string.Empty; } }

        public int ValueBits { get { return valueBits; } }

        public float Value { get { return TechnologyPrice.BitsToSingle(valueBits); } }

        public bool Equals(TechnologyPriceEntry other)
        {
            return valueBits == other.valueBits && string.Equals(Key, other.Key, StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is TechnologyPriceEntry && Equals((TechnologyPriceEntry)obj);
        }

        public override int GetHashCode()
        {
            return unchecked(StringComparer.Ordinal.GetHashCode(Key) * 397 ^ valueBits);
        }
    }

    /// <summary>
    /// A technology price in the one form both sides can compare: the entries
    /// native code would actually charge, sorted by key. Native
    /// <c>IsEnoughParams</c> first removes every entry whose magnitude is
    /// below 0.0001 from the price itself, so the five-key vector the balance
    /// data stores for every technology collapses to its non-zero entries
    /// before anything is checked or subtracted. This type applies the same
    /// rule once, at construction, and refuses what native code would mishandle.
    /// </summary>
    internal sealed class TechnologyPrice : IEquatable<TechnologyPrice>
    {
        /// <summary>The most parameter keys a price may name, zero entries included.</summary>
        public const int MaximumEntries = 16;

        /// <summary>Native <c>GameRes.RemoveZeroValues</c> drops magnitudes below this.</summary>
        public const double NativeZeroThreshold = 0.0001;

        /// <summary>The price of a technology that costs nothing.</summary>
        public static readonly TechnologyPrice Free = new TechnologyPrice(new TechnologyPriceEntry[0]);

        private readonly TechnologyPriceEntry[] entries;

        private TechnologyPrice(TechnologyPriceEntry[] entries)
        {
            this.entries = entries;
        }

        public int Count { get { return entries.Length; } }

        public bool IsFree { get { return entries.Length == 0; } }

        public TechnologyPriceEntry this[int index] { get { return entries[index]; } }

        public TechnologyPriceEntry[] CopyEntries()
        {
            return (TechnologyPriceEntry[])entries.Clone();
        }

        /// <summary>
        /// Builds a price from the two parallel vectors native <c>GameRes</c>
        /// stores. Refused: a missing vector, different lengths, more than
        /// <see cref="MaximumEntries"/> keys, a key that is not a bounded
        /// identifier, a repeated key, and a value that is not finite or is
        /// negative beyond the native zero threshold (native code would pay
        /// the buyer). Entries below the threshold are dropped as native does.
        /// </summary>
        public static bool TryCreate(IList<string> keys, IList<float> values, out TechnologyPrice price)
        {
            price = null;
            if (keys == null || values == null || keys.Count != values.Count || keys.Count > MaximumEntries)
                return false;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<TechnologyPriceEntry>(keys.Count);
            for (int index = 0; index < keys.Count; index++)
            {
                string key = keys[index];
                float value = values[index];
                if (!TechLegacyEventLane.IsBoundedIdentifier(key) || !seen.Add(key))
                    return false;
                if (float.IsNaN(value) || float.IsInfinity(value))
                    return false;
                if (Math.Abs((double)value) < NativeZeroThreshold)
                    continue;
                if (value < 0f)
                    return false;
                kept.Add(new TechnologyPriceEntry(key, SingleToBits(value)));
            }

            kept.Sort(CompareByKey);
            price = kept.Count == 0 ? Free : new TechnologyPrice(kept.ToArray());
            return true;
        }

        public bool Equals(TechnologyPrice other)
        {
            if (ReferenceEquals(other, null) || other.entries.Length != entries.Length)
                return false;
            for (int index = 0; index < entries.Length; index++)
            {
                if (!entries[index].Equals(other.entries[index]))
                    return false;
            }
            return true;
        }

        public override bool Equals(object obj)
        {
            return Equals(obj as TechnologyPrice);
        }

        public override int GetHashCode()
        {
            int hash = entries.Length;
            for (int index = 0; index < entries.Length; index++)
                hash = unchecked(hash * 31 + entries[index].GetHashCode());
            return hash;
        }

        internal static int SingleToBits(float value)
        {
            return BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
        }

        internal static float BitsToSingle(int bits)
        {
            return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
        }

        private static int CompareByKey(TechnologyPriceEntry left, TechnologyPriceEntry right)
        {
            return string.CompareOrdinal(left.Key, right.Key);
        }
    }

    /// <summary>
    /// An immutable copy of the parts of a native <c>TechDefinition</c> the
    /// unlock path reads. The planner works on copies so a plan cannot change
    /// while it is being built and so the planner never touches a game type.
    /// The unlock lists keep their native spelling, including a leading
    /// <c>@</c>; stripping it is the planner's job because that is where
    /// native <c>CopyLists</c> does it.
    /// </summary>
    internal sealed class TechnologyDefinitionView
    {
        /// <summary>The most entries one unlock list may hold.</summary>
        public const int MaximumListEntries = 256;

        /// <summary>The most parents one technology may name.</summary>
        public const int MaximumParents = 16;

        /// <summary>Native <c>DLCEngine.DLCVersion</c> runs from None (0) to Souls (4).</summary>
        public const int MinimumDlc = 0;
        public const int MaximumDlc = 4;

        private TechnologyDefinitionView(string id, TechnologyPrice price, string[] parents, string[] crafts,
            string[] works, string[] phrases, string[] perks, string flowScript, bool hidden, bool invisible,
            int requiresDlc)
        {
            Id = id;
            Price = price;
            Parents = Array.AsReadOnly(parents);
            Crafts = Array.AsReadOnly(crafts);
            Works = Array.AsReadOnly(works);
            Phrases = Array.AsReadOnly(phrases);
            Perks = Array.AsReadOnly(perks);
            FlowScript = flowScript;
            Hidden = hidden;
            Invisible = invisible;
            RequiresDlc = requiresDlc;
        }

        public string Id { get; private set; }
        public TechnologyPrice Price { get; private set; }
        public IReadOnlyList<string> Parents { get; private set; }
        public IReadOnlyList<string> Crafts { get; private set; }
        public IReadOnlyList<string> Works { get; private set; }
        public IReadOnlyList<string> Phrases { get; private set; }
        public IReadOnlyList<string> Perks { get; private set; }
        /// <summary>The script name, or the empty string when the technology has none.</summary>
        public string FlowScript { get; private set; }
        public bool Hidden { get; private set; }
        public bool Invisible { get; private set; }
        public int RequiresDlc { get; private set; }

        /// <summary>
        /// Copies a definition, or refuses it. Refused: an identifier that is
        /// not bounded, a missing price or list, a list over its bound, an
        /// unlock entry that is null, empty or nothing but the <c>@</c> marker
        /// (native <c>CopyLists</c> indexes the first character and would
        /// throw or add an empty id), an unbounded script name and a DLC
        /// number outside the native enum. Parents follow native
        /// <c>InitParentsAndChildren</c>: null and empty names are skipped and
        /// a repeated parent counts once.
        /// </summary>
        public static bool TryCreate(string id, TechnologyPrice price, IList<string> parents,
            IList<string> crafts, IList<string> works, IList<string> phrases, IList<string> perks,
            string flowScript, bool hidden, bool invisible, int requiresDlc, out TechnologyDefinitionView view)
        {
            view = null;
            if (!TechLegacyEventLane.IsBoundedIdentifier(id) || price == null || parents == null)
                return false;
            if (requiresDlc < MinimumDlc || requiresDlc > MaximumDlc)
                return false;
            string script = flowScript ?? string.Empty;
            if (script.Length != 0 && !TechLegacyEventLane.IsBoundedIdentifier(script))
                return false;

            var parentIds = new List<string>();
            for (int index = 0; index < parents.Count; index++)
            {
                string parent = parents[index];
                if (string.IsNullOrEmpty(parent))
                    continue;
                if (!TechLegacyEventLane.IsBoundedIdentifier(parent))
                    return false;
                if (parentIds.Contains(parent))
                    continue;
                if (parentIds.Count == MaximumParents)
                    return false;
                parentIds.Add(parent);
            }

            string[] craftCopy, workCopy, phraseCopy, perkCopy;
            if (!TryCopyUnlockList(crafts, out craftCopy) || !TryCopyUnlockList(works, out workCopy) ||
                !TryCopyUnlockList(phrases, out phraseCopy) || !TryCopyUnlockList(perks, out perkCopy))
                return false;

            view = new TechnologyDefinitionView(id, price, parentIds.ToArray(), craftCopy, workCopy, phraseCopy,
                perkCopy, script, hidden, invisible, requiresDlc);
            return true;
        }

        private static bool TryCopyUnlockList(IList<string> source, out string[] copy)
        {
            copy = null;
            if (source == null || source.Count > MaximumListEntries)
                return false;
            var result = new string[source.Count];
            for (int index = 0; index < result.Length; index++)
            {
                string entry = source[index];
                if (string.IsNullOrEmpty(entry) ||
                    !TechLegacyEventLane.IsBoundedIdentifier(TechnologyUnlockPlan.StripMarker(entry)))
                    return false;
                result[index] = entry;
            }
            copy = result;
            return true;
        }
    }

    /// <summary>
    /// The campaign facts the planner reads. An interface, so the planner can
    /// be driven by the host's live save, by a snapshot or by a test model
    /// without knowing which. Every answer must come from the campaign
    /// authority's state, never from the requesting peer.
    /// </summary>
    internal interface ITechnologyCampaignView
    {
        bool IsUnlocked(string technologyId);
        bool IsRevealed(string technologyId);
        bool IsVisible(string technologyId);
        bool HasCraft(string craftId);
        bool HasWork(string workId);
        bool HasPhrase(string phraseId);
        bool HasPerk(string perkId);
        /// <summary>Asked only for the DLC numbers native code looks up (2, 3 and 4).</summary>
        bool IsDlcAvailable(int dlc);
    }

    /// <summary>One planned native mutation: what kind, and which id it adds or runs.</summary>
    internal struct TechnologyPlanEffect : IEquatable<TechnologyPlanEffect>
    {
        private readonly TechnologyEffectKind kind;
        private readonly string id;

        internal TechnologyPlanEffect(TechnologyEffectKind kind, string id)
        {
            this.kind = kind;
            this.id = id;
        }

        public TechnologyEffectKind Kind { get { return kind; } }

        public string Id { get { return id ?? string.Empty; } }

        public bool Equals(TechnologyPlanEffect other)
        {
            return kind == other.kind && string.Equals(Id, other.Id, StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is TechnologyPlanEffect && Equals((TechnologyPlanEffect)obj);
        }

        public override int GetHashCode()
        {
            return unchecked(StringComparer.Ordinal.GetHashCode(Id) * 397 ^ (int)kind);
        }
    }

    /// <summary>
    /// The complete, ordered result of one technology request, computed
    /// without changing anything. Today the buying peer debits itself and
    /// runs the native unlock locally, and the host repeats the unlock on a
    /// text message it cannot check. A command handler needs the opposite:
    /// decide once on the authority, commit once, and hand every peer the
    /// same list. This type is that list. It reproduces native
    /// <c>CanBuyTech</c>, <c>BuyTech</c>, <c>UnlockTech</c>,
    /// <c>RevealHiddenTech</c>, <c>MakeVisibleInvisibleTech</c>,
    /// <c>CopyLists</c> and <c>TechDefinition.ApplyTech</c> as data, in the
    /// order native code performs them, with a digest two peers can compare.
    ///
    /// It is unwired: nothing builds a view from the game, nothing commits a
    /// plan and nothing carries one.
    /// </summary>
    internal sealed class TechnologyUnlockPlan
    {
        /// <summary>First byte of the canonical form; changing the layout changes it.</summary>
        public const byte CanonicalFormatVersion = 1;

        /// <summary>The length of <see cref="CopyEffectDigest"/> in bytes.</summary>
        public const int DigestLength = 32;

        /// <summary>
        /// The most technologies the hidden-parent walk will visit. Native
        /// <c>GetState</c> recurses without a bound and would overflow the
        /// stack on a cycle; the planner refuses instead.
        /// </summary>
        public const int MaximumAncestors = 256;

        /// <summary>Native <c>CopyLists</c> and <c>ApplyTech</c> strip exactly one of these.</summary>
        public const char HiddenUnlockMarker = '@';

        /// <summary>
        /// Native <c>DLCEngine.IsDLCAvailable</c> answers true for None and
        /// for BreakingDead without looking anything up.
        /// </summary>
        public const int DlcNone = 0;
        public const int DlcBreakingDead = 1;

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private readonly byte[] canonical;
        private readonly byte[] digest;

        private TechnologyUnlockPlan(TechnologyPlanKind kind, string technologyId, ActorOperationMutationScope scope,
            TechnologyPriceEntry[] debits, TechnologyPlanEffect[] effects)
        {
            Kind = kind;
            TechnologyId = technologyId;
            Scope = scope;
            Debits = Array.AsReadOnly(debits);
            Effects = Array.AsReadOnly(effects);
            canonical = Encode(kind, technologyId, scope, debits, effects);
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(canonical);
        }

        public TechnologyPlanKind Kind { get; private set; }

        public string TechnologyId { get; private set; }

        /// <summary>
        /// What a commit of this plan changes: the campaign alone for a free
        /// purchase, a forced unlock or a reveal, and the campaign together
        /// with the buyer's character when there is something to debit.
        /// </summary>
        public ActorOperationMutationScope Scope { get; private set; }

        /// <summary>What the acting player pays; empty unless this is a priced purchase.</summary>
        public IReadOnlyList<TechnologyPriceEntry> Debits { get; private set; }

        /// <summary>The native mutations, in the order native code performs them.</summary>
        public IReadOnlyList<TechnologyPlanEffect> Effects { get; private set; }

        /// <summary>True when a commit would change nothing, so there is nothing to commit.</summary>
        public bool IsEmpty { get { return Debits.Count == 0 && Effects.Count == 0; } }

        /// <summary>
        /// SHA-256 over <see cref="CopyCanonicalBytes"/>: the plan kind, the
        /// scope, the technology, every debit and every effect in order.
        /// </summary>
        public byte[] CopyEffectDigest()
        {
            return (byte[])digest.Clone();
        }

        public string EffectDigestHex
        {
            get
            {
                const string digits = "0123456789abcdef";
                var text = new char[digest.Length * 2];
                for (int index = 0; index < digest.Length; index++)
                {
                    text[index * 2] = digits[digest[index] >> 4];
                    text[index * 2 + 1] = digits[digest[index] & 0x0F];
                }
                return new string(text);
            }
        }

        /// <summary>
        /// The bytes the digest covers. All integers are big-endian:
        /// version (1), kind (1), scope (1), technology id, debit count (2),
        /// then per debit its key and value bits (4), effect count (2), then
        /// per effect its kind (1) and id. A string is its UTF-8 length (2)
        /// followed by its bytes.
        /// </summary>
        public byte[] CopyCanonicalBytes()
        {
            return (byte[])canonical.Clone();
        }

        /// <summary>Removes the one leading marker native code removes; null stays null.</summary>
        public static string StripMarker(string entry)
        {
            if (string.IsNullOrEmpty(entry) || entry[0] != HiddenUnlockMarker)
                return entry;
            return entry.Substring(1);
        }

        /// <summary>
        /// Plans a purchase by the acting player. The checks are those of
        /// native <c>CanBuyTech</c> (not unlocked, every price entry covered,
        /// every parent unlocked) preceded by the checks the native tree makes
        /// through <c>TechDefinition.GetState</c> before it offers a purchase
        /// at all: the DLC is present, an invisible technology has been made
        /// visible, a hidden one has been revealed, and no ancestor is still
        /// hidden. Native <c>BuyTech</c> skips those because only its own UI
        /// can call it; a peer's request can ask for anything.
        ///
        /// <paramref name="actorBalance"/> must read the acting player's
        /// character, never the host's. <paramref name="expectedPrice"/> is
        /// the price the requester saw; a request made against different
        /// balance data is refused instead of charged a price it never showed.
        /// A balance that is not a finite number is treated as insufficient.
        /// </summary>
        public static bool TryPlanPurchase(TechnologyDefinitionView definition, ITechnologyCampaignView campaign,
            Func<string, TechnologyDefinitionView> findDefinition, Func<string, float> actorBalance,
            TechnologyPrice expectedPrice, out TechnologyUnlockPlan plan, out TechnologyUnlockRefusal refusal)
        {
            plan = null;
            if (definition == null)
            {
                refusal = TechnologyUnlockRefusal.UnknownTechnology;
                return false;
            }
            if (campaign == null || findDefinition == null || actorBalance == null)
            {
                refusal = TechnologyUnlockRefusal.MalformedInput;
                return false;
            }

            // TechDefinition.GetState, in its order.
            if (!IsDlcAvailable(definition.RequiresDlc, campaign))
            {
                refusal = TechnologyUnlockRefusal.DlcUnavailable;
                return false;
            }
            if (definition.Invisible && !campaign.IsVisible(definition.Id))
            {
                refusal = TechnologyUnlockRefusal.HiddenOrInvisible;
                return false;
            }
            if (definition.Hidden && !campaign.IsRevealed(definition.Id))
            {
                refusal = TechnologyUnlockRefusal.HiddenOrInvisible;
                return false;
            }

            var parents = new List<TechnologyDefinitionView>(definition.Parents.Count);
            var states = new Dictionary<string, AncestorState>(StringComparer.Ordinal);
            states[definition.Id] = AncestorState.Visiting;
            for (int index = 0; index < definition.Parents.Count; index++)
            {
                TechnologyDefinitionView parent;
                bool parentHidden;
                if (!TryResolve(findDefinition, definition.Parents[index], out parent, out refusal) ||
                    !TryReadNativeHidden(parent, campaign, findDefinition, states, out parentHidden, out refusal))
                    return false;
                if (parentHidden)
                {
                    refusal = TechnologyUnlockRefusal.HiddenOrInvisible;
                    return false;
                }
                parents.Add(parent);
            }

            // GameSave.CanBuyTech, in its order.
            if (campaign.IsUnlocked(definition.Id))
            {
                refusal = TechnologyUnlockRefusal.AlreadyUnlocked;
                return false;
            }
            if (expectedPrice == null || !definition.Price.Equals(expectedPrice))
            {
                refusal = TechnologyUnlockRefusal.PriceMismatch;
                return false;
            }
            TechnologyPriceEntry[] debits = definition.Price.CopyEntries();
            for (int index = 0; index < debits.Length; index++)
            {
                float balance = actorBalance(debits[index].Key);
                if (float.IsNaN(balance) || float.IsInfinity(balance) || balance < debits[index].Value)
                {
                    refusal = TechnologyUnlockRefusal.InsufficientBalance;
                    return false;
                }
            }
            for (int index = 0; index < parents.Count; index++)
            {
                if (!campaign.IsUnlocked(parents[index].Id))
                {
                    refusal = TechnologyUnlockRefusal.ParentLocked;
                    return false;
                }
            }

            plan = new TechnologyUnlockPlan(TechnologyPlanKind.Purchase, definition.Id,
                debits.Length == 0 ? ActorOperationMutationScope.Campaign
                    : ActorOperationMutationScope.CampaignAndCharacter,
                debits, UnlockEffects(definition, campaign));
            refusal = TechnologyUnlockRefusal.None;
            return true;
        }

        /// <summary>
        /// Plans what native <c>UnlockTech</c> does when a story script or a
        /// reward unlocks a technology: no price, no parent check and no DLC
        /// check, because scripts unlock technologies whose parents are still
        /// locked. The plan lists only what is missing, and the script runs
        /// only together with the unlock itself, so planning again over the
        /// committed result is empty. Native code would run the script again
        /// on every repeat call; one commit must not.
        /// </summary>
        public static bool TryPlanForcedUnlock(TechnologyDefinitionView definition,
            ITechnologyCampaignView campaign, out TechnologyUnlockPlan plan, out TechnologyUnlockRefusal refusal)
        {
            plan = null;
            if (!TryAcceptInputs(definition, campaign, out refusal))
                return false;
            plan = new TechnologyUnlockPlan(TechnologyPlanKind.ForcedUnlock, definition.Id,
                ActorOperationMutationScope.Campaign, new TechnologyPriceEntry[0],
                UnlockEffects(definition, campaign));
            return true;
        }

        /// <summary>
        /// Plans native <c>RevealHiddenTech</c>: the technology joins the
        /// revealed list and, when it is also invisible, the visible list.
        /// Native code logs an error and does nothing for a technology that
        /// is not hidden; here that is a refusal.
        /// </summary>
        public static bool TryPlanReveal(TechnologyDefinitionView definition, ITechnologyCampaignView campaign,
            out TechnologyUnlockPlan plan, out TechnologyUnlockRefusal refusal)
        {
            plan = null;
            if (!TryAcceptInputs(definition, campaign, out refusal))
                return false;
            if (!definition.Hidden)
            {
                refusal = TechnologyUnlockRefusal.NotRevealable;
                return false;
            }
            var effects = new List<TechnologyPlanEffect>(2);
            bool visible = campaign.IsVisible(definition.Id);
            AppendReveal(definition, campaign, effects, ref visible);
            plan = new TechnologyUnlockPlan(TechnologyPlanKind.Reveal, definition.Id,
                ActorOperationMutationScope.Campaign, new TechnologyPriceEntry[0], effects.ToArray());
            return true;
        }

        private static bool TryAcceptInputs(TechnologyDefinitionView definition, ITechnologyCampaignView campaign,
            out TechnologyUnlockRefusal refusal)
        {
            if (definition == null)
            {
                refusal = TechnologyUnlockRefusal.UnknownTechnology;
                return false;
            }
            if (campaign == null)
            {
                refusal = TechnologyUnlockRefusal.MalformedInput;
                return false;
            }
            refusal = TechnologyUnlockRefusal.None;
            return true;
        }

        private static bool IsDlcAvailable(int dlc, ITechnologyCampaignView campaign)
        {
            return dlc == DlcNone || dlc == DlcBreakingDead || campaign.IsDlcAvailable(dlc);
        }

        private enum AncestorState : byte
        {
            None = 0,
            Visiting = 1,
            NotHidden = 2,
            Hidden = 3
        }

        private static bool TryResolve(Func<string, TechnologyDefinitionView> findDefinition, string id,
            out TechnologyDefinitionView definition, out TechnologyUnlockRefusal refusal)
        {
            definition = findDefinition(id);
            if (definition == null)
            {
                // Native code drops a parent it cannot find and then sells the
                // technology; a missing definition here means the authority's
                // data is incomplete, so nothing is sold.
                refusal = TechnologyUnlockRefusal.UnknownTechnology;
                return false;
            }
            if (!string.Equals(definition.Id, id, StringComparison.Ordinal))
            {
                definition = null;
                refusal = TechnologyUnlockRefusal.MalformedInput;
                return false;
            }
            refusal = TechnologyUnlockRefusal.None;
            return true;
        }

        /// <summary>
        /// Whether native <c>GetState</c> would answer Hidden for this
        /// technology. A technology that is Invisible (missing DLC, or
        /// invisible and not yet made visible) is not Hidden, exactly as the
        /// native order of checks has it.
        /// </summary>
        private static bool TryReadNativeHidden(TechnologyDefinitionView definition,
            ITechnologyCampaignView campaign, Func<string, TechnologyDefinitionView> findDefinition,
            Dictionary<string, AncestorState> states, out bool hidden, out TechnologyUnlockRefusal refusal)
        {
            hidden = false;
            AncestorState known;
            if (states.TryGetValue(definition.Id, out known))
            {
                if (known == AncestorState.Visiting)
                {
                    refusal = TechnologyUnlockRefusal.MalformedInput;
                    return false;
                }
                hidden = known == AncestorState.Hidden;
                refusal = TechnologyUnlockRefusal.None;
                return true;
            }
            if (states.Count > MaximumAncestors)
            {
                refusal = TechnologyUnlockRefusal.MalformedInput;
                return false;
            }

            states[definition.Id] = AncestorState.Visiting;
            bool result = false;
            if (IsDlcAvailable(definition.RequiresDlc, campaign) &&
                !(definition.Invisible && !campaign.IsVisible(definition.Id)))
            {
                if (definition.Hidden && !campaign.IsRevealed(definition.Id))
                {
                    result = true;
                }
                else
                {
                    for (int index = 0; index < definition.Parents.Count && !result; index++)
                    {
                        TechnologyDefinitionView parent;
                        if (!TryResolve(findDefinition, definition.Parents[index], out parent, out refusal) ||
                            !TryReadNativeHidden(parent, campaign, findDefinition, states, out result, out refusal))
                            return false;
                    }
                }
            }

            states[definition.Id] = result ? AncestorState.Hidden : AncestorState.NotHidden;
            hidden = result;
            refusal = TechnologyUnlockRefusal.None;
            return true;
        }

        /// <summary>GameSave.UnlockTech followed by TechDefinition.ApplyTech, as data.</summary>
        private static TechnologyPlanEffect[] UnlockEffects(TechnologyDefinitionView definition,
            ITechnologyCampaignView campaign)
        {
            var effects = new List<TechnologyPlanEffect>();
            bool newlyUnlocked = !campaign.IsUnlocked(definition.Id);
            if (newlyUnlocked)
                effects.Add(new TechnologyPlanEffect(TechnologyEffectKind.AddUnlockedTech, definition.Id));

            bool visible = campaign.IsVisible(definition.Id);
            if (definition.Hidden)
                AppendReveal(definition, campaign, effects, ref visible);
            // MakeVisibleInvisibleTech; already satisfied when the reveal above added it.
            if (definition.Invisible && !visible)
                effects.Add(new TechnologyPlanEffect(TechnologyEffectKind.AddVisibleTech, definition.Id));

            AppendList(definition.Crafts, TechnologyEffectKind.AddCraft, campaign, effects);
            AppendList(definition.Works, TechnologyEffectKind.AddWork, campaign, effects);
            AppendList(definition.Phrases, TechnologyEffectKind.AddPhrase, campaign, effects);
            AppendList(definition.Perks, TechnologyEffectKind.UnlockPerk, campaign, effects);

            if (newlyUnlocked && definition.FlowScript.Length != 0)
                effects.Add(new TechnologyPlanEffect(TechnologyEffectKind.RunScript, definition.FlowScript));
            return effects.ToArray();
        }

        /// <summary>GameSave.RevealHiddenTech for a technology already known to be hidden.</summary>
        private static void AppendReveal(TechnologyDefinitionView definition, ITechnologyCampaignView campaign,
            List<TechnologyPlanEffect> effects, ref bool visible)
        {
            if (!campaign.IsRevealed(definition.Id))
                effects.Add(new TechnologyPlanEffect(TechnologyEffectKind.AddRevealedTech, definition.Id));
            if (definition.Invisible && !visible)
            {
                effects.Add(new TechnologyPlanEffect(TechnologyEffectKind.AddVisibleTech, definition.Id));
                visible = true;
            }
        }

        /// <summary>
        /// GameSave.CopyLists, and the perk loop of ApplyTech with the
        /// early return of UnlockPerk: strip one marker, then add the id
        /// unless the campaign or an earlier entry of this list already has it.
        /// </summary>
        private static void AppendList(IReadOnlyList<string> entries, TechnologyEffectKind kind,
            ITechnologyCampaignView campaign, List<TechnologyPlanEffect> effects)
        {
            HashSet<string> planned = null;
            for (int index = 0; index < entries.Count; index++)
            {
                string id = StripMarker(entries[index]);
                if (Has(campaign, kind, id))
                    continue;
                if (planned == null)
                    planned = new HashSet<string>(StringComparer.Ordinal);
                if (planned.Add(id))
                    effects.Add(new TechnologyPlanEffect(kind, id));
            }
        }

        private static bool Has(ITechnologyCampaignView campaign, TechnologyEffectKind kind, string id)
        {
            switch (kind)
            {
                case TechnologyEffectKind.AddCraft:
                    return campaign.HasCraft(id);
                case TechnologyEffectKind.AddWork:
                    return campaign.HasWork(id);
                case TechnologyEffectKind.AddPhrase:
                    return campaign.HasPhrase(id);
                case TechnologyEffectKind.UnlockPerk:
                    return campaign.HasPerk(id);
                default:
                    // Not a list kind: report it present so nothing is planned.
                    return true;
            }
        }

        private static byte[] Encode(TechnologyPlanKind kind, string technologyId,
            ActorOperationMutationScope scope, TechnologyPriceEntry[] debits, TechnologyPlanEffect[] effects)
        {
            var bytes = new List<byte>(64);
            bytes.Add(CanonicalFormatVersion);
            bytes.Add((byte)kind);
            bytes.Add((byte)scope);
            WriteString(bytes, technologyId);
            WriteUInt16(bytes, debits.Length);
            for (int index = 0; index < debits.Length; index++)
            {
                WriteString(bytes, debits[index].Key);
                int bits = debits[index].ValueBits;
                bytes.Add((byte)(bits >> 24));
                bytes.Add((byte)(bits >> 16));
                bytes.Add((byte)(bits >> 8));
                bytes.Add((byte)bits);
            }
            WriteUInt16(bytes, effects.Length);
            for (int index = 0; index < effects.Length; index++)
            {
                bytes.Add((byte)effects[index].Kind);
                WriteString(bytes, effects[index].Id);
            }
            return bytes.ToArray();
        }

        // Every count and length written here is bounded far below 65536 by
        // the view's limits and the identifier bound, so two bytes are exact.
        private static void WriteUInt16(List<byte> bytes, int value)
        {
            bytes.Add((byte)(value >> 8));
            bytes.Add((byte)value);
        }

        private static void WriteString(List<byte> bytes, string value)
        {
            byte[] encoded = StrictUtf8.GetBytes(value);
            WriteUInt16(bytes, encoded.Length);
            bytes.AddRange(encoded);
        }
    }

    /// <summary>
    /// What a technology's script does beyond the lists a plan already names.
    /// The class decides who may run the script once purchases are committed
    /// on the authority. Zero is the value of an unreviewed script.
    /// </summary>
    internal enum TechnologyScriptEffectClass : byte
    {
        None = 0,
        /// <summary>Only adds to campaign lists (crafts, revealed crafts, the phrase blacklist).</summary>
        ListEffectsOnly = 1,
        /// <summary>Adds to campaign lists depending on an object in the world, so the world authority must run it.</summary>
        ListEffectsWithWorldQuery = 2,
        /// <summary>Writes shared campaign parameters and has no presentation.</summary>
        CampaignParameters = 3,
        /// <summary>
        /// Plays speech and takes control of the player who started it, while
        /// also changing campaign state; presentation belongs to the initiator
        /// and the campaign changes must still commit once.
        /// </summary>
        InitiatorPresentation = 4
    }

    /// <summary>Why a script inventory table was refused. Zero means accepted.</summary>
    internal enum TechnologyScriptInventoryFault : byte
    {
        None = 0,
        MissingTable = 1,
        CapacityExceeded = 2,
        MalformedRow = 3,
        MalformedScript = 4,
        MalformedTechnology = 5,
        UnknownClass = 6,
        ScriptOutOfOrder = 7,
        DuplicateTechnology = 8,
        WrongRowCount = 9
    }

    /// <summary>One reviewed technology script: its name, the technology that runs it and its class.</summary>
    internal struct TechnologyScriptRow
    {
        private readonly string script;
        private readonly string technologyId;
        private readonly TechnologyScriptEffectClass effectClass;

        internal TechnologyScriptRow(string script, string technologyId, TechnologyScriptEffectClass effectClass)
        {
            this.script = script;
            this.technologyId = technologyId;
            this.effectClass = effectClass;
        }

        public string Script { get { return script ?? string.Empty; } }

        public string TechnologyId { get { return technologyId ?? string.Empty; } }

        public TechnologyScriptEffectClass EffectClass { get { return effectClass; } }
    }

    /// <summary>
    /// The reviewed list of every script a technology runs when it is
    /// unlocked. A plan ends in a <see cref="TechnologyEffectKind.RunScript"/>
    /// effect, and a script is the one effect a plan cannot describe as data,
    /// so each one needs a reviewed answer to "who may run this". A source
    /// audit holds the rows equal to the game's balance data and to the node
    /// kinds of each script graph.
    ///
    /// The inventory is a declaration, not enforcement: nothing consults it.
    /// </summary>
    internal static class TechnologyScriptInventory
    {
        /// <summary>The number of scripted technologies; the built-in table holds exactly this many rows.</summary>
        public const int Count = 19;

        /// <summary>The most rows any table may hold; a longer one is refused before a row is read.</summary>
        public const int Capacity = 32;

        private const char ColumnSeparator = '|';
        private const int ColumnCount = 3;

        // script|technology id|class, in ordinal order of the script name.
        private static readonly string[] Table =
        {
            "tech_advanced_gravestones|Advanced gravestones|ListEffectsOnly",
            "tech_advanced_gravestones_2|Advanced gravestones II|ListEffectsOnly",
            "tech_alchemy_begins|The Beginning Of Alchemy|ListEffectsOnly",
            "tech_bag_alchemy|tech_bag_alchemy|ListEffectsOnly",
            "tech_bag_farming|tech_bag_farming|ListEffectsOnly",
            "tech_bag_fishing|tech_bag_fishing|ListEffectsOnly",
            "tech_bag_tools|tech_bag_tools|ListEffectsOnly",
            "tech_first_slice|First slice|ListEffectsOnly",
            "tech_honey_cake|Honey cake|ListEffectsOnly",
            "tech_in_lentils_we_trust|In Lentil We Trust|ListEffectsOnly",
            "tech_milk_processing|Milk processing|ListEffectsOnly",
            "tech_soul_sins_1|soul_sins_1|CampaignParameters",
            "tech_soul_sins_2|soul_sins_2|InitiatorPresentation",
            "tech_soul_sins_3|soul_sins_3|InitiatorPresentation",
            "tech_soul_sins_4|soul_sins_4|InitiatorPresentation",
            "tech_stone_statues|Stone statues|ListEffectsOnly",
            "tech_vegetables_set|Vegetable set|ListEffectsOnly",
            "unlock_totems|soul_totem_tech|ListEffectsOnly",
            "unlocked_zombie_logistic|Zombie logistic|ListEffectsWithWorldQuery"
        };

        /// <summary>The parsed built-in rows; empty when the built-in table is itself refused.</summary>
        internal static readonly IReadOnlyList<TechnologyScriptRow> Rows;

        static TechnologyScriptInventory()
        {
            IReadOnlyList<TechnologyScriptRow> rows;
            string detail;
            Rows = TryParseReviewed(Table, out rows, out detail) == TechnologyScriptInventoryFault.None
                ? rows
                : Array.AsReadOnly(new TechnologyScriptRow[0]);
        }

        internal static string[] CopyTable()
        {
            return (string[])Table.Clone();
        }

        /// <summary>Checks the built-in table, including its exact row count.</summary>
        internal static TechnologyScriptInventoryFault Validate()
        {
            IReadOnlyList<TechnologyScriptRow> rows;
            string detail;
            return TryParseReviewed(Table, out rows, out detail);
        }

        internal static TechnologyScriptInventoryFault Validate(out string detail)
        {
            IReadOnlyList<TechnologyScriptRow> rows;
            return TryParseReviewed(Table, out rows, out detail);
        }

        /// <summary>
        /// Parses a table that claims to be the reviewed one: everything
        /// <see cref="TryParse"/> refuses, and any row count other than
        /// <see cref="Count"/>. A script added to or removed from the game
        /// must change the count in the same reviewed edit.
        /// </summary>
        internal static TechnologyScriptInventoryFault TryParseReviewed(IList<string> table,
            out IReadOnlyList<TechnologyScriptRow> rows, out string detail)
        {
            TechnologyScriptInventoryFault fault = TryParse(table, out rows, out detail);
            if (fault == TechnologyScriptInventoryFault.None && rows.Count != Count)
            {
                rows = Array.AsReadOnly(new TechnologyScriptRow[0]);
                fault = TechnologyScriptInventoryFault.WrongRowCount;
            }
            return fault;
        }

        /// <summary>
        /// Parses a table strictly. Refused: no table, an empty one, more
        /// than <see cref="Capacity"/> rows, a row that is not exactly three
        /// columns, a script name that is not lower-case ASCII letters, digits
        /// and underscores, a technology id that is not a bounded identifier
        /// or carries outer whitespace, a class that is not one of the four
        /// names, script names that are not strictly ascending (which also
        /// refuses a repeated script) and a technology named twice. A refusal
        /// returns no rows and names the offending row.
        /// </summary>
        internal static TechnologyScriptInventoryFault TryParse(IList<string> table,
            out IReadOnlyList<TechnologyScriptRow> rows, out string detail)
        {
            rows = Array.AsReadOnly(new TechnologyScriptRow[0]);
            detail = null;
            if (table == null || table.Count == 0)
                return TechnologyScriptInventoryFault.MissingTable;
            if (table.Count > Capacity)
                return TechnologyScriptInventoryFault.CapacityExceeded;

            var parsed = new TechnologyScriptRow[table.Count];
            var technologies = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < parsed.Length; index++)
            {
                string text = table[index];
                detail = text;
                if (text == null)
                    return TechnologyScriptInventoryFault.MalformedRow;
                string[] columns = text.Split(ColumnSeparator);
                if (columns.Length != ColumnCount)
                    return TechnologyScriptInventoryFault.MalformedRow;
                if (!IsScriptName(columns[0]))
                    return TechnologyScriptInventoryFault.MalformedScript;
                if (!TechLegacyEventLane.IsBoundedIdentifier(columns[1]) || columns[1] != columns[1].Trim())
                    return TechnologyScriptInventoryFault.MalformedTechnology;
                TechnologyScriptEffectClass effectClass = ParseClass(columns[2]);
                if (effectClass == TechnologyScriptEffectClass.None)
                    return TechnologyScriptInventoryFault.UnknownClass;
                if (index > 0 && string.CompareOrdinal(parsed[index - 1].Script, columns[0]) >= 0)
                    return TechnologyScriptInventoryFault.ScriptOutOfOrder;
                if (!technologies.Add(columns[1]))
                    return TechnologyScriptInventoryFault.DuplicateTechnology;
                parsed[index] = new TechnologyScriptRow(columns[0], columns[1], effectClass);
            }

            detail = null;
            rows = Array.AsReadOnly(parsed);
            return TechnologyScriptInventoryFault.None;
        }

        /// <summary>Finds the row of a script by exact name; a miss leaves the default row.</summary>
        internal static bool TryFind(string script, out TechnologyScriptRow row)
        {
            if (script != null)
            {
                for (int index = 0; index < Rows.Count; index++)
                {
                    if (string.Equals(Rows[index].Script, script, StringComparison.Ordinal))
                    {
                        row = Rows[index];
                        return true;
                    }
                }
            }
            row = default(TechnologyScriptRow);
            return false;
        }

        /// <summary>Finds the row of a technology by exact id; a miss leaves the default row.</summary>
        internal static bool TryFindByTechnology(string technologyId, out TechnologyScriptRow row)
        {
            if (technologyId != null)
            {
                for (int index = 0; index < Rows.Count; index++)
                {
                    if (string.Equals(Rows[index].TechnologyId, technologyId, StringComparison.Ordinal))
                    {
                        row = Rows[index];
                        return true;
                    }
                }
            }
            row = default(TechnologyScriptRow);
            return false;
        }

        internal static int CountOf(TechnologyScriptEffectClass effectClass)
        {
            int count = 0;
            for (int index = 0; index < Rows.Count; index++)
            {
                if (Rows[index].EffectClass == effectClass)
                    count++;
            }
            return count;
        }

        /// <summary>One line for a log or a report; the same numbers the source audit prints.</summary>
        internal static string DescribeCoverage()
        {
            return "scripts=" + Rows.Count +
                " list=" + CountOf(TechnologyScriptEffectClass.ListEffectsOnly) +
                " world-query=" + CountOf(TechnologyScriptEffectClass.ListEffectsWithWorldQuery) +
                " parameters=" + CountOf(TechnologyScriptEffectClass.CampaignParameters) +
                " presentation=" + CountOf(TechnologyScriptEffectClass.InitiatorPresentation);
        }

        // Written out instead of parsed from the enum, so a renamed or added
        // member cannot become a valid column value without an edit here.
        private static TechnologyScriptEffectClass ParseClass(string text)
        {
            switch (text)
            {
                case "ListEffectsOnly":
                    return TechnologyScriptEffectClass.ListEffectsOnly;
                case "ListEffectsWithWorldQuery":
                    return TechnologyScriptEffectClass.ListEffectsWithWorldQuery;
                case "CampaignParameters":
                    return TechnologyScriptEffectClass.CampaignParameters;
                case "InitiatorPresentation":
                    return TechnologyScriptEffectClass.InitiatorPresentation;
                default:
                    return TechnologyScriptEffectClass.None;
            }
        }

        private static bool IsScriptName(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > TechLegacyEventLane.MaximumIdentifierBytes)
                return false;
            for (int index = 0; index < text.Length; index++)
            {
                char c = text[index];
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_'))
                    return false;
            }
            return true;
        }
    }
}
