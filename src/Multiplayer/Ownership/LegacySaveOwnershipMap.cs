using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>Who owns one decoded legacy GameSave member or player-bag key.</summary>
    internal enum LegacySaveFieldClass : byte
    {
        Campaign = 1,
        Personal = 2,
        Excluded = 3,
        MixedSplit = 4
    }

    /// <summary>Which vocabulary an ownership entry was classified in.</summary>
    internal enum LegacySaveEntryKind : byte
    {
        Member = 1,
        BagKey = 2,
        BagScalar = 3
    }

    internal enum LegacySaveOwnershipRefusal : byte
    {
        None = 0,
        InvalidInput = 1,
        UnsupportedGameVersion = 2,
        Oversized = 3,
        UnclassifiedMember = 4,
        DuplicateMember = 5,
        PlayerRecordUnavailable = 6,
        UnclassifiedParameter = 7,
        DuplicateParameter = 8,
        UnsupportedParameterValue = 9,
        PerkMembershipRefused = 10,
        BuffSetRefused = 11,
        DuplicateStoryRecord = 12,
        SourceChanged = 13
    }

    internal enum LegacyBodyEvidenceStatus : byte
    {
        Consistent = 1,
        SecondBurningIncomplete = 2,
        Inconsistent = 3
    }

    /// <summary>
    /// Diagnostic only: what the append order of the dialogue blacklist suggests
    /// about the church opening against the Inquisitor's second burning. It is
    /// never part of the proof and never part of the digest.
    /// </summary>
    internal enum LegacyBodyOrderHint : byte
    {
        Unknown = 0,
        ChurchFirst = 1,
        BurningFirst = 2
    }

    /// <summary>One classified member or bag key of a decoded legacy save.</summary>
    internal sealed class LegacySaveOwnershipEntry
    {
        internal LegacySaveOwnershipEntry(
            LegacySaveEntryKind kind,
            string name,
            LegacySaveFieldClass fieldClass)
        {
            Kind = kind;
            Name = name;
            Class = fieldClass;
        }

        internal LegacySaveEntryKind Kind { get; }
        internal string Name { get; }
        internal LegacySaveFieldClass Class { get; }
    }

    /// <summary>
    /// The story facts that fix the campaign body capacity (<c>body_max</c>) of
    /// a legacy save: the church opening (absolute set to 1), the Inquisitor's
    /// second burning (+1) and the dark-organ event (+1). Immutable.
    /// </summary>
    internal sealed class LegacyBodyCapacityEvidence
    {
        internal LegacyBodyCapacityEvidence(
            bool churchOpened,
            bool secondBurningStarted,
            bool secondBurningFinished,
            bool tentPhrase,
            bool darkEventFlag,
            bool darkEventPhrase,
            LegacyBodyEvidenceStatus status,
            float designedValue,
            LegacyBodyOrderHint orderHint)
        {
            ChurchOpened = churchOpened;
            SecondBurningStarted = secondBurningStarted;
            SecondBurningFinished = secondBurningFinished;
            TentPhrase = tentPhrase;
            DarkEventFlag = darkEventFlag;
            DarkEventPhrase = darkEventPhrase;
            Status = status;
            DesignedValue = designedValue;
            OrderHint = orderHint;
        }

        internal bool ChurchOpened { get; }
        internal bool SecondBurningStarted { get; }
        internal bool SecondBurningFinished { get; }
        internal bool TentPhrase { get; }
        internal bool DarkEventFlag { get; }
        internal bool DarkEventPhrase { get; }
        internal LegacyBodyEvidenceStatus Status { get; }

        /// <summary>0..3, church + finished burning + dark event. Zero unless Consistent.</summary>
        internal float DesignedValue { get; }

        /// <summary>Diagnostic only; not in the digest.</summary>
        internal LegacyBodyOrderHint OrderHint { get; }

        /// <summary>Church, started, finished, tent, dark flag, dark phrase (bit 0 to 5).</summary>
        internal byte Bits
        {
            get
            {
                int bits = 0;
                if (ChurchOpened) bits |= 1;
                if (SecondBurningStarted) bits |= 2;
                if (SecondBurningFinished) bits |= 4;
                if (TentPhrase) bits |= 8;
                if (DarkEventFlag) bits |= 16;
                if (DarkEventPhrase) bits |= 32;
                return (byte)bits;
            }
        }
    }

    /// <summary>
    /// The ownership map of one decoded legacy GameSave: every top-level member
    /// and every player-bag key classified, the eight mixed stats split into
    /// campaign part, buff overlay and residual, with a digest of those results.
    /// The digest commits to the classifications, evidence and split values;
    /// source buff identity and timers live in the separate passive currentness
    /// pin. The map never writes anything.
    /// </summary>
    internal sealed class LegacySaveOwnershipMap
    {
        private static readonly FieldInfo SaveInventoryField =
            typeof(GameSave).GetField("_inventory",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo ItemParamsField =
            typeof(Item).GetField("_params",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        private readonly LegacySaveOwnershipEntry[] entries;
        private readonly float[] campaignValues;
        private readonly float[] overlayValues;
        private readonly float[] rawValues;
        private readonly bool[] rawPresent;
        private readonly bool[] composes;
        private readonly byte[] digest;
        private readonly LegacySaveOwnershipMapper.Capture capture;

        internal LegacySaveOwnershipMap(
            int memberCount,
            int gameVersionThousandths,
            LegacySaveOwnershipEntry[] entries,
            int campaignFields,
            int personalFields,
            int excludedFields,
            int mixedFields,
            float[] campaignValues,
            float[] overlayValues,
            float[] rawValues,
            bool[] rawPresent,
            bool[] composes,
            LegacyBodyCapacityEvidence bodyEvidence,
            byte[] digest,
            LegacySaveOwnershipMapper.Capture capture)
        {
            MemberCount = memberCount;
            GameVersionThousandths = gameVersionThousandths;
            this.entries = entries;
            CampaignFields = campaignFields;
            PersonalFields = personalFields;
            ExcludedFields = excludedFields;
            MixedFields = mixedFields;
            this.campaignValues = campaignValues;
            this.overlayValues = overlayValues;
            this.rawValues = rawValues;
            this.rawPresent = rawPresent;
            this.composes = composes;
            BodyEvidence = bodyEvidence;
            this.digest = digest;
            this.capture = capture;
            int residuals = 0;
            for (int index = 0; index < composes.Length; index++)
                if (!composes[index]) residuals++;
            ResidualFields = residuals;
        }

        internal int MemberCount { get; }
        internal int GameVersionThousandths { get; }

        /// <summary>Every classified member and bag key, sorted by (kind, ordinal name).</summary>
        internal IReadOnlyList<LegacySaveOwnershipEntry> Entries => Array.AsReadOnly(entries);

        internal int CampaignFields { get; }
        internal int PersonalFields { get; }
        internal int ExcludedFields { get; }

        /// <summary>How many of the eight mixed keys the player bag holds.</summary>
        internal int MixedFields { get; }

        /// <summary>How many of the eight mixed stats do not compose from campaign part and buff overlay.</summary>
        internal int ResidualFields { get; }

        internal float[] CampaignValues => (float[])campaignValues.Clone();
        internal float[] OverlayValues => (float[])overlayValues.Clone();
        internal float[] RawValues => (float[])rawValues.Clone();
        internal bool[] RawPresent => (bool[])rawPresent.Clone();
        internal bool[] Composes => (bool[])composes.Clone();
        internal LegacyBodyCapacityEvidence BodyEvidence { get; }

        /// <summary>The exact saved player Item mapped from this decoded GameSave.</summary>
        internal Item OriginalPlayerItem => capture?.Item;

        /// <summary>
        /// Gets the decoded native player Item without running the ownership
        /// mapper or a native lookup. Original-load capture uses this only
        /// after authenticating the selected importer owner, to install its
        /// passive baseline before any callback-capable resolver or mapper.
        /// </summary>
        internal static bool TryGetOriginalPlayerItem(GameSave save, out Item item)
        {
            item = null;
            try
            {
                if (save == null || SaveInventoryField?.FieldType != typeof(Item))
                    return false;
                item = SaveInventoryField.GetValue(save) as Item;
                return item != null && ReferenceEquals(SaveInventoryField.GetValue(save), item);
            }
            catch (Exception)
            {
                item = null;
                return false;
            }
        }

        internal bool IsProven =>
            ResidualFields == 0 &&
            BodyEvidence.Status == LegacyBodyEvidenceStatus.Consistent;

        internal byte[] GetDigest() => (byte[])digest.Clone();

        /// <summary>
        /// Passive pin over everything the map read: the save, its player item
        /// and complete parameter vector, the original buff list and its
        /// membership, ids, end times and tick times, the detached contribution
        /// records, perk and buff captures, and exact phrase/NPC/task contents.
        /// The load-window callback runs before the terminal passive comparison.
        /// With
        /// <paramref name="checkNativeLookups"/> false it never calls
        /// <c>GameBalance.me</c> or a definition lookup.
        /// <para>
        /// The map is bound to the load window the caller named when it was made:
        /// it keeps the caller's currentness predicate, which has to turn false when
        /// the load completes (the world starts to run), and it is current only
        /// while that predicate holds. The check is latched: once the predicate was
        /// false or threw, the map is never current again, whatever it returns later.
        /// Independently of the predicate, one running frame advances a buff's tick
        /// time, so a map with an active buff is stale after it. Use the map before
        /// the load completes; later it only fails closed.
        /// </para>
        /// </summary>
        internal bool IsStillCurrent(bool checkNativeLookups)
        {
            try
            {
                LegacySaveOwnershipMapper.Capture held = capture;
                if (held == null || held.Save == null || held.Item == null ||
                    held.Parameters == null || held.Resources == null ||
                    held.SourceBuffs == null || held.BuffInputs == null ||
                    held.Perks == null || held.BuffCapture == null)
                    return false;

                // Native lookups first: they can run a callback, so every passive
                // pin below runs after them and sees what the callback changed.
                if (checkNativeLookups &&
                    (!held.Perks.IsStillCurrent(true) || !held.BuffCapture.IsStillCurrent(true)))
                    return false;

                if (!PassiveCaptureIsCurrent(held))
                    return false;

                LegacySaveOwnershipMapper.StoryRead story = held.Story;
                if (story == null ||
                    !LegacySaveOwnershipMapper.TryReadStory(held.Save,
                        held.DarkPresent, held.DarkValue, out LegacySaveOwnershipMapper.StoryRead now,
                        out _, out _) ||
                    !story.IsSameSource(now))
                    return false;
                LegacyBodyCapacityEvidence recomputed =
                    LegacySaveOwnershipMapper.BuildEvidence(now);
                if (recomputed.Bits != BodyEvidence.Bits ||
                    recomputed.Status != BodyEvidence.Status ||
                    !MixedCharacterStatComposition.SameFloatBits(
                        recomputed.DesignedValue, BodyEvidence.DesignedValue) ||
                    held.LoadWindow == null || !held.LoadWindow.Check())
                    return false;

                // The caller's predicate can run arbitrary code. It must run before
                // the terminal passive comparison so mutations made by a successful
                // callback cannot approve a stale map.
                return PassiveCaptureIsCurrent(held);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool PassiveCaptureIsCurrent(
            LegacySaveOwnershipMapper.Capture held)
        {
            return SaveInventoryField?.FieldType == typeof(Item) &&
                ItemParamsField?.FieldType == typeof(GameRes) &&
                ReferenceEquals(SaveInventoryField.GetValue(held.Save), held.Item) &&
                ReferenceEquals(ItemParamsField.GetValue(held.Item), held.Parameters) &&
                held.Resources.IsStillCurrent(held.Parameters) &&
                MixedCharacterStatComposition.SameFloatBits(
                    held.Save.game_version, held.GameVersion) &&
                ReferenceEquals(held.Save.buffs, held.SourceBuffs) &&
                held.BuffInputs.IsStillCurrent(held.SourceBuffs) &&
                held.Perks.IsStillCurrent(false) &&
                held.BuffCapture.IsStillCurrent(false) &&
                held.Story != null && held.Story.IsStillCurrent(held.Save);
        }
    }

    /// <summary>
    /// Maps a decoded legacy GameSave to its ownership map. Pure and
    /// callback-guarded: it reads the decoded object (never a live player),
    /// installs nothing, writes nothing and names no stored profile or file API.
    /// Proof by agreement: the eight mixed stats are accepted only when their
    /// raw values equal the campaign part that the save's own lists prove,
    /// composed with the audited buff overlay, bit for bit. See
    /// <c>NATIVE_SAVE_INGRESS_CONTRACT.md</c> and the legacy-save ownership
    /// section of <c>FORMAT_VERSION_MATRIX.md</c>.
    /// </summary>
    internal static class LegacySaveOwnershipMapper
    {
        /// <summary>Preimage tag version of the ownership digest (domain "GKOM").</summary>
        internal const ushort RuleVersion = 1;

        /// <summary>
        /// The first game version this map accepts, in thousandths (a floor on the
        /// game's own version, not a format). The game's <c>LateSaveFixer</c> rewrites
        /// <c>body_max</c> only for saves up to 1.032, which is the one fixer branch
        /// that touches a proof input, but it still changes other campaign state for
        /// older saves up to 1.406 and repairs state on every load (it adds the
        /// Persistence buff to <c>save.buffs</c>). So no version is "left alone": the
        /// proof has to come from the decoded object before the load completes, and
        /// 1.302 is a conservative floor above the 1.032 the proof itself needs.
        /// </summary>
        internal const int MinimumGameVersionThousandths = 1302;

        internal const int MaximumMembers = 64;
        internal const int MaximumBagKeys = 4096;
        internal const float MaximumMixedMagnitude = 1000000000f;

        internal const string ChurchOpeningPhrase = "bishop_2_1b";
        internal const string InquisitorNpcId = "npc_inquisitor";
        internal const string SecondBurningTaskId = "inquisitor_burn";
        internal const string SecondBurningFinishedPhrase = "@inquisitor_wine_ready";
        internal const string TentPhrase = "@inquisitor_tent";
        internal const string DarkEventPhrase = "@inquisitor_dark";
        internal const string DarkEventParameter = "dark_curce";

        private const int MaximumNameLength = 128;
        private const int MaximumBuffInputRecords = 64;
        private const float MaximumGameVersionScaled = 1000000f;
        private static readonly byte[] DigestTag = { (byte)'G', (byte)'K', (byte)'O', (byte)'M' };

        private static readonly string[] BurningHandoffPhrases =
        {
            "@inquisitor_flyer_buy",
            "@inquisitor_firewood_1_buy",
            "@inquisitor_flyer",
            "@inquisitor_firewood_1"
        };

        private static readonly FieldInfo SaveInventoryField =
            typeof(GameSave).GetField("_inventory",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResTypesField =
            typeof(GameRes).GetField("_res_type",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResValuesField =
            typeof(GameRes).GetField("_res_v",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo KnownNpcIdField =
            typeof(KnownNPC).GetField("npc_id",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly) ??
            typeof(KnownNPC).GetField("_npcId",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        /// <summary>
        /// Root-member ownership comes from the same authoritative 46-row table as
        /// the GKNW native-import witness. That table follows the 2026-11-13 user
        /// decision for catalog-ignored members: achievements and max_version are
        /// Character-owned, and has_global_craft_control is Campaign-owned. Names
        /// outside the table are refused; Excluded is used only for bag keys.
        /// </summary>
        /// <summary>
        /// Everything the map read, held for its passive currentness pin. Created
        /// only by <see cref="TryMap"/>.
        /// </summary>
        internal sealed class Capture
        {
            internal GameSave Save;
            internal float GameVersion;
            internal Item Item;
            internal GameRes Parameters;
            internal MixedCharacterStatComposition.MixedResourceValueCapture Resources;
            internal List<PlayerBuff> SourceBuffs;
            internal BuffInputSnapshot BuffInputs;
            internal PerkBonusProjection.CampaignPerkMembershipCapture Perks;
            internal PersonalBuffState.PersonalBuffContributionCapture BuffCapture;
            internal bool DarkPresent;
            internal float DarkValue;
            internal StoryRead Story;

            /// <summary>The caller's load window: the map is current only while it holds, and never again once it failed.</summary>
            internal CurrentnessGate LoadWindow;
        }

        /// <summary>
        /// The exact original buff membership and content used to create the
        /// contribution input. Contribution capture receives detached records,
        /// so native lookup callbacks cannot make its aggregate and definition
        /// signatures describe different active buffs.
        /// </summary>
        internal sealed class BuffInputSnapshot
        {
            internal PlayerBuff[] SourceRecords;
            internal string[] Ids;
            internal float[] EndTimes;
            internal float[] TickTimes;
            internal List<PlayerBuff> ContributionRecords;

            internal bool IsStillCurrent(IList<PlayerBuff> source)
            {
                if (source == null || SourceRecords == null || Ids == null ||
                    EndTimes == null || TickTimes == null ||
                    source.Count != SourceRecords.Length ||
                    Ids.Length != SourceRecords.Length ||
                    EndTimes.Length != SourceRecords.Length ||
                    TickTimes.Length != SourceRecords.Length)
                    return false;

                for (int index = 0; index < SourceRecords.Length; index++)
                {
                    PlayerBuff buff = source[index];
                    if (!ReferenceEquals(buff, SourceRecords[index]) || buff == null ||
                        !string.Equals(buff.buff_id, Ids[index], StringComparison.Ordinal) ||
                        !MixedCharacterStatComposition.SameFloatBits(
                            buff.end_time, EndTimes[index]) ||
                        !PersonalBuffState.TryReadTickTime(buff, out float tickTime) ||
                        !MixedCharacterStatComposition.SameFloatBits(
                            tickTime, TickTimes[index]))
                        return false;
                }
                return true;
            }
        }

        /// <summary>The story lists and records read once, plus the facts derived from them.</summary>
        internal sealed class StoryRead
        {
            internal List<string> BlackList;
            internal int BlackListCount;
            internal string[] BlackListValues;
            internal List<string> UnlockedPhrases;
            internal int UnlockedPhraseCount;
            internal string[] UnlockedPhraseValues;
            internal KnownNPCList KnownNpcs;
            internal List<KnownNPC> Npcs;
            internal int NpcCount;
            internal KnownNPC[] NpcRecords;
            internal string[] NpcIds;
            internal KnownNPC Inquisitor;
            internal List<KnownNPC.TaskState> Tasks;
            internal int TaskCount;
            internal KnownNPC.TaskState[] TaskRecords;
            internal string[] TaskIds;
            internal KnownNPC.TaskState.State[] TaskStates;
            internal KnownNPC.TaskState BurnTask;

            internal bool Church;
            internal bool Started;
            internal bool Finished;
            internal bool Tent;
            internal bool DarkFlag;
            internal bool DarkPhrase;
            internal bool DarkValueOther;
            internal LegacyBodyOrderHint OrderHint;

            internal bool IsSameSource(StoryRead other)
            {
                return other != null &&
                    ReferenceEquals(BlackList, other.BlackList) &&
                    BlackListCount == other.BlackListCount &&
                    SameStrings(BlackListValues, other.BlackListValues) &&
                    ReferenceEquals(UnlockedPhrases, other.UnlockedPhrases) &&
                    UnlockedPhraseCount == other.UnlockedPhraseCount &&
                    SameStrings(UnlockedPhraseValues, other.UnlockedPhraseValues) &&
                    ReferenceEquals(KnownNpcs, other.KnownNpcs) &&
                    ReferenceEquals(Npcs, other.Npcs) &&
                    NpcCount == other.NpcCount &&
                    SameNpcs(other) &&
                    ReferenceEquals(Inquisitor, other.Inquisitor) &&
                    ReferenceEquals(Tasks, other.Tasks) &&
                    TaskCount == other.TaskCount &&
                    SameTasks(other) &&
                    ReferenceEquals(BurnTask, other.BurnTask);
            }

            internal bool IsStillCurrent(GameSave save)
            {
                if (save == null || !ReferenceEquals(save.black_list_of_phrases, BlackList) ||
                    !ReferenceEquals(save.unlocked_phrases, UnlockedPhrases) ||
                    !ReferenceEquals(save.known_npcs, KnownNpcs) ||
                    !ReferenceEquals(KnownNpcs?.npcs, Npcs) ||
                    BlackList == null || UnlockedPhrases == null || Npcs == null ||
                    NpcRecords == null || NpcIds == null ||
                    BlackList.Count != BlackListCount ||
                    UnlockedPhrases.Count != UnlockedPhraseCount ||
                    Npcs.Count != NpcCount || NpcRecords.Length != NpcCount ||
                    NpcIds.Length != NpcCount ||
                    !SameLiveStrings(BlackList, BlackListValues) ||
                    !SameLiveStrings(UnlockedPhrases, UnlockedPhraseValues))
                    return false;

                if (KnownNpcIdField == null || KnownNpcIdField.FieldType != typeof(string))
                    return false;
                for (int index = 0; index < NpcCount; index++)
                {
                    KnownNPC npc = Npcs[index];
                    if (!ReferenceEquals(npc, NpcRecords[index]) || npc == null ||
                        !string.Equals(KnownNpcIdField.GetValue(npc) as string,
                            NpcIds[index], StringComparison.Ordinal))
                        return false;
                }

                if (Inquisitor == null)
                    return TaskRecords != null && TaskRecords.Length == 0 &&
                        Tasks == null && TaskCount == 0;
                if (!ReferenceEquals(Inquisitor.tasks, Tasks) || Tasks == null ||
                    TaskRecords == null || TaskIds == null || TaskStates == null ||
                    Tasks.Count != TaskCount || TaskCount != TaskRecords.Length ||
                    TaskIds.Length != TaskCount || TaskStates.Length != TaskCount)
                    return false;
                for (int index = 0; index < TaskCount; index++)
                {
                    KnownNPC.TaskState task = Tasks[index];
                    if (!ReferenceEquals(task, TaskRecords[index]) || task == null ||
                        !string.Equals(task.id, TaskIds[index], StringComparison.Ordinal) ||
                        task.state != TaskStates[index])
                        return false;
                }
                return true;
            }

            private bool SameNpcs(StoryRead other)
            {
                if (NpcRecords == null || other.NpcRecords == null || NpcIds == null ||
                    other.NpcIds == null || NpcRecords.Length != other.NpcRecords.Length ||
                    NpcIds.Length != other.NpcIds.Length)
                    return false;
                for (int index = 0; index < NpcRecords.Length; index++)
                    if (!ReferenceEquals(NpcRecords[index], other.NpcRecords[index]) ||
                        !string.Equals(NpcIds[index], other.NpcIds[index], StringComparison.Ordinal))
                        return false;
                return true;
            }

            private bool SameTasks(StoryRead other)
            {
                if (TaskRecords == null || other.TaskRecords == null || TaskIds == null ||
                    other.TaskIds == null || TaskStates == null || other.TaskStates == null ||
                    TaskRecords.Length != other.TaskRecords.Length ||
                    TaskIds.Length != other.TaskIds.Length ||
                    TaskStates.Length != other.TaskStates.Length)
                    return false;
                for (int index = 0; index < TaskRecords.Length; index++)
                    if (!ReferenceEquals(TaskRecords[index], other.TaskRecords[index]) ||
                        !string.Equals(TaskIds[index], other.TaskIds[index], StringComparison.Ordinal) ||
                        TaskStates[index] != other.TaskStates[index])
                        return false;
                return true;
            }

            private static bool SameStrings(string[] left, string[] right)
            {
                if (left == null || right == null || left.Length != right.Length) return false;
                for (int index = 0; index < left.Length; index++)
                    if (!string.Equals(left[index], right[index], StringComparison.Ordinal))
                        return false;
                return true;
            }

            private static bool SameLiveStrings(List<string> live, string[] snapshot)
            {
                if (live == null || snapshot == null || live.Count != snapshot.Length) return false;
                for (int index = 0; index < snapshot.Length; index++)
                    if (!string.Equals(live[index], snapshot[index], StringComparison.Ordinal))
                        return false;
                return true;
            }
        }

        /// <summary>
        /// Maps one decoded legacy save. Returns true with a map (proven or not;
        /// an unproven map is a result so a probe can report why) or false with a
        /// refusal and a short diagnostic that names no value and no identifier.
        /// <paramref name="isCurrent"/> is called before the first read, after the
        /// perk and buff captures and after the story reads; false or a throw is
        /// <see cref="LegacySaveOwnershipRefusal.SourceChanged"/>. The predicate
        /// is the load window: the returned map keeps it and is current only while
        /// it holds (see <see cref="LegacySaveOwnershipMap.IsStillCurrent"/>), so it
        /// has to turn false when the load completes.
        /// </summary>
        internal static bool TryMap(
            GameSave save,
            IReadOnlyList<string> memberNames,
            Func<bool> isCurrent,
            out LegacySaveOwnershipMap map,
            out LegacySaveOwnershipRefusal refusal,
            out string detail)
        {
            map = null;
            refusal = LegacySaveOwnershipRefusal.InvalidInput;
            detail = "the decoded save, its member names or the currentness check is missing";
            if (save == null || memberNames == null || isCurrent == null)
                return false;

            var gate = new CurrentnessGate(isCurrent);
            try
            {
                return TryMapCore(save, memberNames, gate, out map, out refusal, out detail);
            }
            catch (Exception)
            {
                map = null;
                if (gate.Changed)
                {
                    refusal = LegacySaveOwnershipRefusal.SourceChanged;
                    detail = "the decoded save changed while it was being mapped";
                }
                else
                {
                    refusal = LegacySaveOwnershipRefusal.InvalidInput;
                    detail = "the decoded save could not be read exactly";
                }
                return false;
            }
        }

        internal sealed class CurrentnessGate
        {
            private readonly Func<bool> predicate;

            internal CurrentnessGate(Func<bool> predicate)
            {
                this.predicate = predicate;
            }

            internal bool Changed { get; private set; }

            internal bool Check()
            {
                if (Changed) return false;
                bool current;
                try
                {
                    current = predicate();
                }
                catch (Exception)
                {
                    current = false;
                }
                if (!current) Changed = true;
                return current;
            }
        }

        private static bool TryCaptureBuffInputs(
            List<PlayerBuff> sourceBuffs,
            out BuffInputSnapshot snapshot)
        {
            snapshot = null;
            if (sourceBuffs == null || sourceBuffs.Count > MaximumBuffInputRecords)
                return false;

            PlayerBuff[] sourceRecords = sourceBuffs.ToArray();
            var ids = new string[sourceRecords.Length];
            var endTimes = new float[sourceRecords.Length];
            var tickTimes = new float[sourceRecords.Length];
            var contributionRecords = new List<PlayerBuff>(sourceRecords.Length);
            for (int index = 0; index < sourceRecords.Length; index++)
            {
                PlayerBuff source = sourceRecords[index];
                if (source == null ||
                    !PersonalBuffState.TryReadTickTime(source, out float tickTime) ||
                    !PersonalBuffState.TryCloneBuffRecord(source, out PlayerBuff clone))
                    return false;

                string id = source.buff_id;
                float endTime = source.end_time;
                if (!string.Equals(clone.buff_id, id, StringComparison.Ordinal) ||
                    !MixedCharacterStatComposition.SameFloatBits(clone.end_time, endTime) ||
                    !PersonalBuffState.TryReadTickTime(clone, out float clonedTickTime) ||
                    !MixedCharacterStatComposition.SameFloatBits(clonedTickTime, tickTime))
                    return false;

                ids[index] = id;
                endTimes[index] = endTime;
                tickTimes[index] = tickTime;
                contributionRecords.Add(clone);
            }

            var candidate = new BuffInputSnapshot
            {
                SourceRecords = sourceRecords,
                Ids = ids,
                EndTimes = endTimes,
                TickTimes = tickTimes,
                ContributionRecords = contributionRecords
            };
            if (!candidate.IsStillCurrent(sourceBuffs)) return false;
            snapshot = candidate;
            return true;
        }

        private static bool Refuse(
            LegacySaveOwnershipRefusal reason,
            string message,
            out LegacySaveOwnershipMap map,
            out LegacySaveOwnershipRefusal refusal,
            out string detail)
        {
            map = null;
            refusal = reason;
            detail = message;
            return false;
        }

        private static bool TryMapCore(
            GameSave save,
            IReadOnlyList<string> memberNames,
            CurrentnessGate gate,
            out LegacySaveOwnershipMap map,
            out LegacySaveOwnershipRefusal refusal,
            out string detail)
        {
            const string changed = "the decoded save changed while it was being mapped";
            if (!gate.Check())
                return Refuse(LegacySaveOwnershipRefusal.SourceChanged, changed,
                    out map, out refusal, out detail);

            // Step 1: inputs and the version floor.
            int memberCount = memberNames.Count;
            if (memberCount <= 0)
                return Refuse(LegacySaveOwnershipRefusal.InvalidInput,
                    "the save has no top-level member names", out map, out refusal, out detail);
            if (memberCount > MaximumMembers)
                return Refuse(LegacySaveOwnershipRefusal.Oversized,
                    "the save has more top-level members than the map admits",
                    out map, out refusal, out detail);
            var names = new string[memberCount];
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < names.Length; index++)
            {
                string name = memberNames[index];
                if (string.IsNullOrEmpty(name))
                    return Refuse(LegacySaveOwnershipRefusal.InvalidInput,
                        "a top-level member name is empty", out map, out refusal, out detail);
                if (!seenNames.Add(name))
                    return Refuse(LegacySaveOwnershipRefusal.DuplicateMember,
                        "a top-level member name repeats", out map, out refusal, out detail);
                names[index] = name;
            }

            float version = save.game_version;
            float scaledVersion = version * 1000f;
            if (float.IsNaN(scaledVersion) || float.IsInfinity(scaledVersion) ||
                scaledVersion < 0f || scaledVersion > MaximumGameVersionScaled)
                return Refuse(LegacySaveOwnershipRefusal.UnsupportedGameVersion,
                    "the save game version is not a usable number", out map, out refusal, out detail);
            // Mathf.RoundToInt: round half to even.
            int versionThousandths = (int)Math.Round((double)scaledVersion);
            if (versionThousandths < MinimumGameVersionThousandths)
                return Refuse(LegacySaveOwnershipRefusal.UnsupportedGameVersion,
                    "the save predates the oldest game version the map accepts",
                    out map, out refusal, out detail);

            var entries = new List<LegacySaveOwnershipEntry>(names.Length + 32);
            int campaign = 0;
            int personal = 0;
            int excluded = 0;
            int mixed = 0;

            // Step 2: members. The manifest-ignored members are classified from
            // this mapper's own table before the policy sees them, so the policy
            // logs no "unclassified" diagnostic for a name every real save holds.
            for (int index = 0; index < names.Length; index++)
            {
                string name = names[index];
                if (!TryClassifyMember(name, out LegacySaveFieldClass memberClass))
                    return Refuse(LegacySaveOwnershipRefusal.UnclassifiedMember,
                        "a top-level member has no ownership class", out map, out refusal, out detail);
                entries.Add(new LegacySaveOwnershipEntry(LegacySaveEntryKind.Member, name, memberClass));
                Count(memberClass, ref campaign, ref personal, ref excluded);
            }

            // Step 3: the player bag.
            Item item = SaveInventoryField?.FieldType == typeof(Item)
                ? SaveInventoryField.GetValue(save) as Item
                : null;
            GameRes parameters = item?.GetParams();
            List<string> keyList = parameters == null
                ? null : GameResTypesField?.GetValue(parameters) as List<string>;
            List<float> valueList = parameters == null
                ? null : GameResValuesField?.GetValue(parameters) as List<float>;
            if (item == null || parameters == null || keyList == null || valueList == null ||
                keyList.Count != valueList.Count)
                return Refuse(LegacySaveOwnershipRefusal.PlayerRecordUnavailable,
                    "the saved player record or its parameter vector is unavailable",
                    out map, out refusal, out detail);
            if (keyList.Count > MaximumBagKeys)
                return Refuse(LegacySaveOwnershipRefusal.Oversized,
                    "the saved player parameter vector is larger than the map admits",
                    out map, out refusal, out detail);
            if (!MixedCharacterStatComposition.TryCaptureResourceValues(parameters,
                    out MixedCharacterStatComposition.MixedResourceValueCapture resources, out _))
                return Refuse(LegacySaveOwnershipRefusal.PlayerRecordUnavailable,
                    "the saved player parameters could not be frozen exactly",
                    out map, out refusal, out detail);
            string[] keys = keyList.ToArray();
            float[] values = valueList.ToArray();
            if (!resources.IsStillCurrent(parameters))
                return Refuse(LegacySaveOwnershipRefusal.SourceChanged, changed,
                    out map, out refusal, out detail);

            int[] mixedAt = new int[PersonalMixedStatResiduals.Count];
            for (int index = 0; index < mixedAt.Length; index++) mixedAt[index] = -1;
            bool darkPresent = false;
            float darkValue = 0f;
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < keys.Length; index++)
            {
                string key = keys[index];
                if (string.IsNullOrEmpty(key) || !seenKeys.Add(key))
                    return Refuse(LegacySaveOwnershipRefusal.DuplicateParameter,
                        "a saved player parameter key is empty or repeats",
                        out map, out refusal, out detail);
                int mixedIndex = IndexOfMixedKey(key);
                if (mixedIndex >= 0) mixedAt[mixedIndex] = index;
                if (string.Equals(key, DarkEventParameter, StringComparison.Ordinal))
                {
                    darkPresent = true;
                    darkValue = values[index];
                }
            }

            for (int index = 0; index < keys.Length; index++)
            {
                string key = keys[index];
                int mixedIndex = IndexOfMixedKey(key);
                if (mixedIndex < 0)
                {
                    for (int exact = 0; exact < mixedAt.Length; exact++)
                    {
                        if (mixedAt[exact] >= 0 &&
                            IsAliasOf(key, PersonalMixedStatResiduals.GetKey(exact)))
                            return Refuse(LegacySaveOwnershipRefusal.DuplicateParameter,
                                "a saved player parameter aliases a mixed stat key",
                                out map, out refusal, out detail);
                    }
                    if (IsDedicatedScalarKey(key))
                        return Refuse(LegacySaveOwnershipRefusal.DuplicateParameter,
                            "a dedicated GameRes scalar is also stored in the parameter vector",
                            out map, out refusal, out detail);
                }

                if (mixedIndex >= 0 || string.Equals(key, DarkEventParameter, StringComparison.Ordinal))
                {
                    if (!IsSupportedMixedValue(values[index]))
                        return Refuse(LegacySaveOwnershipRefusal.UnsupportedParameterValue,
                            "a mixed stat or story flag value is outside its exact finite range",
                            out map, out refusal, out detail);
                }

                if (!TryClassifyParameter(key, mixedIndex >= 0, out LegacySaveFieldClass keyClass,
                        out LegacySaveOwnershipRefusal parameterRefusal))
                    return Refuse(parameterRefusal,
                        "a saved player parameter has no ownership class",
                        out map, out refusal, out detail);
                entries.Add(new LegacySaveOwnershipEntry(LegacySaveEntryKind.BagKey, key, keyClass));
                Count(keyClass, ref campaign, ref personal, ref excluded);
            }

            string[] scalars = StateOwnershipPolicy.GetDedicatedPlayerGameResScalarKeys();
            for (int index = 0; index < scalars.Length; index++)
            {
                if (!TryClassifyParameter(scalars[index], false, out LegacySaveFieldClass scalarClass,
                        out LegacySaveOwnershipRefusal scalarRefusal))
                    return Refuse(scalarRefusal,
                        "a GameRes scalar has no ownership class", out map, out refusal, out detail);
                entries.Add(new LegacySaveOwnershipEntry(
                    LegacySaveEntryKind.BagScalar, scalars[index], scalarClass));
                Count(scalarClass, ref campaign, ref personal, ref excluded);
            }

            // Step 4: perks and buffs. The perk capture checks the currentness
            // predicate after each native lookup; the buff capture does not, so
            // the predicate and the captured list identities are checked after.
            // A capture that fails after a callback replaced its source list is a
            // changed source, not a refused perk or buff set.
            List<string> perksBefore = save.unlocked_perks;
            if (!PerkBonusProjection.TryCaptureCompleteMembership(save, gate.Check,
                    out PerkBonusProjection.CampaignPerkMembershipCapture perks, out _))
            {
                return gate.Changed || !ReferenceEquals(save.unlocked_perks, perksBefore)
                    ? Refuse(LegacySaveOwnershipRefusal.SourceChanged, changed,
                        out map, out refusal, out detail)
                    : Refuse(LegacySaveOwnershipRefusal.PerkMembershipRefused,
                        "the unlocked perks do not match their audited definitions",
                        out map, out refusal, out detail);
            }
            List<PlayerBuff> sourceBuffs = save.buffs;
            if (sourceBuffs == null ||
                !TryCaptureBuffInputs(sourceBuffs, out BuffInputSnapshot buffInputs))
            {
                return Refuse(LegacySaveOwnershipRefusal.BuffSetRefused,
                    "the active buffs could not be frozen exactly",
                    out map, out refusal, out detail);
            }
            if (!ReferenceEquals(save.buffs, sourceBuffs) ||
                !buffInputs.IsStillCurrent(sourceBuffs))
                return Refuse(LegacySaveOwnershipRefusal.SourceChanged, changed,
                    out map, out refusal, out detail);

            if (!PersonalBuffState.TryCaptureContributions(buffInputs.ContributionRecords,
                    out PersonalBuffState.PersonalBuffContributionCapture buffCapture, out _))
            {
                return gate.Changed ||
                    !ReferenceEquals(save.buffs, sourceBuffs) ||
                    !buffInputs.IsStillCurrent(sourceBuffs)
                    ? Refuse(LegacySaveOwnershipRefusal.SourceChanged, changed,
                        out map, out refusal, out detail)
                    : Refuse(LegacySaveOwnershipRefusal.BuffSetRefused,
                        "the active buffs do not match their audited definitions",
                        out map, out refusal, out detail);
            }
            if (!gate.Check() || !ReferenceEquals(save.buffs, sourceBuffs) ||
                !ReferenceEquals(SaveInventoryField.GetValue(save), item) ||
                !resources.IsStillCurrent(parameters) ||
                !perks.IsStillCurrent(false) ||
                !buffInputs.IsStillCurrent(sourceBuffs) ||
                !buffCapture.IsStillCurrent(false))
                return Refuse(LegacySaveOwnershipRefusal.SourceChanged, changed,
                    out map, out refusal, out detail);

            // Step 5: story evidence, passive reads only.
            if (!TryReadStory(save, darkPresent, darkValue, out StoryRead story,
                    out LegacySaveOwnershipRefusal storyRefusal, out string storyDetail))
                return Refuse(storyRefusal, storyDetail, out map, out refusal, out detail);
            if (!gate.Check())
                return Refuse(LegacySaveOwnershipRefusal.SourceChanged, changed,
                    out map, out refusal, out detail);
            LegacyBodyCapacityEvidence evidence = BuildEvidence(story);

            // Step 6: the split of the eight mixed keys.
            int count = PersonalMixedStatResiduals.Count;
            var campaignValues = new float[count];
            var overlayValues = new float[count];
            var rawValues = new float[count];
            var rawPresent = new bool[count];
            var composes = new bool[count];
            for (int index = 0; index < count; index++)
            {
                string key = PersonalMixedStatResiduals.GetKey(index);
                float campaignPart = index == 0 ? perks.Armor
                    : index == 1 ? perks.Damage
                    : index == 3 && evidence.Status == LegacyBodyEvidenceStatus.Consistent
                        ? evidence.DesignedValue
                        : 0f;
                float overlay = buffCapture.GetContribution(key);
                float raw = 0f;
                bool present = mixedAt[index] >= 0;
                if (present) raw = values[mixedAt[index]];
                campaignValues[index] = campaignPart;
                overlayValues[index] = overlay;
                rawValues[index] = raw;
                rawPresent[index] = present;
                composes[index] =
                    MixedCharacterStatComposition.TryCompose(
                        campaignPart, 0f, overlay, out float expected) &&
                    MixedCharacterStatComposition.SameFloatBits(raw, expected);
                if (present) mixed++;
            }
            if (evidence.Status != LegacyBodyEvidenceStatus.Consistent)
                composes[3] = false;

            // Step 7: the digest, then the final passive pin.
            entries.Sort(CompareEntries);
            LegacySaveOwnershipEntry[] sorted = entries.ToArray();
            if (sorted.Length > ushort.MaxValue)
                return Refuse(LegacySaveOwnershipRefusal.Oversized,
                    "the save has more classified fields than the digest admits",
                    out map, out refusal, out detail);
            byte[] digest = ComputeDigest(names.Length, versionThousandths, sorted, evidence,
                campaignValues, overlayValues, rawValues, rawPresent, composes);
            if (digest == null)
                return Refuse(LegacySaveOwnershipRefusal.InvalidInput,
                    "a field name could not be encoded exactly", out map, out refusal, out detail);

            var held = new Capture
            {
                Save = save,
                GameVersion = version,
                Item = item,
                Parameters = parameters,
                Resources = resources,
                SourceBuffs = sourceBuffs,
                BuffInputs = buffInputs,
                Perks = perks,
                BuffCapture = buffCapture,
                DarkPresent = darkPresent,
                DarkValue = darkValue,
                Story = story,
                LoadWindow = gate
            };
            var candidate = new LegacySaveOwnershipMap(names.Length, versionThousandths, sorted,
                campaign, personal, excluded, mixed, campaignValues, overlayValues, rawValues,
                rawPresent, composes, evidence, digest, held);
            if (!candidate.IsStillCurrent(false))
                return Refuse(LegacySaveOwnershipRefusal.SourceChanged, changed,
                    out map, out refusal, out detail);

            map = candidate;
            refusal = LegacySaveOwnershipRefusal.None;
            detail = string.Empty;
            return true;
        }

        private static void Count(LegacySaveFieldClass fieldClass,
            ref int campaign, ref int personal, ref int excluded)
        {
            switch (fieldClass)
            {
                case LegacySaveFieldClass.Campaign: campaign++; break;
                case LegacySaveFieldClass.Personal: personal++; break;
                case LegacySaveFieldClass.Excluded: excluded++; break;
                default: break;
            }
        }

        private static int CompareEntries(LegacySaveOwnershipEntry left, LegacySaveOwnershipEntry right)
        {
            int kind = ((int)left.Kind).CompareTo((int)right.Kind);
            return kind != 0 ? kind : string.CompareOrdinal(left.Name, right.Name);
        }

        private static bool TryClassifyMember(string name, out LegacySaveFieldClass fieldClass)
        {
            fieldClass = 0;
            if (name.Length > MaximumNameLength ||
                !LegacyNativeImportOwnershipTable.TryClassify(
                    LegacyNativeImportOwnershipTable.Entries, name,
                    out LegacyNativeImportRootOwner owner))
                return false;

            switch (owner)
            {
                case LegacyNativeImportRootOwner.Campaign:
                    fieldClass = LegacySaveFieldClass.Campaign;
                    return true;
                case LegacyNativeImportRootOwner.Character:
                    fieldClass = LegacySaveFieldClass.Personal;
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryClassifyParameter(
            string key,
            bool isExactMixedKey,
            out LegacySaveFieldClass fieldClass,
            out LegacySaveOwnershipRefusal refusal)
        {
            fieldClass = 0;
            refusal = LegacySaveOwnershipRefusal.UnclassifiedParameter;
            if (key.Length > MaximumNameLength) return false;
            switch (StateOwnershipPolicy.ClassifyPlayerGameResParameter(key).Ownership)
            {
                case StateOwnershipKind.Campaign:
                    fieldClass = LegacySaveFieldClass.Campaign;
                    return true;
                case StateOwnershipKind.Character:
                    fieldClass = LegacySaveFieldClass.Personal;
                    return true;
                case StateOwnershipKind.ContextualSplit:
                    // Only the exact spelling of one of the eight keys is a mixed
                    // stat; a differently spelled alias is ambiguous.
                    if (!isExactMixedKey) return false;
                    fieldClass = LegacySaveFieldClass.MixedSplit;
                    return true;
                case StateOwnershipKind.Derived:
                case StateOwnershipKind.SessionRuntime:
                case StateOwnershipKind.LocalConfiguration:
                    fieldClass = LegacySaveFieldClass.Excluded;
                    return true;
                default:
                    return false;
            }
        }

        private static int IndexOfMixedKey(string key)
        {
            for (int index = 0; index < PersonalMixedStatResiduals.Count; index++)
                if (string.Equals(key, PersonalMixedStatResiduals.GetKey(index), StringComparison.Ordinal))
                    return index;
            return -1;
        }

        private static bool IsDedicatedScalarKey(string key)
        {
            string[] scalars = StateOwnershipPolicy.GetDedicatedPlayerGameResScalarKeys();
            for (int index = 0; index < scalars.Length; index++)
                if (string.Equals(key, scalars[index], StringComparison.Ordinal))
                    return true;
            return false;
        }

        /// <summary>The perk projection's alias rule: trimmed, leading '@' ignored, case-insensitive.</summary>
        private static bool IsAliasOf(string value, string exact)
        {
            if (value == null) return false;
            string normalized = value.Trim();
            int start = 0;
            while (start < normalized.Length && normalized[start] == '@') start++;
            return string.Equals(normalized.Substring(start), exact, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSupportedMixedValue(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value) ||
                Math.Abs((double)value) > MaximumMixedMagnitude)
                return false;
            float magnitude = Math.Abs(value);
            return magnitude == 0f || magnitude >= 1.17549435E-38f;
        }

        /// <summary>
        /// Reads the story markers of the church opening, the second burning and
        /// the dark-organ event. Passive: it scans <c>known_npcs.npcs</c> by exact
        /// id and never calls <c>GetOrCreateNPC</c> (which creates records and calls
        /// the balance and achievement systems).
        /// </summary>
        internal static bool TryReadStory(
            GameSave save,
            bool darkPresent,
            float darkValue,
            out StoryRead story,
            out LegacySaveOwnershipRefusal refusal,
            out string detail)
        {
            story = null;
            refusal = LegacySaveOwnershipRefusal.InvalidInput;
            detail = "the story lists of the save are unavailable";
            List<string> blackList = save.black_list_of_phrases;
            List<string> unlocked = save.unlocked_phrases;
            KnownNPCList known = save.known_npcs;
            List<KnownNPC> npcs = known?.npcs;
            if (blackList == null || unlocked == null || known == null || npcs == null)
                return false;

            var read = new StoryRead
            {
                BlackList = blackList,
                BlackListCount = blackList.Count,
                BlackListValues = blackList.ToArray(),
                UnlockedPhrases = unlocked,
                UnlockedPhraseCount = unlocked.Count,
                UnlockedPhraseValues = unlocked.ToArray(),
                KnownNpcs = known,
                Npcs = npcs,
                NpcCount = npcs.Count,
                NpcRecords = npcs.ToArray(),
                TaskRecords = new KnownNPC.TaskState[0],
                TaskIds = new string[0],
                TaskStates = new KnownNPC.TaskState.State[0]
            };
            read.NpcIds = new string[read.NpcRecords.Length];

            refusal = LegacySaveOwnershipRefusal.DuplicateStoryRecord;
            detail = "a story marker or record appears more than once";
            if (!TryCountPhrase(blackList, ChurchOpeningPhrase, out int churchCount) ||
                !TryCountPhrase(unlocked, SecondBurningFinishedPhrase, out int finishedCount) ||
                !TryCountPhrase(unlocked, TentPhrase, out int tentCount) ||
                !TryCountPhrase(unlocked, DarkEventPhrase, out int darkPhraseCount))
                return false;

            KnownNPC inquisitor = null;
            for (int index = 0; index < read.NpcRecords.Length; index++)
            {
                KnownNPC npc = read.NpcRecords[index];
                if (npc == null)
                {
                    refusal = LegacySaveOwnershipRefusal.InvalidInput;
                    detail = "a known NPC record is empty";
                    return false;
                }
                string npcId = npc.npc_id;
                read.NpcIds[index] = npcId;
                if (!string.Equals(npcId, InquisitorNpcId, StringComparison.Ordinal))
                    continue;
                if (inquisitor != null) return false;
                inquisitor = npc;
            }

            bool started = false;
            if (inquisitor != null)
            {
                List<KnownNPC.TaskState> tasks = inquisitor.tasks;
                if (tasks == null)
                {
                    refusal = LegacySaveOwnershipRefusal.InvalidInput;
                    detail = "the Inquisitor's task list is unavailable";
                    return false;
                }
                read.Inquisitor = inquisitor;
                read.Tasks = tasks;
                read.TaskRecords = tasks.ToArray();
                read.TaskCount = read.TaskRecords.Length;
                read.TaskIds = new string[read.TaskCount];
                read.TaskStates = new KnownNPC.TaskState.State[read.TaskCount];
                for (int index = 0; index < read.TaskRecords.Length; index++)
                {
                    KnownNPC.TaskState task = read.TaskRecords[index];
                    if (task == null)
                    {
                        refusal = LegacySaveOwnershipRefusal.InvalidInput;
                        detail = "a task record is empty";
                        return false;
                    }
                    string taskId = task.id;
                    KnownNPC.TaskState.State taskState = task.state;
                    read.TaskIds[index] = taskId;
                    read.TaskStates[index] = taskState;
                    if (!string.Equals(taskId, SecondBurningTaskId, StringComparison.Ordinal))
                        continue;
                    if (read.BurnTask != null) return false;
                    read.BurnTask = task;
                    started = taskState == KnownNPC.TaskState.State.Complete;
                }
            }

            read.Church = churchCount == 1;
            read.Started = started;
            read.Finished = finishedCount == 1;
            read.Tent = tentCount == 1;
            read.DarkPhrase = darkPhraseCount == 1;
            read.DarkFlag = darkPresent && MixedCharacterStatComposition.SameFloatBits(darkValue, 1f);
            read.DarkValueOther = darkPresent &&
                !read.DarkFlag && !MixedCharacterStatComposition.SameFloatBits(darkValue, 0f);

            int lastHandoff = -1;
            for (int index = 0; index < BurningHandoffPhrases.Length; index++)
                lastHandoff = Math.Max(lastHandoff, blackList.LastIndexOf(BurningHandoffPhrases[index]));
            int churchIndex = read.Church ? blackList.IndexOf(ChurchOpeningPhrase) : -1;
            read.OrderHint = churchIndex < 0 || lastHandoff < 0 ? LegacyBodyOrderHint.Unknown
                : lastHandoff < churchIndex ? LegacyBodyOrderHint.BurningFirst
                : LegacyBodyOrderHint.ChurchFirst;

            story = read;
            refusal = LegacySaveOwnershipRefusal.None;
            detail = string.Empty;
            return true;
        }

        private static bool TryCountPhrase(List<string> list, string phrase, out int count)
        {
            count = 0;
            for (int index = 0; index < list.Count; index++)
                if (string.Equals(list[index], phrase, StringComparison.Ordinal))
                    count++;
            return count <= 1;
        }

        /// <summary>
        /// Consistent iff the burning started exactly when it finished, the dark
        /// event's flag and phrase agree, and neither the tent phrase nor the dark
        /// event exists without a finished burning. A burning that started but
        /// has not finished (the save was taken inside the cutscene) is its own
        /// status. Everything else cannot happen natively.
        /// </summary>
        internal static LegacyBodyCapacityEvidence BuildEvidence(StoryRead read)
        {
            bool restHolds = read.DarkFlag == read.DarkPhrase &&
                (!read.Tent || read.Finished) &&
                (!read.DarkFlag || read.Finished) &&
                !read.DarkValueOther;
            LegacyBodyEvidenceStatus status =
                read.Started == read.Finished && restHolds
                    ? LegacyBodyEvidenceStatus.Consistent
                    : read.Started && !read.Finished && restHolds
                        ? LegacyBodyEvidenceStatus.SecondBurningIncomplete
                        : LegacyBodyEvidenceStatus.Inconsistent;
            float designed = status == LegacyBodyEvidenceStatus.Consistent
                ? (read.Church ? 1f : 0f) + (read.Finished ? 1f : 0f) + (read.DarkFlag ? 1f : 0f)
                : 0f;
            return new LegacyBodyCapacityEvidence(read.Church, read.Started, read.Finished,
                read.Tent, read.DarkFlag, read.DarkPhrase, status, designed, read.OrderHint);
        }

        /// <summary>The ownership digest: SHA-256 over the fixed little-endian preimage (domain "GKOM", <see cref="RuleVersion"/>); null if a name cannot be encoded.</summary>
        internal static byte[] ComputeDigest(
            int memberCount,
            int versionThousandths,
            LegacySaveOwnershipEntry[] entries,
            LegacyBodyCapacityEvidence evidence,
            float[] campaignValues,
            float[] overlayValues,
            float[] rawValues,
            bool[] rawPresent,
            bool[] composes)
        {
            var sink = new List<byte>(256 + entries.Length * 24);
            sink.AddRange(DigestTag);
            PutUInt16(sink, RuleVersion);
            PutUInt32(sink, unchecked((uint)versionThousandths));
            PutUInt16(sink, (ushort)memberCount);
            PutUInt16(sink, (ushort)entries.Length);
            var encoding = new UTF8Encoding(false, true);
            for (int index = 0; index < entries.Length; index++)
            {
                byte[] name;
                try
                {
                    name = encoding.GetBytes(entries[index].Name);
                }
                catch (Exception)
                {
                    return null;
                }
                if (name.Length > ushort.MaxValue) return null;
                sink.Add((byte)entries[index].Kind);
                PutUInt16(sink, (ushort)name.Length);
                sink.AddRange(name);
                sink.Add((byte)entries[index].Class);
            }
            sink.Add(evidence.Bits);
            sink.Add((byte)evidence.Status);
            for (int index = 0; index < campaignValues.Length; index++)
            {
                PutUInt32(sink, FloatBits(campaignValues[index]));
                PutUInt32(sink, FloatBits(overlayValues[index]));
                PutUInt32(sink, FloatBits(rawValues[index]));
                sink.Add(rawPresent[index] ? (byte)1 : (byte)0);
                sink.Add(composes[index] ? (byte)1 : (byte)0);
            }

            using (SHA256 hash = SHA256.Create())
                return hash.ComputeHash(sink.ToArray());
        }

        private static uint FloatBits(float value)
            => unchecked((uint)BitConverter.ToInt32(BitConverter.GetBytes(value), 0));

        private static void PutUInt16(List<byte> sink, ushort value)
        {
            sink.Add((byte)(value & 0xFF));
            sink.Add((byte)(value >> 8));
        }

        private static void PutUInt32(List<byte> sink, uint value)
        {
            sink.Add((byte)(value & 0xFF));
            sink.Add((byte)((value >> 8) & 0xFF));
            sink.Add((byte)((value >> 16) & 0xFF));
            sink.Add((byte)(value >> 24));
        }
    }
}
