using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The native save's serialized clock before LateSaveFixer advances it. The
    /// slot info clock is checked as a binding, but this decoded clock is the
    /// value used to timestamp original buffs.
    /// </summary>
    internal sealed class LegacyOriginalSaveClock
    {
        private const BindingFlags InstanceFields = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly FieldInfo SerializedClockField =
            typeof(GameSave).GetField("_serialized_time_of_day", InstanceFields);

        private readonly GameSave save;
        private readonly object serializedClock;
        private readonly FieldInfo timeOfDayField;
        private readonly int day;
        private readonly float rawTimeOfDay;

        private LegacyOriginalSaveClock(GameSave sourceSave, object sourceClock,
            FieldInfo sourceTimeField, int sourceDay, float sourceRawTime,
            float sourceGameTime)
        {
            save = sourceSave;
            serializedClock = sourceClock;
            timeOfDayField = sourceTimeField;
            day = sourceDay;
            rawTimeOfDay = sourceRawTime;
            GameTime = sourceGameTime;
        }

        internal float GameTime { get; }

        internal static bool TryCapture(GameSave source,
            out LegacyOriginalSaveClock clock)
        {
            clock = null;
            try
            {
                if (source == null || SerializedClockField == null ||
                    SerializedClockField.FieldType == null)
                    return false;
                object serialized = SerializedClockField.GetValue(source);
                FieldInfo rawField = serialized?.GetType().GetField(
                    "time_of_day", InstanceFields);
                if (serialized == null || rawField == null ||
                    rawField.FieldType != typeof(float))
                    return false;
                int sourceDay = source.day;
                float raw = (float)rawField.GetValue(serialized);
                if (!TryDeriveGameTime(sourceDay, raw, out float gameTime))
                    return false;
                var candidate = new LegacyOriginalSaveClock(source, serialized,
                    rawField, sourceDay, raw, gameTime);
                if (!candidate.IsStillCurrent()) return false;
                clock = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryDeriveGameTime(int day, float rawTimeOfDay,
            out float gameTime) =>
            LegacyOriginalSaveClockMath.TryDeriveGameTime(day, rawTimeOfDay,
                out gameTime);

        internal bool IsStillCurrent()
        {
            try
            {
                if (save == null || !ReferenceEquals(
                        SerializedClockField.GetValue(save), serializedClock) ||
                    save.day != day || timeOfDayField == null ||
                    timeOfDayField.FieldType != typeof(float))
                    return false;
                float currentRaw = (float)timeOfDayField.GetValue(serializedClock);
                return LegacyOriginalSaveClockMath.Matches(currentRaw, rawTimeOfDay) &&
                    TryDeriveGameTime(day, currentRaw, out float currentGameTime) &&
                    LegacyOriginalSaveClockMath.Matches(currentGameTime, GameTime);
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Passive facts captured immediately when an admitted original native
    /// decoder returns its selected GameSave. Later callback-capable permit,
    /// manifest, Steam and mapper work must keep this exact source current.
    /// </summary>
    internal sealed class LegacyOriginalLoadBaseline
    {
        internal LegacyOriginalLoadBaseline(Item playerItem, GameSave save,
            LegacyOriginalSaveClock clock, Vector3 position,
            object ownerHistorySource, Func<bool> personalSourceCurrent)
        {
            PlayerItem = playerItem ?? throw new ArgumentNullException(nameof(playerItem));
            Save = save ?? throw new ArgumentNullException(nameof(save));
            Clock = clock ?? throw new ArgumentNullException(nameof(clock));
            Position = position;
            OwnerHistorySource = ownerHistorySource ??
                throw new ArgumentNullException(nameof(ownerHistorySource));
            PersonalSourceCurrent = personalSourceCurrent ??
                throw new ArgumentNullException(nameof(personalSourceCurrent));
        }

        internal Item PlayerItem { get; }
        internal GameSave Save { get; }
        internal LegacyOriginalSaveClock Clock { get; }
        internal Vector3 Position { get; }
        internal object OwnerHistorySource { get; }
        internal Func<bool> PersonalSourceCurrent { get; }
    }

    /// <summary>
    /// Content-only result of capturing a character from one admitted original
    /// legacy read. The candidate is immutable and is never written here.
    /// </summary>
    internal sealed class LegacyOriginalLoadCapture
    {
        private readonly LegacyOriginalLoadSelection selection;
        private readonly LocalHostNativeReadClaim nativeReadClaim;
        private readonly object postDecodeSource;
        private readonly GameSave decodedSave;
        private readonly byte[] loadedDatSha256;
        private readonly byte[] encodedRecord;
        private readonly Vector3 originalPosition;
        private readonly Func<bool> originalLoadCurrent;
        private readonly JoinerProfileManager producer;
        private readonly CharacterHandleContinuation ownerContinuation;
        private readonly ulong characterSessionGeneration;

        internal LegacyOriginalLoadCapture(LegacyOriginalLoadSelection ownedSelection,
            LocalHostNativeReadClaim ownedReadClaim, object ownedPostDecodeSource,
            GameSave ownedDecodedSave, byte[] ownedLoadedDatSha256,
            CampaignCharacterOwnerHistory ownedOwnerHistory,
            LegacyNativeImportWitness ownedWitness, byte[] ownedEncodedRecord,
            Vector3 ownedOriginalPosition,
            Func<bool> ownedOriginalLoadCurrent,
            JoinerProfileManager ownedProducer,
            CharacterHandleContinuation ownedOwnerContinuation,
            ulong ownedCharacterSessionGeneration)
        {
            selection = ownedSelection ?? throw new ArgumentNullException(nameof(ownedSelection));
            nativeReadClaim = ownedReadClaim ?? throw new ArgumentNullException(nameof(ownedReadClaim));
            postDecodeSource = ownedPostDecodeSource ?? throw new ArgumentNullException(nameof(ownedPostDecodeSource));
            decodedSave = ownedDecodedSave ?? throw new ArgumentNullException(nameof(ownedDecodedSave));
            loadedDatSha256 = ownedLoadedDatSha256 == null
                ? throw new ArgumentNullException(nameof(ownedLoadedDatSha256))
                : (byte[])ownedLoadedDatSha256.Clone();
            OwnerHistory = ownedOwnerHistory ?? throw new ArgumentNullException(nameof(ownedOwnerHistory));
            Witness = ownedWitness ?? throw new ArgumentNullException(nameof(ownedWitness));
            encodedRecord = ownedEncodedRecord == null
                ? throw new ArgumentNullException(nameof(ownedEncodedRecord))
                : (byte[])ownedEncodedRecord.Clone();
            originalPosition = ownedOriginalPosition;
            originalLoadCurrent = ownedOriginalLoadCurrent ??
                throw new ArgumentNullException(nameof(ownedOriginalLoadCurrent));
            producer = ownedProducer ?? throw new ArgumentNullException(nameof(ownedProducer));
            ownerContinuation = ownedOwnerContinuation ??
                throw new ArgumentNullException(nameof(ownedOwnerContinuation));
            characterSessionGeneration = ownedCharacterSessionGeneration;
        }

        internal CampaignCharacterOwnerHistory OwnerHistory { get; }
        internal LegacyNativeImportWitness Witness { get; }
        internal ulong OwnerSteamId => OwnerHistory.OwnerSteamId;
        internal byte[] GetEncodedRecord() => (byte[])encodedRecord.Clone();
        internal byte[] GetLoadedDatSha256() => (byte[])loadedDatSha256.Clone();

        internal bool TryGetPosition(LegacyConversionClaim expectedClaim,
            out Vector3 position)
        {
            position = default(Vector3);
            if (!IsCurrentFor(expectedClaim)) return false;
            position = originalPosition;
            return true;
        }

        internal bool IsCurrentFor(LegacyConversionClaim expectedClaim)
        {
            try
            {
                return LegacyConversionClaimCodec.SameCanonicalClaim(
                    selection.Claim, expectedClaim) &&
                    ReferenceEquals(selection.NativeReadClaim, nativeReadClaim) &&
                    selection.IsCurrentCandidate(postDecodeSource, decodedSave,
                        loadedDatSha256, expectedClaim) && originalLoadCurrent() &&
                    ReferenceEquals(JoinerProfileManager.Instance, producer) &&
                    SteamIdCharacterResolver.IsPassivelyCurrent(
                        ownerContinuation.Handle, ownerContinuation,
                        characterSessionGeneration) &&
                    Witness.IsCurrent() &&
                    Witness.MatchesSource(expectedClaim, (ulong)nativeReadClaim.FileLength);
            }
            catch (Exception) { return false; }
        }
    }

    public partial class JoinerProfileManager
    {
        private static long legacyOriginalWitnessGeneration;

        /// <summary>
        /// The only route that enables original-import profile policies. Its
        /// identity is bound to the mapper's exact Item, decoded save, local
        /// owner handle and pinned native clock; the caller supplies the
        /// current claim/session/source/map predicate at every capture step.
        /// </summary>
        private sealed class LegacyOriginalLoadProfileContext
        {
            private readonly Item item;
            private readonly GameSave save;
            private readonly SteamIdCharacterHandle owner;
            private readonly CharacterHandleContinuation ownerContinuation;
            private readonly ulong characterSessionGeneration;
            private readonly JoinerProfileManager producer;
            private readonly LegacyOriginalSaveClock clock;
            private Func<bool> personalSourcePin;

            internal LegacyOriginalLoadProfileContext(Item exactItem,
                GameSave exactSave, SteamIdCharacterHandle exactOwner,
                CharacterHandleContinuation exactOwnerContinuation,
                ulong exactCharacterSessionGeneration,
                JoinerProfileManager exactProducer,
                LegacyOriginalSaveClock exactClock)
            {
                item = exactItem ?? throw new ArgumentNullException(nameof(exactItem));
                save = exactSave ?? throw new ArgumentNullException(nameof(exactSave));
                owner = exactOwner ?? throw new ArgumentNullException(nameof(exactOwner));
                ownerContinuation = exactOwnerContinuation ??
                    throw new ArgumentNullException(nameof(exactOwnerContinuation));
                characterSessionGeneration = exactCharacterSessionGeneration;
                producer = exactProducer ?? throw new ArgumentNullException(nameof(exactProducer));
                clock = exactClock ?? throw new ArgumentNullException(nameof(exactClock));
            }

            internal float OriginalGameTime => clock.GameTime;

            internal bool TryBindPersonalSourcePin(Func<bool> current)
            {
                if (current == null) return false;
                try
                {
                    if (!current() || Interlocked.CompareExchange(
                            ref personalSourcePin, current, null) != null)
                        return false;
                    return current();
                }
                catch (Exception) { return false; }
            }

            internal bool HasBoundPersonalSourcePin =>
                Volatile.Read(ref personalSourcePin) != null;

            internal bool IsStillCurrent()
            {
                if (!ReferenceEquals(JoinerProfileManager.Instance, producer) ||
                    !SteamIdCharacterResolver.IsPassivelyCurrent(owner,
                        ownerContinuation, characterSessionGeneration) ||
                    !clock.IsStillCurrent()) return false;
                Func<bool> pin = Volatile.Read(ref personalSourcePin);
                if (pin == null) return true;
                try { return pin(); }
                catch (Exception) { return false; }
            }

            internal bool Matches(Item expectedItem, GameSave expectedSave,
                SteamIdCharacterHandle expectedOwner) =>
                expectedItem != null && expectedSave != null && expectedOwner != null &&
                ReferenceEquals(item, expectedItem) && ReferenceEquals(save, expectedSave) &&
                ReferenceEquals(owner, expectedOwner) && owner.SteamId != 0UL &&
                IsStillCurrent();

            internal CharacterHandleContinuation OwnerContinuation => ownerContinuation;
            internal ulong CharacterSessionGeneration => characterSessionGeneration;
        }

        /// <summary>
        /// Freezes only the selected old-save source, immediately after its
        /// binary decoder returns. It deliberately performs no Steam lookup,
        /// profile getter, native definition lookup or ownership mapping.
        /// </summary>
        internal bool TryCaptureLegacyOriginalLoadBaseline(
            LegacyOriginalLoadSelection selection,
            LocalHostNativeReadClaim nativeReadClaim,
            byte[] exactDatBytes,
            GameSave exactDecodedSave,
            out string refusal)
        {
            refusal = "the original legacy source baseline could not be captured";
            if (!ReferenceEquals(Instance, this) || selection == null ||
                nativeReadClaim == null || exactDatBytes == null ||
                exactDecodedSave == null)
                return false;

            LegacyConversionClaim claim = selection.Claim;
            ActorOperationSessionBinding session = nativeReadClaim.Session;
            ulong owner = claim?.HostSteamId ?? 0UL;
            if (claim == null || owner == 0UL || session == null ||
                session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != owner || session.HostSteamId != owner ||
                !claim.Roster.Contains(owner) ||
                !selection.TryReserveCapture(nativeReadClaim, exactDatBytes,
                    exactDecodedSave))
            {
                selection.RefuseCapture();
                refusal = "the original legacy selection is not bound to its authenticated host";
                return false;
            }

            Item playerItem = null;
            LegacyOriginalSaveClock clock = null;
            JoinerProfile.OriginalOwnerHistorySource history = null;
            Vector3 position = default(Vector3);
            Func<bool> personalCurrent = null;
            if (!LegacySaveOwnershipMap.TryGetOriginalPlayerItem(
                    exactDecodedSave, out playerItem) ||
                !LegacyOriginalSaveClock.TryCapture(exactDecodedSave, out clock) ||
                !JoinerProfile.OriginalOwnerHistorySource.TryCapture(
                    exactDecodedSave, out history) ||
                history == null ||
                !JoinerProfile.TryCaptureLegacyOriginalPersonalSource(playerItem,
                    exactDecodedSave, history, out position, out personalCurrent))
            {
                selection.RefuseCapture();
                refusal = "the original importer-owner personal roots could not be passively pinned";
                return false;
            }

            bool BaselineCurrent() =>
                selection.IsCurrentSourceSnapshot(exactDatBytes, exactDecodedSave) &&
                ReferenceEquals(Instance, this) && clock.IsStillCurrent() &&
                LegacySaveOwnershipMap.TryGetOriginalPlayerItem(exactDecodedSave,
                    out Item currentPlayerItem) &&
                ReferenceEquals(currentPlayerItem, playerItem) &&
                personalCurrent() && history.IsStillCurrent(exactDecodedSave);
            if (!BaselineCurrent() ||
                exactDecodedSave.dungeon_seed != claim.WorldSeed ||
                exactDatBytes.LongLength != nativeReadClaim.FileLength ||
                !selection.TryBindOriginalBaseline(new LegacyOriginalLoadBaseline(
                    playerItem, exactDecodedSave, clock, position, history,
                    personalCurrent)) || !BaselineCurrent())
            {
                selection.RefuseCapture();
                refusal = "the selected original save changed while its passive baseline was captured";
                return false;
            }

            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Captures revision-one importer-owner content from the exact object
        /// admitted by LocalHostNativeReadCoordinator, before the native game
        /// completion callback can repair the save. This path is content-only;
        /// conversion admission and publication remain separately closed.
        /// </summary>
        internal bool TryCaptureLegacyOriginalLoadRecord(
            LegacyOriginalLoadSelection selection,
            LocalHostNativeReadClaim nativeReadClaim,
            byte[] exactDatBytes,
            GameSave exactDecodedSave,
            out LegacyOriginalLoadCapture capture,
            out string refusal)
        {
            capture = null;
            refusal = "the original legacy character could not be captured";
            if (!ReferenceEquals(Instance, this) || selection == null ||
                nativeReadClaim == null || exactDatBytes == null ||
                exactDecodedSave == null)
                return false;

            if (!selection.TryGetCurrentOriginalBaseline(exactDatBytes,
                    exactDecodedSave, out LegacyOriginalLoadBaseline baseline))
            {
                selection.RefuseCapture();
                refusal = "the native decoder did not install a current original-source baseline";
                return false;
            }

            LegacyConversionClaim legacyClaim = selection.Claim;
            ulong expectedOwner = legacyClaim?.HostSteamId ?? 0UL;
            ActorOperationSessionBinding session = nativeReadClaim.Session;
            // Authenticate the selected owner before reading the saved player
            // Item, its raw bag, or any character-owned root values.
            if (legacyClaim == null || expectedOwner == 0UL ||
                session == null || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != expectedOwner ||
                session.HostSteamId != expectedOwner ||
                !legacyClaim.Roster.Contains(expectedOwner))
            {
                selection.RefuseCapture();
                refusal = "the selected legacy claim is not owned by the authenticated local character";
                return false;
            }

            Item baselinePlayerItem = baseline.PlayerItem;
            LegacyOriginalSaveClock originalClock = baseline.Clock;
            JoinerProfile.OriginalOwnerHistorySource ownerHistorySource =
                baseline.OwnerHistorySource as JoinerProfile.OriginalOwnerHistorySource;
            Vector3 originalPosition = baseline.Position;
            Func<bool> originalPersonalSourceCurrent = baseline.PersonalSourceCurrent;
            if (ownerHistorySource == null)
            {
                selection.RefuseCapture();
                refusal = "the original importer-owner source baseline no longer matches its decoded root";
                return false;
            }

            bool PassiveOriginalBaselineCurrent() =>
                selection.IsCurrentSourceSnapshot(exactDatBytes, exactDecodedSave) &&
                ReferenceEquals(Instance, this) && originalClock.IsStillCurrent() &&
                LegacySaveOwnershipMap.TryGetOriginalPlayerItem(exactDecodedSave,
                    out Item currentPlayerItem) &&
                ReferenceEquals(currentPlayerItem, baselinePlayerItem) &&
                originalPersonalSourceCurrent() &&
                ownerHistorySource.IsStillCurrent(exactDecodedSave);
            if (!PassiveOriginalBaselineCurrent())
            {
                selection.RefuseCapture();
                refusal = "the original character changed while its passive baseline was installed";
                return false;
            }

            // Native account validation can call platform code. A mutation in
            // that first callback must invalidate the baseline rather than
            // becoming the value captured for the importer.
            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle ownerHandle, out _) ||
                ownerHandle == null || ownerHandle.SteamId != expectedOwner ||
                !PassiveOriginalBaselineCurrent() ||
                !SteamIdCharacterResolver.TryCapture(ownerHandle,
                    out CharacterHandleContinuation ownerContinuation, out _) ||
                ownerContinuation == null ||
                !SteamIdCharacterResolver.IsPassivelyCurrent(ownerHandle,
                    ownerContinuation, ownerContinuation.SessionGeneration) ||
                !PassiveOriginalBaselineCurrent())
            {
                selection.RefuseCapture();
                refusal = "the selected legacy claim is not owned by the current local character admission";
                return false;
            }

            if (!selection.TryBeginCapture(nativeReadClaim, exactDatBytes,
                    exactDecodedSave, out object postDecodeSource, out refusal) ||
                !PassiveOriginalBaselineCurrent())
            {
                selection.RefuseCapture();
                if (string.IsNullOrEmpty(refusal))
                    refusal = "the original source changed while its native read was admitted";
                return false;
            }

            bool SourceCurrent() => selection.IsCurrentCapture(
                nativeReadClaim, postDecodeSource, exactDatBytes, exactDecodedSave);
            bool PassiveOriginalAdmissionCurrent() => SourceCurrent() &&
                PassiveOriginalBaselineCurrent() &&
                SteamIdCharacterResolver.IsPassivelyCurrent(ownerHandle,
                    ownerContinuation, ownerContinuation.SessionGeneration);
            if (!PassiveOriginalAdmissionCurrent() ||
                exactDecodedSave.dungeon_seed != legacyClaim.WorldSeed ||
                exactDatBytes.LongLength != nativeReadClaim.FileLength ||
                !originalClock.IsStillCurrent())
            {
                selection.RefuseCapture();
                refusal = "the selected legacy claim no longer names the original host load";
                return false;
            }

            if (!selection.TryGetReservedDatDigest(out byte[] loadedDigest) ||
                loadedDigest == null)
            {
                selection.RefuseCapture();
                refusal = "the original legacy source digest could not be read";
                return false;
            }
            if (!LegacyConversionRecordBytes.SameBytes(
                    loadedDigest, legacyClaim.GetDatSha256()) ||
                !PassiveOriginalAdmissionCurrent())
            {
                selection.RefuseCapture();
                refusal = "the selected legacy claim does not match the decoded source bytes";
                return false;
            }

            NativeSaveBinaryPreflight.Profile profile = null;
            string profileError = null;
            int headerVersion;
            IReadOnlyList<KeyValuePair<string, byte[]>> physicalRootMembers;
            if (!NativeSaveIngressProfile.TryGetBinaryProfile(
                    out profile, out profileError) || profile == null ||
                !NativeSaveBinaryPreflight.TryReadVerifiedHeaderVersionAndRootMemberDigests(
                    exactDatBytes, profile, out headerVersion,
                    out physicalRootMembers, out _) || headerVersion != 1 ||
                physicalRootMembers == null || physicalRootMembers.Count == 0 ||
                !PassiveOriginalAdmissionCurrent())
            {
                selection.RefuseCapture();
                refusal = "the original legacy bytes have no supported complete native frame";
                return false;
            }

            var physicalNames = new string[physicalRootMembers.Count];
            var witnessMembers = new List<LegacyNativeImportRootMember>(
                physicalRootMembers.Count);
            for (int index = 0; index < physicalRootMembers.Count; index++)
            {
                KeyValuePair<string, byte[]> member = physicalRootMembers[index];
                if (string.IsNullOrEmpty(member.Key) || member.Value == null ||
                    member.Value.Length != 32)
                {
                    selection.RefuseCapture();
                    refusal = "the original legacy root frame is incomplete";
                    return false;
                }
                physicalNames[index] = member.Key;
                witnessMembers.Add(new LegacyNativeImportRootMember(
                    member.Key, member.Value));
            }

            LegacySaveOwnershipMap ownershipMap = null;
            LegacyOriginalLoadProfileContext originalImportContext = null;
            bool PassiveOriginalImportCurrent() => SourceCurrent() &&
                originalClock.IsStillCurrent() &&
                ReferenceEquals(Instance, this) &&
                SteamIdCharacterResolver.IsPassivelyCurrent(ownerHandle,
                    ownerContinuation, ownerContinuation.SessionGeneration) &&
                originalPersonalSourceCurrent() &&
                ownerHistorySource.IsStillCurrent(exactDecodedSave) &&
                (originalImportContext == null ||
                 originalImportContext.IsStillCurrent());
            bool Current() => PassiveOriginalImportCurrent() &&
                (ownershipMap == null || ownershipMap.IsStillCurrent(false));
            if (!LegacySaveOwnershipMapper.TryMap(exactDecodedSave,
                    physicalNames, PassiveOriginalAdmissionCurrent, out ownershipMap,
                    out LegacySaveOwnershipRefusal mapRefusal, out _) ||
                ownershipMap == null || !ownershipMap.IsProven ||
                ownershipMap.ResidualFields != 0 ||
                !HasRequiredOriginalCharacterOwnership(ownershipMap) ||
                !Current())
            {
                selection.RefuseCapture();
                refusal = "the exact original save has no current complete importer-owner map (" +
                    mapRefusal + ")";
                return false;
            }

            Item originalPlayerItem = ownershipMap.OriginalPlayerItem;
            if (originalPlayerItem == null ||
                !ReferenceEquals(originalPlayerItem, baselinePlayerItem) || !Current())
            {
                selection.RefuseCapture();
                refusal = "the mapped original player Item is unavailable";
                return false;
            }

            if (!IsFinite(originalPosition.x) || !IsFinite(originalPosition.y) ||
                !IsFinite(originalPosition.z) ||
                !LegacySaveOwnershipFieldIsPersonal(ownershipMap,
                    LegacySaveEntryKind.Member, "player_position") ||
                !Current())
            {
                selection.RefuseCapture();
                refusal = "the original host position is missing or changed";
                return false;
            }

            if (!PerkBonusProjection.TryCaptureCompleteMembership(
                    exactDecodedSave,
                    out PerkBonusProjection.CampaignPerkMembershipCapture perks,
                    out _) || !Current())
            {
                selection.RefuseCapture();
                refusal = "the original save's mixed-stat campaign inputs are unavailable";
                return false;
            }
            string sourceHash = LegacyConversionClaimKey.ToHex(loadedDigest);
            if (!CampaignBodyCapacitySource.TryCreateNativeSaveImport(
                    sourceHash, legacyClaim.WorldSeed,
                    out CampaignBodyCapacitySource bodySource) ||
                ownershipMap.BodyEvidence == null ||
                ownershipMap.BodyEvidence.Status != LegacyBodyEvidenceStatus.Consistent)
            {
                selection.RefuseCapture();
                refusal = "the original save's body capacity has no admitted source";
                return false;
            }
            CampaignBodyCapacityComponent bodyCapacity;
            try
            {
                bodyCapacity = new CampaignBodyCapacityComponent(
                    ownershipMap.BodyEvidence.DesignedValue, bodySource);
            }
            catch (Exception)
            {
                selection.RefuseCapture();
                refusal = "the original save's body capacity was refused";
                return false;
            }
            if (!CampaignMixedStatValues.TryCreate(perks, bodyCapacity,
                    out CampaignMixedStatValues campaignValues, out _) ||
                !Current())
            {
                selection.RefuseCapture();
                refusal = "the original save's mixed-stat projection is unavailable";
                return false;
            }

            originalImportContext = new LegacyOriginalLoadProfileContext(
                originalPlayerItem, exactDecodedSave, ownerHandle,
                ownerContinuation, ownerContinuation.SessionGeneration, this,
                originalClock);
            if (!originalImportContext.TryBindPersonalSourcePin(
                    originalPersonalSourceCurrent) || !Current())
            {
                selection.RefuseCapture();
                refusal = "the original character admission or personal baseline changed";
                return false;
            }
            var profileCapture = new JoinerProfile();
            if (!profileCapture.CaptureLegacyOriginalPlayerState(
                    originalPlayerItem, exactDecodedSave, originalPosition,
                    ownerHandle, originalImportContext, ownerHistorySource,
                    campaignValues,
                    PersonalMixedStatResiduals.CreateZero(), Current) ||
                !Current())
            {
                selection.RefuseCapture();
                refusal = "the original importer-owner character content was refused";
                return false;
            }

            if (!LegacyNativeImportFieldOwnership.TryCreate(
                    ownershipMap.CampaignFields, ownershipMap.PersonalFields,
                    ownershipMap.ResidualFields, ownershipMap.GetDigest(),
                    out LegacyNativeImportFieldOwnership fieldOwnership, out _) ||
                fieldOwnership == null)
            {
                selection.RefuseCapture();
                refusal = "the original owner map could not be framed";
                return false;
            }
            var ownershipProof = new LegacyNativeImportOwnershipProof(
                ownershipMap.IsProven, fieldOwnership, physicalNames,
                () => PassiveOriginalImportCurrent() &&
                    ownershipMap.IsStillCurrent(false));
            ulong witnessGeneration = unchecked((ulong)Interlocked.Increment(
                ref legacyOriginalWitnessGeneration));
            LegacyNativeImportWitness witness = null;
            LegacyNativeImportWitnessFailure witnessFailure = default;
            if (witnessGeneration == 0UL ||
                !LegacyNativeImportWitnessBuilder.TryBuild(
                    legacyClaim, exactDatBytes, expectedOwner,
                    legacyClaim.WorldSeed, (ushort)headerVersion,
                    witnessMembers, ownershipProof, Current, witnessGeneration,
                    out witness, out witnessFailure, out _) ||
                witness == null || !witness.IsRequiredCurrentEvidence ||
                !witness.IsCurrent() || !Current())
            {
                selection.RefuseCapture();
                refusal = "the original native ownership witness was refused (" +
                    witnessFailure + ")";
                return false;
            }

            if (!CampaignCharacterOwnerHistory.TryCreateForAdmittedImport(
                    legacyClaim, witness, expectedOwner,
                    ownerHistorySource.CompletedIds,
                    ownerHistorySource.CompletionCounters,
                    ownerHistorySource.CompletedFullyIds,
                    ownerHistorySource.MaxVersion,
                    out CampaignCharacterOwnerHistory ownerHistory,
                    out CampaignCharacterOwnerHistoryFailure historyFailure) ||
                ownerHistory == null || !ownerHistorySource.IsStillCurrent(exactDecodedSave) ||
                !Current())
            {
                selection.RefuseCapture();
                refusal = "the original owner history was refused (" + historyFailure + ")";
                return false;
            }

            if (!profileCapture.TryCaptureCheckpointCharacterBody(ownerHandle,
                    1UL, Current,
                    out CampaignCharacterProfileBodyCapture bodyCapture,
                    out CampaignCharacterRecordFailure bodyFailure) ||
                bodyCapture == null || !Current())
            {
                selection.RefuseCapture();
                refusal = "the original importer-owner body was refused (" +
                    bodyFailure + ")";
                return false;
            }
            if (!CampaignCharacterArtifactProjectionSection.CreateEmpty(
                    expectedOwner, 1UL, bodyCapture.GetProfileBodyDigest(),
                    out CampaignCharacterArtifactProjectionSection artifacts, out _) ||
                artifacts == null || !Current())
            {
                selection.RefuseCapture();
                refusal = "the original revision-one record could not be framed";
                return false;
            }

            if (!profileCapture.TrySerializeCheckpointCharacterCapsule(
                    ownerHandle, bodyCapture, Current,
                    CampaignCharacterCapsuleGrantReceipts.CreateEmpty(expectedOwner, 1UL),
                    artifacts, ownerHistory, out byte[] capsule,
                    out CampaignCharacterRecordFailure encodeFailure) ||
                capsule == null || capsule.Length == 0 || !Current() ||
                !ownerHistorySource.IsStillCurrent(exactDecodedSave))
            {
                selection.RefuseCapture();
                refusal = "the original revision-one record was refused (" +
                    encodeFailure + ")";
                return false;
            }

            capture = new LegacyOriginalLoadCapture(selection, nativeReadClaim,
                postDecodeSource, exactDecodedSave, loadedDigest, ownerHistory,
                witness, capsule, originalPosition, Current, this, ownerContinuation,
                ownerContinuation.SessionGeneration);
            if (!capture.IsCurrentFor(legacyClaim) || !Current() ||
                !selection.CompleteCapture(capture))
            {
                capture = null;
                selection.RefuseCapture();
                refusal = "the original revision-one content lost its selected source";
                return false;
            }

            refusal = string.Empty;
            return true;
        }

        private static bool HasRequiredOriginalCharacterOwnership(
            LegacySaveOwnershipMap map)
        {
            return map != null &&
                LegacySaveOwnershipFieldIsPersonal(map,
                    LegacySaveEntryKind.Member, "_inventory") &&
                LegacySaveOwnershipFieldIsPersonal(map,
                    LegacySaveEntryKind.Member, "achievements") &&
                LegacySaveOwnershipFieldIsPersonal(map,
                    LegacySaveEntryKind.Member, "max_version") &&
                LegacySaveOwnershipFieldIsPersonal(map,
                    LegacySaveEntryKind.Member, "max_hp") &&
                LegacySaveOwnershipFieldIsPersonal(map,
                    LegacySaveEntryKind.Member, "max_energy") &&
                LegacySaveOwnershipFieldIsPersonal(map,
                    LegacySaveEntryKind.Member, "max_sanity") &&
                LegacySaveOwnershipFieldIsPersonal(map,
                    LegacySaveEntryKind.Member, "equipped_items") &&
                LegacySaveOwnershipFieldIsPersonal(map,
                    LegacySaveEntryKind.Member, "buffs") &&
                LegacySaveOwnershipFieldIsPersonal(map,
                    LegacySaveEntryKind.Member, "player_position");
        }

        private static bool LegacySaveOwnershipFieldIsPersonal(
            LegacySaveOwnershipMap map, LegacySaveEntryKind kind, string name)
        {
            IReadOnlyList<LegacySaveOwnershipEntry> entries = map?.Entries;
            if (entries == null || string.IsNullOrEmpty(name)) return false;
            for (int index = 0; index < entries.Count; index++)
            {
                LegacySaveOwnershipEntry entry = entries[index];
                if (entry != null && entry.Kind == kind &&
                    string.Equals(entry.Name, name, StringComparison.Ordinal))
                    return entry.Class == LegacySaveFieldClass.Personal;
            }
            return false;
        }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private sealed partial class JoinerProfile
        {
            internal sealed class OriginalOwnerHistorySource
            {
                private static readonly BindingFlags HiddenInstance =
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                private static readonly FieldInfo CompletedField =
                    typeof(AchievementsSystem).GetField("_completed", HiddenInstance);
                private static readonly FieldInfo CompletionCountersField =
                    typeof(AchievementsSystem).GetField("_completed_n", HiddenInstance);
                private static readonly FieldInfo CompletedFullyField =
                    typeof(AchievementsSystem).GetField("_completed_fully", HiddenInstance);

                private readonly AchievementsSystem achievements;
                private readonly List<string> completedRoot;
                private readonly List<int> completionCountersRoot;
                private readonly List<string> completedFullyRoot;
                private readonly int[] completionCounters;
                private readonly float maxVersion;

                private OriginalOwnerHistorySource(AchievementsSystem source,
                    List<string> completed, List<int> counters,
                    List<string> completedFully, string[] completedIds,
                    int[] completionValues, string[] completedFullyIds,
                    float exactMaxVersion)
                {
                    achievements = source;
                    completedRoot = completed;
                    completionCountersRoot = counters;
                    completedFullyRoot = completedFully;
                    CompletedIds = completedIds;
                    completionCounters = completionValues;
                    CompletionCounters = (int[])completionValues.Clone();
                    CompletedFullyIds = completedFullyIds;
                    maxVersion = exactMaxVersion;
                }

                internal string[] CompletedIds { get; }
                internal int[] CompletionCounters { get; }
                internal string[] CompletedFullyIds { get; }
                internal float MaxVersion => maxVersion;

                internal static bool TryCapture(GameSave save,
                    out OriginalOwnerHistorySource snapshot)
                {
                    snapshot = null;
                    if (save == null || save.achievements == null ||
                        CompletedField?.FieldType != typeof(List<string>) ||
                        CompletionCountersField?.FieldType != typeof(List<int>) ||
                        CompletedFullyField?.FieldType != typeof(List<string>))
                        return false;
                    try
                    {
                        AchievementsSystem achievements = save.achievements;
                        List<string> completed = CompletedField.GetValue(achievements) as List<string>;
                        List<int> counters = CompletionCountersField.GetValue(achievements) as List<int>;
                        List<string> completedFully = CompletedFullyField.GetValue(achievements) as List<string>;
                        if (completed == null || counters == null || completedFully == null ||
                            completed.Count > 4096 || counters.Count > 4096 ||
                            completedFully.Count > 4096 ||
                            completed.Count != counters.Count)
                            return false;
                        string[] ids = completed.ToArray();
                        int[] counts = counters.ToArray();
                        string[] fully = completedFully.ToArray();
                        float maxVersion = save.max_version;
                        var candidate = new OriginalOwnerHistorySource(
                            achievements, completed, counters, completedFully,
                            ids, counts, fully, maxVersion);
                        if (!candidate.IsStillCurrent(save)) return false;
                        snapshot = candidate;
                        return true;
                    }
                    catch (Exception) { return false; }
                }

                internal bool IsStillCurrent(GameSave save)
                {
                    try
                    {
                        return save != null && ReferenceEquals(save.achievements, achievements) &&
                            ReferenceEquals(CompletedField.GetValue(achievements), completedRoot) &&
                            ReferenceEquals(CompletionCountersField.GetValue(achievements), completionCountersRoot) &&
                            ReferenceEquals(CompletedFullyField.GetValue(achievements), completedFullyRoot) &&
                            SameStrings(completedRoot, CompletedIds) &&
                            SameInts(completionCountersRoot, completionCounters) &&
                            SameStrings(completedFullyRoot, CompletedFullyIds) &&
                            SameFloatBits(save.max_version, maxVersion);
                    }
                    catch (Exception) { return false; }
                }

                private static bool SameStrings(IList<string> current, string[] expected)
                {
                    if (current == null || expected == null || current.Count != expected.Length)
                        return false;
                    for (int index = 0; index < expected.Length; index++)
                        if (!string.Equals(current[index], expected[index], StringComparison.Ordinal))
                            return false;
                    return true;
                }

                private static bool SameInts(IList<int> current, int[] expected)
                {
                    if (current == null || expected == null || current.Count != expected.Length)
                        return false;
                    for (int index = 0; index < expected.Length; index++)
                        if (current[index] != expected[index]) return false;
                    return true;
                }
            }

            private sealed class OriginalPersonalSourcePin
            {
                private readonly Item item;
                private readonly GameSave save;
                private readonly List<Item> inventory;
                private readonly List<Item> toolbelt;
                private readonly Item[] inventoryRows;
                private readonly Item[] toolbeltRows;
                private readonly string[] toolbarRoot;
                private readonly NativeArtifactItemLocator.ItemContentPinSet itemContent =
                    new NativeArtifactItemLocator.ItemContentPinSet();
                private readonly string[] toolbar;
            private readonly List<PlayerBuff> buffs;
            private readonly PlayerBuff[] buffRows;
            private readonly string[] buffIds;
            private readonly float[] buffEndTimes;
            private readonly float[] buffTickTimes;
                private readonly int maximumHealth;
                private readonly int maximumEnergy;
                private readonly int maximumSanity;
                private readonly Vector3 position;
                private readonly OriginalOwnerHistorySource ownerHistory;

                private OriginalPersonalSourcePin(Item sourceItem, GameSave sourceSave,
                    List<Item> sourceInventory, List<Item> sourceToolbelt,
                    Item[] inventorySnapshot, Item[] toolbeltSnapshot,
                    string[] sourceToolbar, string[] toolbarSnapshot,
                    List<PlayerBuff> sourceBuffs, PlayerBuff[] sourceBuffRows,
                    string[] sourceBuffIds, float[] sourceBuffEndTimes,
                    float[] sourceBuffTickTimes,
                    int maxHealth, int maxEnergy,
                    int maxSanity, Vector3 exactPosition,
                    OriginalOwnerHistorySource history)
                {
                    item = sourceItem;
                    save = sourceSave;
                    inventory = sourceInventory;
                    toolbelt = sourceToolbelt;
                    inventoryRows = inventorySnapshot;
                    toolbeltRows = toolbeltSnapshot;
                    toolbarRoot = sourceToolbar;
                    toolbar = toolbarSnapshot;
                    buffs = sourceBuffs;
                    buffRows = sourceBuffRows;
                    buffIds = sourceBuffIds;
                    buffEndTimes = sourceBuffEndTimes;
                    buffTickTimes = sourceBuffTickTimes;
                    maximumHealth = maxHealth;
                    maximumEnergy = maxEnergy;
                    maximumSanity = maxSanity;
                    position = exactPosition;
                    ownerHistory = history;
                }

                internal Vector3 Position => position;

                internal static bool TryCapture(Item sourceItem, GameSave sourceSave,
                    OriginalOwnerHistorySource history,
                    out OriginalPersonalSourcePin pin)
                {
                    pin = null;
                    if (sourceItem == null || sourceSave == null || history == null ||
                        !NativeItemStateBoundary.EnsureCoverage(
                            ItemOwnershipContext.SteamIdCharacterState,
                            sourceItem.GetType(), sourceItem.GetParams()?.GetType(), out _))
                        return false;
                    try
                    {
                        List<Item> inventory = sourceItem.inventory;
                        List<Item> toolbelt = sourceItem.secondary_inventory;
                        if (inventory == null || toolbelt == null ||
                            inventory.Count > MaxProfileItems || toolbelt.Count > MaxProfileItems)
                            return false;
                        Item[] inventoryRows = inventory.ToArray();
                        Item[] toolbeltRows = toolbelt.ToArray();
                        string[] toolbarRoot = sourceSave.equipped_items;
                        string[] toolbar = toolbarRoot == null
                            ? null : (string[])toolbarRoot.Clone();
                        List<PlayerBuff> buffs = sourceSave.buffs;
                        if (toolbarRoot == null || buffs == null ||
                            buffs.Count > 64 ||
                            !NativeArtifactItemLocator.ItemContentPin.TryCapture(
                                sourceItem, false,
                                out NativeArtifactItemLocator.ItemContentPin rootPin))
                            return false;
                        PlayerBuff[] buffRows = buffs.ToArray();
                        var buffIds = new string[buffRows.Length];
                        var buffEnds = new float[buffRows.Length];
                        var buffTicks = new float[buffRows.Length];
                        for (int index = 0; index < buffRows.Length; index++)
                        {
                            PlayerBuff buff = buffRows[index];
                            if (buff == null || !PersonalBuffState.TryReadTickTime(
                                    buff, out float tickTime)) return false;
                            buffIds[index] = buff.buff_id;
                            buffEnds[index] = buff.end_time;
                            buffTicks[index] = tickTime;
                        }
                        var candidate = new OriginalPersonalSourcePin(sourceItem,
                            sourceSave, inventory, toolbelt, inventoryRows,
                            toolbeltRows, toolbarRoot, toolbar, buffs, buffRows,
                            buffIds, buffEnds, buffTicks, sourceSave.max_hp,
                            sourceSave.max_energy, sourceSave.max_sanity,
                            sourceSave.player_position, history);
                        if (!candidate.itemContent.TryAdd(rootPin)) return false;
                        if (!candidate.IsStillCurrent()) return false;
                        pin = candidate;
                        return true;
                    }
                    catch (Exception) { return false; }
                }

                internal bool IsStillCurrent() =>
                    ReferenceEquals(item.inventory, inventory) &&
                    ReferenceEquals(item.secondary_inventory, toolbelt) &&
                    SameItems(inventory, inventoryRows) &&
                    SameItems(toolbelt, toolbeltRows) && itemContent.IsStillCurrent() &&
                    ReferenceEquals(save.equipped_items, toolbarRoot) &&
                    SameStrings(toolbarRoot, toolbar) &&
                    ReferenceEquals(save.buffs, buffs) && SameBuffs() &&
                    save.max_hp == maximumHealth && save.max_energy == maximumEnergy &&
                    save.max_sanity == maximumSanity &&
                    SameFloatBits(save.player_position.x, position.x) &&
                    SameFloatBits(save.player_position.y, position.y) &&
                    SameFloatBits(save.player_position.z, position.z) &&
                    ownerHistory.IsStillCurrent(save);

                private bool SameBuffs()
                {
                    if (buffs == null || buffRows == null || buffIds == null ||
                        buffEndTimes == null || buffTickTimes == null ||
                        buffs.Count != buffRows.Length || buffRows.Length != buffIds.Length ||
                        buffRows.Length != buffEndTimes.Length ||
                        buffRows.Length != buffTickTimes.Length) return false;
                    for (int index = 0; index < buffRows.Length; index++)
                    {
                        PlayerBuff current = buffs[index];
                        if (!ReferenceEquals(current, buffRows[index]) || current == null ||
                            !string.Equals(current.buff_id, buffIds[index], StringComparison.Ordinal) ||
                            !SameFloatBits(current.end_time, buffEndTimes[index]) ||
                            !PersonalBuffState.TryReadTickTime(current, out float tickTime) ||
                            !SameFloatBits(tickTime, buffTickTimes[index])) return false;
                    }
                    return true;
                }

                private static bool SameItems(IList<Item> current, Item[] expected)
                {
                    if (current == null || expected == null || current.Count != expected.Length)
                        return false;
                    for (int index = 0; index < expected.Length; index++)
                        if (!ReferenceEquals(current[index], expected[index])) return false;
                    return true;
                }

                private static bool SameStrings(IList<string> current, string[] expected)
                {
                    if (current == null || expected == null || current.Count != expected.Length)
                        return false;
                    for (int index = 0; index < expected.Length; index++)
                        if (!string.Equals(current[index] ?? string.Empty,
                                expected[index] ?? string.Empty, StringComparison.Ordinal))
                            return false;
                    return true;
                }
            }

            internal static bool TryCaptureLegacyOriginalPersonalSource(
                Item sourceItem, GameSave sourceSave,
                OriginalOwnerHistorySource history, out Vector3 position,
                out Func<bool> current)
            {
                position = default(Vector3);
                current = null;
                if (!OriginalPersonalSourcePin.TryCapture(sourceItem, sourceSave,
                        history, out OriginalPersonalSourcePin pin) || pin == null ||
                    !pin.IsStillCurrent()) return false;
                Func<bool> pinnedCurrent = pin.IsStillCurrent;
                position = pin.Position;
                current = pinnedCurrent;
                if (pinnedCurrent()) return true;
                current = null;
                return false;
            }

            internal bool CaptureLegacyOriginalPlayerState(Item originalItem,
                GameSave originalSave, Vector3 originalPosition,
                SteamIdCharacterHandle ownerHandle,
                LegacyOriginalLoadProfileContext originalImportContext,
                OriginalOwnerHistorySource history,
                CampaignMixedStatValues campaignValues,
                PersonalMixedStatResiduals ownerResiduals,
                Func<bool> canCapture)
            {
                if (ownerHandle == null || ownerHandle.SteamId == 0UL ||
                    originalImportContext == null ||
                    !originalImportContext.Matches(originalItem, originalSave, ownerHandle) ||
                    !originalImportContext.HasBoundPersonalSourcePin ||
                    canCapture == null || !canCapture() || history == null ||
                    !history.IsStillCurrent(originalSave))
                    return false;

                bool Current() => canCapture() &&
                    originalImportContext.Matches(originalItem, originalSave, ownerHandle) &&
                    history.IsStillCurrent(originalSave);
                bool captured = CaptureFromPlayerState(
                    originalItem, originalSave, originalPosition, null,
                    ownerHandle, useLocalAppearanceDefault: false,
                    canCapture: Current,
                    captureCampaignValues: campaignValues,
                    expectedOwnerResiduals: ownerResiduals,
                    mixedStatBinding: null,
                    originalImportContext: originalImportContext);
                return captured && Current();
            }
        }
    }
}
