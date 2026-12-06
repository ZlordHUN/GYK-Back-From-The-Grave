using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the FishingSync frame (opcode 96): the exact
    /// rules, the sub-types each is written for and the route of every sub-type. The
    /// host writes sub-types 0 and 1, a member writes 3 and nothing writes 2, which
    /// every receiver refuses; the route table equals FishingSyncAdmission.RouteOf and
    /// the manifest tests compare the two.
    /// </summary>
    internal static class FishingSyncWireVocabulary
    {
        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.FishingSyncFramePayloadId, StateFieldAnchor.FishingSyncWireField, "SubType == {}",
            // The sub-type values, in order, and who may author each.
            new[] { "0", "1", "2", "3" },
            new[] { "HostToClient", "HostToClient", "Refused", "MemberToHost" },
            new[] { "host-authored", "host-authored", "refused", "host-validated" },
            null,
            new[] { "MemberToHost" }, new[] { "HostToClient" },
            new[]
            {
                new LaneField("Version", 'F'),
                new LaneField("SubType", 'F'),
                new LaneField("Sequence", 'F', "0", "1", "3"),
                new LaneField("FishCaught.FishId", 'F', "0"),
                new LaneField("FishCaught.FishClearName", 'F', "0"),
                new LaneField("FishCaught.FilletCraftId", 'F', "0"),
                new LaneField("FishDiscovery.KnownCount", 'F', "1"),
                new LaneField("FishDiscovery.KnownFishes", 'H', "1"),
                new LaneField("FishDiscovery.ClearCount", 'F', "1"),
                new LaneField("FishDiscovery.KnownFishesClear", 'H', "1"),
                new LaneField("FishReport.FishId", 'P', "3"),
                new LaneField("FishReport.FishClearName", 'P', "3"),
                new LaneField("FishReport.FilletCraftId", 'F', "3")
            },
            // method-local pins: file, method marker, token
            new[]
            {
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void OnFishingSyncReceived(", "TryReadPayloadWithSubtype(payload, PayloadVersion, (reader, subType) =>" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void OnFishingSyncReceived(", "FishingSyncAdmission.Judge(subType, IsHost, sender.RemotePlayer, sender.AdmittedPeer, sender.BoundHost);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void OnFishingSyncReceived(", "if (verdict != FishingFrameVerdict.Admit) { NoteRefusedFrame(verdict, subType, senderID); return; }" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void OnFishingSyncReceived(", "case SubFishCaught: HandleFishCaught(reader, senderID, subType, context); break;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void OnFishingSyncReceived(", "case SubFishDiscoverySync: HandleFishDiscoverySync(reader, senderID, subType, context); break;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void OnFishingSyncReceived(", "case SubFishDiscoveryReport: HandleFishDiscoveryReport(reader, senderID, subType, context); break;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static FishingFrameVerdict Judge(", "if (localIsHost) return FishingFrameVerdict.RefuseHostAuthoredAtHost;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static FishingFrameVerdict Judge(", "if (!localIsHost) return FishingFrameVerdict.RefuseReportAtMember;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static FishingFrameVerdict Judge(", "if (!senderIsRemotePlayer || !senderIsAdmittedPeer) return FishingFrameVerdict.RefuseSenderNotAdmitted;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static FishingFrameVerdict Judge(", "return senderIsBoundHost ? FishingFrameVerdict.Admit : FishingFrameVerdict.RefuseSenderNotBoundHost;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static FishingFrameVerdict Judge(", "return senderIsBoundHost ? FishingFrameVerdict.RefuseReportFromHost : FishingFrameVerdict.Admit;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static FishingFrameVerdict Judge(", "case SubLastBaitSync: return FishingFrameVerdict.RefuseDeadSubType;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private static FishingSenderFacts ReadSenderFacts(", "SteamP2PManager.IsExactCurrentLobbyOwner(sender)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private static FishingSenderFacts ReadSenderFacts(", "transport.GetCurrentAdmittedRemotePeers()" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private static FishingSenderFacts ReadSenderFacts(", "online.IsRemotePlayer(sender)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "IsReceiveContextCurrent(context, senderID, subType, true)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "if (!IsAtEndOfFrame(reader))" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "object acceptance = CaptureSequenceAcceptance(sequence, senderID);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "if (!CommitReceiveSequence(acceptance, context, senderID, subType, true)) return;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "if (knownCount > MaxFishEntries)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "if (clearCount > MaxFishEntries)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "FishDiscoveryRules.IsRealDiscovery(fish, catalog)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "FishDiscoveryRules.IsRealSpecies(fish, catalog)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "if (!save.known_fishes.Contains(fish)) save.known_fishes.Add(fish);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "if (!save.known_fishes_clear.Contains(fish)) save.known_fishes_clear.Add(fish);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "HealLostReports(known, clear, catalog);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "protected override void SendScheduledSnapshot(bool force)", "if (IsHost)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "protected override void SendScheduledSnapshot(bool force)", "base.SendScheduledSnapshot(force);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "protected override void SendScheduledSnapshot(bool force)", "TryHealPendingReports();" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "protected override void SendScheduledSnapshot(bool force)", "RecordPeriodicSnapshotAttempt();" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "protected override void SendScheduledSnapshot(bool force)", "ForceNextSend = false;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HealLostReports(", "if (IsHost || !IsOnline || !IsSyncEnabled) return;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HealLostReports(", "BindHealingSequenceOperation(CaptureSyncSequenceOperation())" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HealLostReports(", "if (known.Length >= MaxFishEntries || clear.Length >= MaxFishEntries) return;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HealLostReports(", "lastHostKnownSnapshot = (string[])known.Clone();" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HealLostReports(", "lastHostClearSnapshot = (string[])clear.Clone();" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HealLostReports(", "TryHealPendingReports();" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "if (IsHost || !IsOnline || !IsSyncEnabled) return;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "if (healingSequenceOperation == null ||" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "!IsSyncSequenceOperationCurrent(healingSequenceOperation)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "ResetLostReportRecovery();" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "catalog == null || !catalog.IsReady" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "if (lastHostKnownSnapshot != null && lastHostClearSnapshot != null)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "FishReportHealing.Missing(" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "healing.Keep(missing);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "pendingFishReports.AddRange(missing);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "said < FishReportHealing.PerSnapshot" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "if (!healing.CanReport(entry.Key, now)) continue;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "if (!SendFishDiscoveryReport(entry.FishId, entry.ClearName)) break;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "healing.Commit(entry.Key, now);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void RememberPendingFishReport(", "if (pendingFishReports.Count < FishReportHealing.MaxTracked)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private bool BindHealingSequenceOperation(", "if (operation == null || !IsSyncSequenceOperationCurrent(operation)) return false;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private bool BindHealingSequenceOperation(", "healingSequenceOperation = operation;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void ResetLostReportRecovery(", "pendingFishReports.Clear();" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void ResetLostReportRecovery(", "lastHostKnownSnapshot = null;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void ResetLostReportRecovery(", "healingSequenceOperation = null;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static List<FishReportEntry> Missing(", "FishDiscoveryRules.IsRealDiscovery(entry, catalog)" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static List<FishReportEntry> Missing(", "FishDiscoveryRules.IsRealSpecies(species, catalog)" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal bool CanReport(", "if (window.Count >= PerMinute) return false;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal bool CanReport(", "return tracked.Attempts < MaxAttemptsPerEntry && now >= tracked.NextAllowed;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "IsReceiveContextCurrent(context, senderID, subType, true)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "if (!IsAtEndOfFrame(reader))" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "object acceptance = CaptureSequenceAcceptance(sequence, senderID);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "FishDiscoveryRules.JudgeReport(fishId, fishClearName, filletCraftId, CatalogSource());" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "if (!CommitReceiveSequence(acceptance, context, senderID, subType, true)) return;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "if (verdict != FishReportVerdict.Admit) { NoteRefusedReport(verdict, senderID); return; }" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "if (!string.IsNullOrEmpty(fishId) && !save.known_fishes.Contains(fishId)) { save.known_fishes.Add(fishId); added++; }" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "if (!string.IsNullOrEmpty(species) && !save.known_fishes_clear.Contains(species)) { save.known_fishes_clear.Add(species); added++; }" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "MarkDirty();" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishCaught(", "if (!IsAtEndOfFrame(reader))" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishCaught(", "object acceptance = CaptureSequenceAcceptance(sequence, senderID);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishCaught(", "if (!CommitReceiveSequence(acceptance, context, senderID, subType, false)) return;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static FishReportVerdict JudgeReport(", "if (catalog == null || !catalog.IsReady) return FishReportVerdict.RefuseNoCatalog;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static FishReportVerdict JudgeReport(", "if (!IsRealDiscovery(discovery, catalog)) return FishReportVerdict.RefuseNotKnownFish;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static FishReportVerdict JudgeReport(", "return IsRealSpecies(species, catalog) ? FishReportVerdict.Admit : FishReportVerdict.RefuseNotFish;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal static bool IsRealDiscovery(", "catalog.IsReservoir(reservoir) && catalog.OffersDistance(reservoir, distance) && catalog.IsFish(species)" },
                new[] { "Multiplayer/Gameplay/FishingSyncCatalog.cs", "public bool IsFish(", "ItemDefinition.StaticGetNameWithoutQualitySuffix(fish.item_id) == nameWithoutQualitySuffix" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal void SendFishCaught(", "if (!IsHost) { SendFishDiscoveryReport(fishId, fishClearName); return; }" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal bool SendFishDiscoveryReport(", "if (IsHost) return false;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal bool SendFishDiscoveryReport(", "bw.Write(SubFishDiscoveryReport);" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal bool SendFishDiscoveryReport(", "SteamP2PManager.Instance?.SendFishingSyncToHost(payload," },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal bool SendFishDiscoveryReport(", "if (sent)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal bool SendFishDiscoveryReport(", "BindHealingSequenceOperation(sequenceOperation)" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal bool SendFishDiscoveryReport(", "healing.NoteSent(key, NowSeconds());" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal bool SendFishDiscoveryReport(", "RememberPendingFishReport(new FishReportEntry(key, fishId ?? string.Empty, fishClearName ?? string.Empty));" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "protected override byte[] CaptureSnapshot(", "Mathf.Min(save.known_fishes?.Count ?? 0, MaxFishEntries)" },
                new[] { "Patches/Online/Gameplay/FishingSyncPatches.cs", "internal static void UpdateTakingOut_Postfix(", "sync.SendFishCaught(" },
                new[] { "Network/Steam/SteamP2PManager.cs", "private void HandleFishingSyncMessage(", "=> HandleSyncPayload(senderID, ref reader, OnFishingSyncReceived);" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void OnFishingSyncReceived(", "case Sub", "3" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "protected override byte[] CaptureSnapshot(", "bw.Write", "7" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal void SendFishCaught(", "bw.Write", "6" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal bool SendFishDiscoveryReport(", "bw.Write", "6" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishCaught(", "BoundedBinaryReads.ReadString", "3" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "reader.ReadUInt16", "2" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "BoundedBinaryReads.ReadString", "2" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "BoundedBinaryReads.ReadString", "3" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishCaught(", "save.", "MainGame.me", "SetParam", "AddToParams" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", ".Remove(", ".RemoveAt(", ".RemoveAll(", ".Clear(" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", ".Remove(", ".RemoveAt(", ".RemoveAll(", ".Clear(" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HealLostReports(", ".Remove(", ".RemoveAt(", ".RemoveAll(", ".Clear(", "save.known_fishes.Add", "save.known_fishes_clear.Add", "last_bait" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void TryHealPendingReports(", "save.known_fishes.Add", "save.known_fishes.Remove(", "save.known_fishes.RemoveAt(", "save.known_fishes.RemoveAll(", "save.known_fishes.Clear(", "save.known_fishes_clear.Add", "save.known_fishes_clear.Remove(", "save.known_fishes_clear.RemoveAt(", "save.known_fishes_clear.RemoveAll(", "save.known_fishes_clear.Clear(", "last_bait" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void OnFishingSyncReceived(", "last_bait" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoverySync(", "last_bait" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private void HandleFishDiscoveryReport(", "last_bait" }
            },
            // file pins
            new[]
            {
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "MainGame.me != null && MainGame.game_started && MainGame.me.save != null && IsHost;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private const int MaxFishEntries = 64;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "private const int MaxBaitEntries = 32;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal const byte SubLastBaitSync = 2;" },
                new[] { "Multiplayer/Gameplay/FishingSync.cs", "internal const byte SubFishDiscoveryReport = 3;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal const int MaxDiscoveryLength = 256;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal const int MaxNameLength = 128;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal const int PerSnapshot = 4;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal const int PerMinute = 6;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal const int MaxAttemptsPerEntry = 5;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal const double FirstWaitSeconds = 5d;" },
                new[] { "Multiplayer/Gameplay/FishingSyncAdmission.cs", "internal const int MaxTracked = 128;" },
                new[] { "Multiplayer/Session/LaneObserver.cs", "internal const int FullLines = 16;" }
            },
            // transport members in SteamP2PManager.cs
            new[]
            {
                "public bool BroadcastFishingSync(byte[] payload, Func<bool> isStillCurrent) =>",
                "public void BroadcastFishingSync(byte[] payload, CSteamID? except = null)",
                "public bool SendFishingSyncToHost(byte[] payload, Func<bool> isStillCurrent)"
            });

        internal static bool IsPayload(string payload) => Lane.IsPayload(payload);
        internal static bool IsField(string name) => Lane.IsField(name);
        internal static bool IsPeerEditField(string payload, string name, StateFieldAnchor anchor) =>
            Lane.IsPeerEditField(payload, name, anchor);
        internal static string RouteOf(string key) => Lane.RouteOf(key);
        internal static string ValidationOf(string key) => Lane.ValidationOf(key);
        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules) =>
            Lane.ValidateManifest(payload, rules);
        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read) =>
            Lane.ValidateSourceEvidence(read);
        internal static LaneVocabulary Description => Lane;
    }
}
