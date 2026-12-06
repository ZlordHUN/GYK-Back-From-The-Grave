namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        // The TechSync event wire (opcode 26) is the UTF-8 text lane beside the binary
        // technology snapshot: a prefix selects the exchange and the rest of the text is
        // its body. The seven prefixes, who sends each and what a host and a member do on
        // receipt are declared by TechLegacyEventLane; this manifest classifies the body
        // fields. Three prefixes carry a value that every receiver (or the host) installs
        // natively on a peer's word: a craft only when its id names a craft definition,
        // a technology with its parents observed and its price left to the sender, and a
        // reveal only for a remote peer; three only show a popup or advance one (an
        // advance names a technology or a tutorial popup); one is the fishing recipe
        // record, classified by its own payload. A technology point never travels on this
        // wire: points belong to the killer.
        private static PayloadDefinition[] CreateTechSyncEventPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = TechSyncEventFramePayloadId, PrimaryFile = "Multiplayer/Progression/TechSync.cs",
                CaptureSiteToken = "private const string CraftUnlockPrefix = \"craft:\";",
                CodecSiteToken = "private void OnTechSyncReceived(CSteamID senderID, byte[] payload)",
                RequiredLanes = new[]
                {
                    StateFieldLane.Envelope, StateFieldLane.AdmittedPeerWorldEdit, StateFieldLane.SenderSessionRuntime
                },
                BuildRules = BuildTechSyncEventRules
            }
        };

        private static StateFieldRule[] BuildTechSyncEventRules()
        {
            const string fishingRecipeUnlockMessage = "Multiplayer/Gameplay/FishingRecipeUnlockMessage.cs";
            const string techSync = "Multiplayer/Progression/TechSync.cs";
            const string techSyncRevealEvents = "Multiplayer/Progression/TechSync.RevealEvents.cs";
            return Rules(
                // ---- The text prefix that selects the exchange; a binary snapshot starts with its version byte instead and belongs to technology-snapshot-record
                TechSyncEventRule("Prefix", 'F', "Always",
                    "private const string CraftUnlockPrefix = \"craft:\";", techSync,
                    "TechLegacyEventLane.MatchAdmitted(asText)", techSync),
                // ---- craft-fish-v1: a member's fishing recipe intent; the body is the fishing-recipe-unlock-message-record
                TechSyncEventRule("FishingRecipe.Body", 'F', "Prefix == \"craft-fish-v1:\"",
                    "public const string Prefix = ", fishingRecipeUnlockMessage,
                    "ReceiveFishingRecipeUnlock(senderID, payload);", techSync),
                // ---- craft: whichever peer's native code unlocked a craft; every receiver unlocks it natively when the id names a craft definition
                TechSyncEventRule("CraftUnlock.CraftId", 'P', "Prefix == \"craft:\"",
                    "Encoding.UTF8.GetBytes(CraftUnlockPrefix + craftId));", techSync,
                    "HandleCraftUnlockEvent(senderID, body);", techSync,
                    "MainGame.me.save.UnlockCraft(craftId);", techSync),
                // ---- tech-unlock: the buying peer already paid; the host repeats the native unlock, notes a parent that is not unlocked and checks no cost
                TechSyncEventRule("TechUnlock.TechId", 'P', "Prefix == \"tech-unlock:\"",
                    "Encoding.UTF8.GetBytes(TechUnlockPrefix + techId));", techSync,
                    "HandleTechUnlockEvent(senderID, body);", techSync,
                    "save.UnlockTech(techId);", techSync),
                // ---- tech-reveal: a revealed hidden technology; every receiver reveals it natively
                TechSyncEventRule("TechReveal.TechId", 'P', "Prefix == \"tech-reveal:\"",
                    "Encoding.UTF8.GetBytes(TechRevealPrefix + techId));", techSyncRevealEvents,
                    "HandleTechRevealEvent(senderID, body);", techSync,
                    "save.RevealHiddenTech(techId);", techSyncRevealEvents),
                // ---- tech-presentation:, tutorial: and presentation-advance: show or acknowledge a popup; they change no saved state
                TechSyncEventRule("TechPresentation.Flags", 'S', "Prefix == \"tech-presentation:\"",
                    "(revealTech ? \"1\" : \"0\") +", techSync,
                    "string presentationFlags = fields[0];", techSync,
                    "popup.Open(tech, null, true, false, showTechTreeAfter, true);", techSync),
                TechSyncEventRule("TechPresentation.TechId", 'S', "Prefix == \"tech-presentation:\"",
                    "string encodedId = Convert.ToBase64String(", techSync,
                    "Convert.FromBase64String(fields[1])", techSync,
                    "popup.Open(tech, null, true, false, showTechTreeAfter, true);", techSync),
                TechSyncEventRule("TutorialPresentation.TutorialId", 'S', "Prefix == \"tutorial:\"",
                    "Encoding.UTF8.GetBytes(TutorialPresentationPrefix + tutorialId));", techSync,
                    "HandleTutorialPresentation(body);", techSync,
                    "tutorial.Open(tutorialId, null);", techSync),
                TechSyncEventRule("PresentationAdvance.Kind", 'S', "Prefix == \"presentation-advance:\"",
                    "Encoding.UTF8.GetBytes(PresentationAdvancePrefix + presentationKind + \"|\" + popupId));", techSync,
                    "HandlePresentationAdvance(senderID, body);", techSync,
                    "InvokeAndClearLocalPresentationCallback(TechPresentationKind);", techSync));
        }

        private static StateFieldRule TechSyncEventRule(string name, char kind, string condition,
            string capture, string captureFile, string codec, string codecFile,
            string install = "", string installFile = "")
        {
            switch (kind)
            {
                case 'P': // a value authored by a member or peer that the receiver installs
                    return Rule(name, StateOwnershipKind.Campaign, StateFieldLane.AdmittedPeerWorldEdit, true,
                        StateFieldDisposition.InstallAdmittedPeerWorldEdit, StateFieldAnchor.TechSyncEventWireField, name,
                        capture, codec, install, captureFile, codecFile, installFile, condition);
                case 'S': // a value of the sender's own session presentation or operation
                    return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime, true,
                        StateFieldDisposition.InstallSenderSession, StateFieldAnchor.TechSyncEventWireField, name,
                        capture, codec, install, captureFile, codecFile, installFile, condition);
                default: // framing, identity or selector the receiver consumes
                    return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                        StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.TechSyncEventWireField, name,
                        capture, codec, string.Empty, captureFile, codecFile, string.Empty, condition);
            }
        }
    }
}
