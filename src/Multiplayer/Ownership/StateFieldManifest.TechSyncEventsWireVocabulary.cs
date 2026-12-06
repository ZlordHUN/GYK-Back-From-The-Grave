using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the TechSync event wire (opcode 26): the nine
    /// body rules, the prefix each is written for, who may send each prefix and what
    /// decides its effect. The prefix table mirrors TechLegacyEventLane, which the
    /// manifest tests compare. The binary snapshot is a different payload.
    /// </summary>
    internal static class TechSyncEventWireVocabulary
    {
        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.TechSyncEventFramePayloadId, StateFieldAnchor.TechSyncEventWireField, "Prefix == \"{}\"",
            // The prefix values, in order, and who may author each.
            new[] { "craft-fish-v1:", "craft:", "tech-unlock:", "tech-reveal:", "tech-presentation:", "tutorial:", "presentation-advance:" },
            new[] { "MemberToHost", "AnyPeer", "AnyPeer", "AnyPeer", "AnyPeer", "AnyPeer", "AnyPeer" },
            new[] { "host-validated", "observed", "observed", "observed", "observed", "observed", "observed" },
            new[] { "HostRecipeIntent/Discarded", "NativeUnlockCraft/NativeUnlockCraft", "NativeUnlockTechAndApply/SnapshotConfirmedPopupHint", "NativeReveal/NativeReveal", "PseudoPopup/PseudoPopup", "TutorialWindow/TutorialWindow", "InvokeOwnerCallbackAndCommit/InvokeOwnerCallbackAndCommit" },
            new[] { "AnyPeer" }, new string[0],
            new[]
            {
                new LaneField("Prefix", 'F'),
                new LaneField("FishingRecipe.Body", 'F', "craft-fish-v1:"),
                new LaneField("CraftUnlock.CraftId", 'P', "craft:"),
                new LaneField("TechUnlock.TechId", 'P', "tech-unlock:"),
                new LaneField("TechReveal.TechId", 'P', "tech-reveal:"),
                new LaneField("TechPresentation.Flags", 'S', "tech-presentation:"),
                new LaneField("TechPresentation.TechId", 'S', "tech-presentation:"),
                new LaneField("TutorialPresentation.TutorialId", 'S', "tutorial:"),
                new LaneField("PresentationAdvance.Kind", 'S', "presentation-advance:")
            },
            // method-local pins: file, method marker, token
            new[]
            {
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "if (payload[0] == TechSnapshotCodec.Version)" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "payload.Length > MaxLegacyEventBytes" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "!CanReceiveLegacyEventFrom(senderID)) return;" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "TechLegacyEventLane.MatchAdmitted(asText)" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "LegacySenderRuleAdmits(row, senderID)" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "case TechLegacyEventKind.FishingRecipe:" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "HandleCraftUnlockEvent(senderID, body);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "TechLegacyEventLane.IsBoundedIdentifier(body)" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "HandleTechUnlockEvent(senderID, body);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "HandleTechRevealEvent(senderID, body);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "HandleTechPresentation(body);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "HandleTutorialPresentation(body);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "HandlePresentationAdvance(senderID, body);" },
                new[] { "Multiplayer/Progression/TechSync.Snapshots.cs", "internal bool CanReceiveLegacyEventFrom(", "IsSyncEnabled && IsOnline && IsExpectedRemotePeer(sender)" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private bool LegacySenderRuleAdmits(", "return IsExpectedRemotePeer(sender);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private static bool IsExpectedRemotePeer(", "onlineCoop.IsRemotePlayer(senderID)" },
                new[] { "Network/Steam/SteamP2PManager.cs", "private void HandleTechSyncMessage(", "length > TechSync.MaxLegacyEventBytes" },
                new[] { "Network/Steam/SteamP2PManager.cs", "private void HandleTechSyncMessage(", "first != (byte)'c' && first != (byte)'t' && first != (byte)'p'" },
                new[] { "Network/Steam/SteamP2PManager.cs", "private void HandleTechSyncMessage(", "TechSync.Instance?.CanReceiveLegacyEventFrom(senderID) != true" },
                new[] { "Network/Steam/SteamP2PManager.cs", "private void HandleTechSyncMessage(", "TechSync.Instance?.CanReceiveSnapshotFrom(senderID) != true" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleCraftUnlockEvent(", "if (!IsRealCraftDefinition(craftId))" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleCraftUnlockEvent(", "NoteRefusedCraft(senderID, craftId);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleCraftUnlockEvent(", "MainGame.me.save.UnlockCraft(craftId);" },
                new[] { "Multiplayer/Progression/TechSync.EventAdmission.cs", "private static bool IsRealCraftDefinition(", "balance.GetDataOrNull<CraftDefinition>(craftId) != null" },
                new[] { "Multiplayer/Progression/TechSync.EventAdmission.cs", "private static bool IsRealCraftDefinition(", "balance.GetDataOrNull<ObjectCraftDefinition>(craftId) != null" },
                new[] { "Multiplayer/Progression/TechSync.cs", "internal void BroadcastCraftUnlock(", "applyingUnlockEvent ||" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechUnlockEvent(", "if (!IsHost) { QueueObservedTechUnlock(sender, techId); return; }" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechUnlockEvent(", "GameBalance.me?.GetDataOrNull<TechDefinition>(techId)" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechUnlockEvent(", "ObserveTechPrerequisites(sender, tech, save);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechUnlockEvent(", "save.UnlockTech(techId);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechUnlockEvent(", "BroadcastTechUnlock(techId);" },
                new[] { "Multiplayer/Progression/TechSync.EventAdmission.cs", "private void ObserveTechPrerequisites(", "save.unlocked_techs.Contains(parent.id)" },
                new[] { "Multiplayer/Progression/TechSync.EventAdmission.cs", "private void ObserveTechPrerequisites(", "missingPrerequisites.Record()" },
                new[] { "Multiplayer/Progression/TechSync.UnlockObservers.cs", "private void QueueObservedTechUnlock(", "techId.Length > 1024" },
                new[] { "Multiplayer/Progression/TechSync.UnlockObservers.cs", "private void QueueObservedTechUnlock(", "TryGetSnapshotSender(sender, out var binding)" },
                new[] { "Multiplayer/Progression/TechSync.cs", "internal void BroadcastTechUnlock(", "applyingUnlockEvent ||" },
                new[] { "Multiplayer/Progression/TechSync.RevealEvents.cs", "private void HandleTechRevealEvent(", "IsTechnologyEventId(techId)" },
                new[] { "Multiplayer/Progression/TechSync.RevealEvents.cs", "private void HandleTechRevealEvent(", "!tech.hidden" },
                new[] { "Multiplayer/Progression/TechSync.RevealEvents.cs", "private void HandleTechRevealEvent(", "save.RevealHiddenTech(techId);" },
                new[] { "Multiplayer/Progression/TechSync.RevealEvents.cs", "internal void BroadcastTechReveal(", "save.revealed_techs?.Contains(techId) != true" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechPresentation(", "presentationFlags.Length > 2" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechPresentation(", "GameBalance.me?.GetDataOrNull<TechDefinition>(techId)" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechPresentation(", "popup.Open(tech, null, true, false, showTechTreeAfter, true);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTutorialPresentation(", "tutorialId.Length > MaxTutorialIdLength" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTutorialPresentation(", "tutorial.Open(tutorialId, null);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandlePresentationAdvance(", "presentationKind != TechPresentationKind && presentationKind != TutorialPresentationKind" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandlePresentationAdvance(", "NoteRefusedAdvance(senderID, presentationKind);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandlePresentationAdvance(", "ObserveUnmatchedAdvance(senderID, presentationKind);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandlePresentationAdvance(", "presentationKind == TechPresentationKind" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandlePresentationAdvance(", "InvokeAndClearLocalPresentationCallback(TechPresentationKind);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void ApplyPendingLocalTechUnlock(", "save.RevealHiddenTech(techId);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void ApplyPendingLocalTechUnlock(", "save.UnlockTech(techId);" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private static TechDefinition BuildBlueprintTechDefinition(", "price = new GameRes()" },
                new[] { "Patches/Online/Progression/TechSyncPatches.cs", "internal static void UnlockTech_Postfix(", "TechSync.Instance?.BroadcastTechUnlock(tech_id);" },
                new[] { "Patches/Online/Progression/TechSyncPatches.cs", "internal static void UnlockCraft_Postfix(", "TechSync.Instance?.BroadcastCraftUnlock(craft_id);" },
                new[] { "Patches/Online/Progression/TechSyncPatches.cs", "internal static void RevealHiddenTech_Postfix(", "TechSync.Instance?.BroadcastTechReveal(__instance, tech_id);" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "case TechLegacyEventKind.", "7" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void OnTechSyncReceived(", "LegacySenderRuleAdmits(row, senderID)", "1" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                new[] { "Multiplayer/Progression/TechSync.EventAdmission.cs", "private void ObserveTechPrerequisites(", "UnlockTech(", "RevealHiddenTech(", "UnlockCraft(", "BroadcastTechUnlock(", "ApplyTech(" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleCraftUnlockEvent(", "AddToParams", "SetParam", "SubParam", "GameRes.Add", "ReceiveSmartRes" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechUnlockEvent(", "AddToParams", "SetParam", "SubParam", "GameRes.Add", "ReceiveSmartRes" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTechPresentation(", "AddToParams", "SetParam", "SubParam", "GameRes.Add", "ReceiveSmartRes" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandleTutorialPresentation(", "AddToParams", "SetParam", "SubParam", "GameRes.Add", "ReceiveSmartRes" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void HandlePresentationAdvance(", "AddToParams", "SetParam", "SubParam", "GameRes.Add", "ReceiveSmartRes" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private void ApplyPendingLocalTechUnlock(", "AddToParams", "SetParam", "SubParam", "GameRes.Add", "ReceiveSmartRes" },
                new[] { "Multiplayer/Progression/TechSync.RevealEvents.cs", "private void HandleTechRevealEvent(", "AddToParams", "SetParam", "SubParam", "GameRes.Add", "ReceiveSmartRes" }
            },
            // file pins
            new[]
            {
                new[] { "Multiplayer/Progression/TechSync.cs", "private const string CraftUnlockPrefix = \"craft:\";" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private const string TechUnlockPrefix = \"tech-unlock:\";" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private const string TechRevealPrefix = \"tech-reveal:\";" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private const string TechPresentationPrefix = \"tech-presentation:\";" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private const string TutorialPresentationPrefix = \"tutorial:\";" },
                new[] { "Multiplayer/Progression/TechSync.cs", "private const string PresentationAdvancePrefix = \"presentation-advance:\";" },
                new[] { "Multiplayer/Progression/TechSync.Snapshots.cs", "internal const int MaxLegacyEventBytes = 16 * 1024;" }
            },
            // transport members in SteamP2PManager.cs
            new[]
            {
                "public void SendTechSyncToHost(byte[] payload)",
                "public void BroadcastTechSyncUnlock(byte[] payload)"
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
