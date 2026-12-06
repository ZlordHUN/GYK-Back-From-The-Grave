namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string DialogueTransportFile = "Network/Steam/SteamP2PManager.cs";
        private const string DialogueSyncFile = "Multiplayer/Progression/DialogueSync.cs";

        // The Dialogue frames are seven opcodes (30 to 36) that share one dispatch case and one subscriber, so
        // they are one manifest whose discriminant is the opcode. Start carries the name of the NPC or scene the
        // sender's dialogue is with; Advance and End have no body; Choice carries a codec marker, the menu
        // owner's Steam id, the menu generation, the answer index and the answer id; Options carries the marker,
        // a new menu generation, the side the menu opens on and up to 64 answers, each with up to 32 children one
        // level deep (the thirteen answer rows describe one answer, and a child repeats them); Hover carries the
        // highlighted answer index; Bubble carries a speaker key and a line of text. Every frame is written by the
        // player whose own dialogue it describes and is applied by each receiver with no host decision. A
        // receiver keeps what it installs under the sender's own retained dialogue record, or shows it as that
        // sender's presentation: session runtime state, never campaign state or a character's personal state.
        // A choice's menu owner and generation are selectors the receiver compares with the installed menu grant,
        // so they are framing; the answer index and id are the answer it reserves and applies.
        // This manifest classifies the frames as they are. Who may drive a conversation is a Phase C decision.
        private static PayloadDefinition[] CreateDialoguePayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = DialogueFramePayloadId, PrimaryFile = DialogueSyncFile,
                CaptureSiteToken = "private void BroadcastDialogueMessage(",
                CodecSiteToken = "private void OnDialogueMessageReceived(",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SenderSessionRuntime },
                BuildRules = BuildDialogueRules
            }
        };

        private static StateFieldRule[] BuildDialogueRules() => Rules(
            DialogueRule("Opcode", 'F', "Always",
                "public bool SendDialogueMessage(", DialogueTransportFile,
                "OnDialogueMessage?.Invoke(senderID, reader.Op, reader);", DialogueTransportFile),
            // ---- DialogueStart (30): the target of the sender's own retained dialogue record
            DialogueRule("Start.NpcId", 'S', "Opcode == DialogueStart",
                "w.Write(npcId);", DialogueTransportFile, "string candidate = reader.ReadString();", DialogueSyncFile,
                "BindRemoteDialogueActor(actor, npcId, replaceCurrent: true);"),
            // ---- DialogueChoice (33) and DialogueOptions (35) open with the same codec marker
            DialogueRule("MenuLifetimeMagic", 'F', "Opcode == DialogueChoice || Opcode == DialogueOptions",
                "w.Write(DialogueMenuLifetimeMagic);", DialogueTransportFile,
                "SteamP2PManager.DialogueMenuLifetimeMagic)", DialogueSyncFile),
            // ---- DialogueChoice (33): which menu, then the answer the receiver reserves on the sender's record
            DialogueRule("Choice.MenuOwnerSteamId", 'F', "Opcode == DialogueChoice",
                "w.Write(menuOwnerSteamId);", DialogueTransportFile, "menuOwnerSteamId = reader.ReadUInt64();", DialogueSyncFile),
            DialogueRule("Choice.MenuGeneration", 'F', "Opcode == DialogueChoice",
                "w.Write(menuGeneration);", DialogueTransportFile, "menuGeneration = reader.ReadUInt64();", DialogueSyncFile),
            DialogueRule("Choice.Index", 'S', "Opcode == DialogueChoice",
                "w.Write(choiceIndex);", DialogueTransportFile, "choiceIndex = reader.ReadInt32();", DialogueSyncFile,
                "if (EnsureRetainedDialoguePresentation().TryReserveChoice("),
            DialogueRule("Choice.Text", 'S', "Opcode == DialogueChoice",
                "w.Write(choiceText ?? \"\");", DialogueTransportFile, "choiceText = reader.ReadString();", DialogueSyncFile,
                "if (EnsureRetainedDialoguePresentation().TryReserveChoice("),
            // ---- DialogueBubble (34): a line the receiver makes the resolved speaker say
            DialogueRule("Bubble.SpeakerKey", 'S', "Opcode == DialogueBubble",
                "w.Write(speakerId ?? \"\");", DialogueTransportFile, "string candidateSpeaker = reader.ReadString();", DialogueSyncFile,
                "InvokeSay(speaker, bubbleText, bubbleType, sayAsPlayer);"),
            DialogueRule("Bubble.Text", 'S', "Opcode == DialogueBubble",
                "w.Write(text ?? \"\");", DialogueTransportFile, "string candidateText = reader.ReadString();", DialogueSyncFile,
                "InvokeSay(speaker, bubbleText, bubbleType, sayAsPlayer);"),
            // Optional trailing byte 1, written only by SendDialogueBubbleClosed: the speaker closed that line.
            DialogueRule("Bubble.Closed", 'S', "Opcode == DialogueBubble",
                "w.Write((byte)1);", DialogueTransportFile, "if (reader.ReadByte() != 1)", DialogueSyncFile,
                "lastReadDialogueBubbleClosed = candidateClosed;"),
            // ---- DialogueOptions (35): the menu grant installed on the sender's own retained record
            DialogueRule("Options.MenuGeneration", 'S', "Opcode == DialogueOptions",
                "w.Write(menuGeneration);", DialogueTransportFile, "menuGeneration = reader.ReadUInt64();", DialogueSyncFile,
                "Generation = menuGeneration,"),
            DialogueRule("Options.ShowToLeft", 'S', "Opcode == DialogueOptions",
                "w.Write(showToLeft);", DialogueTransportFile, "showToLeft = reader.ReadBool();", DialogueSyncFile,
                "ShowToLeft = showToLeft"),
            DialogueRule("Options.AnswerCount", 'F', "Opcode == DialogueOptions",
                "w.Write((byte)count);", DialogueTransportFile, "int optionCount = reader.ReadByte();", DialogueSyncFile),
            DialogueRule("Options.Answer.Multiple", 'F', "Opcode == DialogueOptions",
                "writer.Write(multiple);", DialogueTransportFile, "bool multiple = reader.ReadBool() && depth == 0;", DialogueSyncFile),
            DialogueRule("Options.Answer.Id", 'S', "Opcode == DialogueOptions",
                "writer.Write(answer.id ?? \"\");", DialogueTransportFile, "answer.id = reader.ReadString();", DialogueSyncFile,
                "grant.AnswerIds.Add(answerId);"),
            DialogueAnswerRule("IconPrice", "writer.Write(answer.icon_price ?? \"\");", "answer.icon_price = reader.ReadString();"),
            DialogueAnswerRule("IconLock", "writer.Write(answer.icon_lock ?? \"\");", "answer.icon_lock = reader.ReadString();"),
            DialogueAnswerRule("IconReward", "writer.Write(answer.icon_reward ?? \"\");", "answer.icon_reward = reader.ReadString();"),
            DialogueAnswerRule("CanBePicked", "writer.Write(answer.can_be_picked);", "answer.can_be_picked = reader.ReadBool();"),
            DialogueAnswerRule("InsidePriceIsRed", "writer.Write(answer.inside_price_is_red);", "answer.inside_price_is_red = reader.ReadBool();"),
            DialogueAnswerRule("PriceText", "writer.Write(answer.price_txt ?? \"\");", "answer.price_txt = reader.ReadString();"),
            DialogueAnswerRule("IconPriceQuality", "writer.Write(answer.icon_price_quality ?? \"\");", "answer.icon_price_quality = reader.ReadString();"),
            DialogueAnswerRule("IconRewardQuality", "writer.Write(answer.icon_reward_quality ?? \"\");", "answer.icon_reward_quality = reader.ReadString();"),
            DialogueAnswerRule("IconLockQuality", "writer.Write(answer.icon_lock_quality ?? \"\");", "answer.icon_lock_quality = reader.ReadString();"),
            DialogueAnswerRule("NPrice", "writer.Write(answer.n_price);", "answer.n_price = reader.ReadInt32();"),
            DialogueAnswerRule("NReward", "writer.Write(answer.n_reward);", "answer.n_reward = reader.ReadInt32();"),
            DialogueAnswerRule("NLock", "writer.Write(answer.n_lock);", "answer.n_lock = reader.ReadInt32();"),
            DialogueRule("Options.Answer.ChildCount", 'F', "Opcode == DialogueOptions",
                "writer.Write((byte)childCount);", DialogueTransportFile, "int childCount = reader.ReadByte();", DialogueSyncFile),
            // ---- DialogueHover (36): the highlighted answer of the sender's read-only menu copy
            DialogueRule("Hover.Index", 'S', "Opcode == DialogueHover",
                "w.Write(choiceIndex);", DialogueTransportFile, "choiceIndex = reader.ReadInt32();", DialogueSyncFile,
                "Patches.OnlineDialoguePatches.ApplyRemoteAnswerHover("));

        // Every dialogue value a receiver keeps is installed in DialogueSync.cs.
        private static StateFieldRule DialogueRule(string name, char kind, string condition,
            string capture, string captureFile, string codec, string codecFile, string install = "") =>
            FrameLaneRule(StateFieldAnchor.DialogueWireField, name, kind, condition,
                capture, captureFile, codec, codecFile, install, install.Length == 0 ? "" : DialogueSyncFile);

        // One presentation value of an answer: written by WriteAnswerVisualData, read by ReadAnswerVisualData
        // and kept as part of the option list of the menu grant.
        private static StateFieldRule DialogueAnswerRule(string name, string capture, string codec) =>
            DialogueRule("Options.Answer." + name, 'S', "Opcode == DialogueOptions",
                capture, DialogueTransportFile, codec, DialogueSyncFile, "Options = options,");
    }
}
