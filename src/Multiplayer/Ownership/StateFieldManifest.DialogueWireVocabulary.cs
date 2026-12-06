using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the seven Dialogue frames (opcodes 30 to 36): the exact twenty-eight rules, the
    /// route of each frame (every one is written by the player whose own dialogue it describes, goes to every
    /// other player and is applied by each receiver with no host decision) and the method-local pins that keep
    /// that true. This describes what the code does today. Who may drive a conversation is a Phase C decision and
    /// is not made here; the gaps the coverage table records (DialogueAuthorityCoverage) stay open.
    /// </summary>
    internal static class DialogueWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.cs";
        private const string Holder = "Multiplayer/Progression/DialogueSync.cs";

        // The sender-side members: each frame is written in its own member.
        private const string StartSender = "public void SendDialogueStart(";
        private const string AdvanceSender = "public void SendDialogueAdvance(";
        private const string EndSender = "public void SendDialogueEnd(";
        private const string ChoiceSender = "public void SendDialogueChoice(";
        private const string OptionsSender = "public void SendDialogueOptions(";
        private const string HoverSender = "public void SendDialogueHover(";
        private const string BubbleSender = "public void SendDialogueBubble(";
        private const string BubbleClosedSender = "public void SendDialogueBubbleClosed(";
        private const string LegacySender = "public bool SendDialogueMessage(";
        private const string AnswerWriter = "private static void WriteAnswerVisualData(";

        // The receiver-side members.
        private const string Receiver = "private void OnDialogueMessageReceived(";
        private const string StartHandler = "private void HandleRemoteDialogueStart(";
        private const string AdvanceHandler = "private void HandleRemoteDialogueAdvance(";
        private const string ChoiceHandler = "private void HandleRemoteDialogueChoice(";
        private const string OptionsHandler = "private void HandleRemoteDialogueOptions(";
        private const string HoverHandler = "private void HandleRemoteDialogueHover(";
        private const string EndHandler = "private void HandleRemoteDialogueEnd(";
        private const string BubbleHandler = "private void HandleRemoteSpeechBubble(";
        private const string GrantInstaller = "private bool TryInstallRemoteMenuGrant(";
        private const string ChoiceClaimer = "private RemoteMenuGrant TryClaimRemoteMenuChoice(";

        // The readers: each frame is read whole before its handler runs.
        private const string StartReader = "private bool TryReadDialogueStart(";
        private const string EmptyReader = "private bool TryReadEmptyDialoguePayload(";
        private const string HoverReader = "private bool TryReadDialogueHover(";
        private const string BubbleReader = "private bool TryReadDialogueBubble(";
        private const string ChoiceReader = "private bool TryReadDialogueChoice(";
        private const string OptionsReader = "private bool TryReadDialogueOptions(";
        private const string AnswerReader = "private static AnswerVisualData ReadAnswerVisualData(";

        // The local notifiers that feed the senders.
        private const string StartNotifier = "public void NotifyDialogueStart(";
        private const string AdvanceNotifier = "public void NotifyDialogueAdvance(";
        private const string ChoiceNotifier = "public void NotifyDialogueChoice(";
        private const string OptionsNotifier = "public ulong NotifyDialogueOptions(";
        private const string HoverNotifier = "public void NotifyDialogueHover(";
        private const string EndNotifier = "public void NotifyDialogueEnd(";
        private const string EndBroadcaster = "private void BroadcastDialogueEnd(";
        private const string LegacyBroadcaster = "private void BroadcastDialogueMessage(";
        private const string BubbleNotifier = "public void SyncSpeechBubble(";
        private const string AmbientNotifier = "public void NotifyAmbientSpeechBubble(";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.DialogueFramePayloadId, StateFieldAnchor.DialogueWireField, "Opcode == {}",
            // The seven opcodes, in numeric order (30 to 36). Every one is a player's own dialogue, sent to everyone.
            new[] { "DialogueStart", "DialogueAdvance", "DialogueEnd", "DialogueChoice", "DialogueBubble", "DialogueOptions", "DialogueHover" },
            new[] { "AnyPeer", "AnyPeer", "AnyPeer", "AnyPeer", "AnyPeer", "AnyPeer", "AnyPeer" },
            new[] { "observed", "observed", "observed", "observed", "observed", "observed", "observed" },
            null,
            new string[0], new string[0],
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("Start.NpcId", 'S', "DialogueStart"),
                new LaneField("MenuLifetimeMagic", 'F', "DialogueChoice", "DialogueOptions"),
                new LaneField("Choice.MenuOwnerSteamId", 'F', "DialogueChoice"),
                new LaneField("Choice.MenuGeneration", 'F', "DialogueChoice"),
                new LaneField("Choice.Index", 'S', "DialogueChoice"),
                new LaneField("Choice.Text", 'S', "DialogueChoice"),
                new LaneField("Bubble.SpeakerKey", 'S', "DialogueBubble"),
                new LaneField("Bubble.Text", 'S', "DialogueBubble"),
                // Optional trailing byte 1: the speaker closed that line.
                new LaneField("Bubble.Closed", 'S', "DialogueBubble"),
                new LaneField("Options.MenuGeneration", 'S', "DialogueOptions"),
                new LaneField("Options.ShowToLeft", 'S', "DialogueOptions"),
                new LaneField("Options.AnswerCount", 'F', "DialogueOptions"),
                new LaneField("Options.Answer.Multiple", 'F', "DialogueOptions"),
                new LaneField("Options.Answer.Id", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.IconPrice", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.IconLock", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.IconReward", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.CanBePicked", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.InsidePriceIsRed", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.PriceText", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.IconPriceQuality", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.IconRewardQuality", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.IconLockQuality", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.NPrice", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.NReward", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.NLock", 'S', "DialogueOptions"),
                new LaneField("Options.Answer.ChildCount", 'F', "DialogueOptions"),
                new LaneField("Hover.Index", 'S', "DialogueHover")
            },
            // method-local pins: file, method marker, token
            new[]
            {
                // ---- The writers. Each frame has its own writer; every writer broadcasts to everyone and never to the host alone.
                new[] { Transport, StartSender, "w.Write(npcId ?? \"\");" },
                new[] { Transport, ChoiceSender, "[P2P] Refused DialogueChoice without a valid menu" },
                new[] { Transport, ChoiceSender, "menuGeneration > MaximumDialogueMenuGeneration)" },
                new[] { Transport, ChoiceSender, "w.Write(DialogueMenuLifetimeMagic);" },
                new[] { Transport, OptionsSender, "[P2P] Refused DialogueOptions without a valid menu" },
                new[] { Transport, OptionsSender, "answers == null || answers.Count == 0)" },
                new[] { Transport, OptionsSender, "int count = Math.Min(answers.Count, 64);" },
                new[] { Transport, OptionsSender, "w.Write(DialogueMenuLifetimeMagic);" },
                new[] { Transport, OptionsSender, "WriteAnswerVisualData(w, answers[i], 0);" },
                new[] { Transport, HoverSender, "w.Write(choiceIndex);" },
                new[] { Transport, BubbleSender, "w.Write(speakerId ?? \"\");" },
                new[] { Transport, BubbleSender, "w.Write(text ?? \"\");" },
                new[] { Transport, BubbleClosedSender, "w.Write(speakerId ?? \"\");" },
                new[] { Transport, BubbleClosedSender, "w.Write(text ?? \"\");" },
                new[] { Transport, BubbleClosedSender, "w.Write((byte)1);" },
                // One answer is fifteen fields; a multiple answer repeats itself for at most 32 children, one level deep.
                new[] { Transport, AnswerWriter, "bool multiple = answer is MultipleAnswerVisualData && depth == 0;" },
                new[] { Transport, AnswerWriter, "Math.Min(answer.answer_visual_datas.Count, 32)" },
                new[] { Transport, AnswerWriter, "WriteAnswerVisualData(writer, answer.answer_visual_datas[i], depth + 1);" },
                // The legacy multi-opcode writer: the only one the Start, Advance and End notifiers reach.
                new[] { Transport, LegacySender, "message.StartsWith(\"DLG_START:\")" },
                new[] { Transport, LegacySender, "message == \"DLG_ADVANCE\"" },
                new[] { Transport, LegacySender, "message == \"DLG_END\"" },
                new[] { Transport, LegacySender, "message.StartsWith(\"DLG_CHOICE:\")" },
                new[] { Transport, LegacySender, "message.StartsWith(\"DLG_BUBBLE:\")" },
                new[] { Transport, LegacySender, "menuGeneration <= MaximumDialogueMenuGeneration &&" },
                new[] { Transport, LegacySender, "[P2P] Unknown dialogue message format" },
                // Each writer emits its own opcode, each legacy prefix its own frame, and the writers' argument types are the
                // widths on the wire. The legacy pins span the prefix and the writer because pins ignore whitespace.
                new[] { Transport, StartSender, "using (var w = new MsgWriter(Op.DialogueStart))" },
                new[] { Transport, AdvanceSender, "using (var w = new MsgWriter(Op.DialogueAdvance))" },
                new[] { Transport, EndSender, "using (var w = new MsgWriter(Op.DialogueEnd))" },
                new[] { Transport, ChoiceSender, "using (var w = new MsgWriter(Op.DialogueChoice))" },
                new[] { Transport, OptionsSender, "using (var w = new MsgWriter(Op.DialogueOptions, 1024))" },
                new[] { Transport, HoverSender, "using (var w = new MsgWriter(Op.DialogueHover))" },
                new[] { Transport, BubbleSender, "using (var w = new MsgWriter(Op.DialogueBubble))" },
                new[] { Transport, BubbleClosedSender, "using (var w = new MsgWriter(Op.DialogueBubble))" },
                new[] { Transport, LegacySender, "string npcId = message.Substring(\"DLG_START:\".Length); using (var w = new MsgWriter(Op.DialogueStart))" },
                new[] { Transport, LegacySender, "message == \"DLG_ADVANCE\") { using (var w = new MsgWriter(Op.DialogueAdvance))" },
                new[] { Transport, LegacySender, "message == \"DLG_END\") { using (var w = new MsgWriter(Op.DialogueEnd))" },
                new[] { Transport, LegacySender, "int.TryParse(parts[2], out int index)) { using (var w = new MsgWriter(Op.DialogueChoice))" },
                new[] { Transport, LegacySender, "if (parts.Length >= 2) { using (var w = new MsgWriter(Op.DialogueBubble))" },
                new[] { Transport, ChoiceSender, "public void SendDialogueChoice( ulong menuOwnerSteamId, ulong menuGeneration, int choiceIndex, string choiceText)" },
                new[] { Transport, OptionsSender, "public void SendDialogueOptions( ulong menuGeneration, List<AnswerVisualData> answers, bool showToLeft)" },
                new[] { Transport, HoverSender, "public void SendDialogueHover(int choiceIndex)" },

                // ---- The receiver: the seven opcodes, each read whole and then handled by its own member.
                new[] { Holder, Receiver, "case Network.Op.DialogueStart:" },
                new[] { Holder, Receiver, "case Network.Op.DialogueAdvance:" },
                new[] { Holder, Receiver, "case Network.Op.DialogueChoice:" },
                new[] { Holder, Receiver, "case Network.Op.DialogueOptions:" },
                new[] { Holder, Receiver, "case Network.Op.DialogueHover:" },
                new[] { Holder, Receiver, "case Network.Op.DialogueEnd:" },
                new[] { Holder, Receiver, "case Network.Op.DialogueBubble:" },
                new[] { Holder, Receiver, "if (TryReadDialogueStart(ref reader, out string npcId))" },
                new[] { Holder, Receiver, "HandleRemoteDialogueStart(senderID, npcId);" },
                new[] { Holder, Receiver, "if (TryReadEmptyDialoguePayload(ref reader, \"dialogue advance\"))" },
                new[] { Holder, Receiver, "HandleRemoteDialogueAdvance(senderID);" },
                new[] { Holder, Receiver, "if (TryReadDialogueChoice(" },
                new[] { Holder, Receiver, "HandleRemoteDialogueChoice(senderID, choiceMenuOwnerSteamId, choiceMenuGeneration, choiceIndex, choiceText);" },
                new[] { Holder, Receiver, "if (TryReadDialogueOptions(" },
                new[] { Holder, Receiver, "HandleRemoteDialogueOptions(senderID, optionMenuGeneration, options, showToLeft);" },
                new[] { Holder, Receiver, "if (TryReadDialogueHover(ref reader, out int hoverIndex))" },
                new[] { Holder, Receiver, "HandleRemoteDialogueHover(senderID, hoverIndex);" },
                new[] { Holder, Receiver, "if (TryReadEmptyDialoguePayload(ref reader, \"dialogue end\"))" },
                new[] { Holder, Receiver, "HandleRemoteDialogueEnd(senderID);" },
                new[] { Holder, Receiver, "if (TryReadDialogueBubble(ref reader, out string speakerId, out string text))" },
                new[] { Holder, Receiver, "HandleRemoteSpeechBubble(senderID, speakerId, text);" },

                // ---- The readers: a short, malformed or over-long frame is refused before its handler.
                new[] { Holder, StartReader, "string candidate = reader.ReadString();" },
                new[] { Holder, HoverReader, "reader.Remaining != sizeof(int)" },
                new[] { Holder, BubbleReader, "string candidateSpeaker = reader.ReadString();" },
                new[] { Holder, BubbleReader, "string candidateText = reader.ReadString();" },
                new[] { Holder, BubbleReader, "if (reader.Remaining == 1)" },
                new[] { Holder, BubbleReader, "if (reader.ReadByte() != 1)" },
                new[] { Holder, ChoiceReader, "reader.Remaining < 25 ||" },
                new[] { Holder, ChoiceReader, "menuGeneration > SteamP2PManager.MaximumDialogueMenuGeneration)" },
                new[] { Holder, ChoiceReader, "choiceIndex < 0 || string.IsNullOrEmpty(choiceText) ||" },
                new[] { Holder, OptionsReader, "reader.Remaining < 14 ||" },
                new[] { Holder, OptionsReader, "optionCount <= 0 || optionCount > 64" },
                new[] { Holder, OptionsReader, "decodedOptions.Add(ReadAnswerVisualData(ref reader, 0));" },
                new[] { Holder, AnswerReader, "if (depth > 1)" },
                new[] { Holder, AnswerReader, "bool multiple = reader.ReadBool() && depth == 0;" },
                new[] { Holder, AnswerReader, "if (childCount > 32)" },
                new[] { Holder, AnswerReader, "ReadAnswerVisualData(ref reader, depth + 1)" },

                // ---- The handlers: a frame takes effect only for an admitted remote player's own actor, on that player's own retained record.
                new[] { Holder, StartHandler, "TryEnterRemoteActor(senderID, \"dialogue start\"," },
                new[] { Holder, StartHandler, "BindRemoteDialogueActor(actor, npcId, replaceCurrent: true);" },
                new[] { Holder, AdvanceHandler, "TryEnterRemoteActor(senderID, \"dialogue advance\"," },
                new[] { Holder, AdvanceHandler, "RetainedDialogueRecord record = BindRemoteDialogueActor(actor);" },
                new[] { Holder, AdvanceHandler, "EnsureRetainedDialoguePresentation().QueueAdvance(record, actor)" },
                new[] { Holder, ChoiceHandler, "TryEnterRemoteActor(senderID, \"dialogue choice\"," },
                new[] { Holder, ChoiceHandler, "TryClaimRemoteMenuChoice(senderID, actor, menuOwnerSteamId, menuGeneration, choiceIndex, choiceText);" },
                new[] { Holder, ChoiceHandler, "Patches.OnlineDialoguePatches.TryCloseRemoteAnswerPresentation(" },
                new[] { Holder, ChoiceHandler, "Patches.OnlineDialoguePatches.TryApplyRemoteOwnedChoice(" },
                new[] { Holder, ChoiceHandler, "senderID.m_SteamID == menuOwnerSteamId &&" },
                new[] { Holder, ChoiceHandler, "dialogue choice without exact menu/session ownership" },
                new[] { Holder, OptionsHandler, "TryEnterRemoteActor(senderID, \"dialogue options\"," },
                new[] { Holder, OptionsHandler, "!IsSameActorBinding(retainedActor, actor) ||" },
                new[] { Holder, OptionsHandler, "!TryInstallRemoteMenuGrant(" },
                new[] { Holder, OptionsHandler, "EnsureRetainedDialoguePresentation().TryPublishMenu(" },
                new[] { Holder, HoverHandler, "pendingRemoteOptionSender == senderID &&" },
                new[] { Holder, HoverHandler, "selectedGrant.OwnerSender != senderID ||" },
                new[] { Holder, HoverHandler, "selectedActor.SteamId != senderID.m_SteamID ||" },
                new[] { Holder, HoverHandler, "Patches.OnlineDialoguePatches.ApplyRemoteAnswerHover(" },
                new[] { Holder, EndHandler, "TryEnterRemoteActor(senderID, \"dialogue end\"," },
                new[] { Holder, EndHandler, "RetainedDialogueRecord record = GetCurrentRemoteRecord(actor);" },
                new[] { Holder, EndHandler, "dialogue end without an exact retained owner lifetime" },
                new[] { Holder, EndHandler, "EnsureRetainedDialoguePresentation().Release(record);" },
                new[] { Holder, BubbleHandler, "if (string.IsNullOrEmpty(bubbleText) || !IsOnline) return;" },
                new[] { Holder, BubbleHandler, "TryEnterRemoteActor(senderID, \"ambient speech\"," },
                new[] { Holder, BubbleHandler, "if (WasRecentlySeen(fingerprint)) return;" },
                new[] { Holder, BubbleHandler, "ResolveSpeechSpeaker(senderID, uniqueId, objId, position, sayAsPlayer);" },
                new[] { Holder, BubbleHandler, "InvokeSay(speaker, bubbleText, bubbleType, sayAsPlayer);" },
                // A menu grant is installed only for the menu owner's own actor, past the high-water mark and within the owner capacity.
                new[] { Holder, GrantInstaller, "ownerActor.SteamId != ownerSender.m_SteamID ||" },
                new[] { Holder, GrantInstaller, "menuGeneration <= highWater.Generation)" },
                new[] { Holder, GrantInstaller, "options.Count > 64)" },
                new[] { Holder, GrantInstaller, "highestRemoteMenuGenerationByOwner.Count >= MaxRemoteMenuActors)" },
                new[] { Holder, GrantInstaller, "grant.AnswerIds.Add(answerId);" },
                // An answer is claimed once, only by the menu's owner, for the current generation and an index whose answer id is the text.
                new[] { Holder, ChoiceClaimer, "senderID.m_SteamID != menuOwnerSteamId || actor == null ||" },
                new[] { Holder, ChoiceClaimer, "grant.ChoiceConsumed ||" },
                new[] { Holder, ChoiceClaimer, "grant.Generation != menuGeneration ||" },
                new[] { Holder, ChoiceClaimer, "choiceIndex < 0 || choiceIndex >= grant.AnswerIds.Count ||" },
                new[] { Holder, ChoiceClaimer, "grant.AnswerIds[choiceIndex]," },
                new[] { Holder, ChoiceClaimer, "EnsureRetainedDialoguePresentation().TryReserveChoice(" },

                // ---- The local side: what feeds each writer. Advance, choice, hover and end are sent only by the player who owns the dialogue.
                new[] { Holder, StartNotifier, "if (!ShouldSyncDialogue()) return;" },
                new[] { Holder, StartNotifier, "BroadcastDialogueMessage(message);" },
                new[] { Holder, AdvanceNotifier, "if (!IsLocallyOwnedDialogue || !ShouldSyncDialogue())" },
                new[] { Holder, AdvanceNotifier, "BroadcastDialogueMessage(MSG_DIALOGUE_ADVANCE);" },
                new[] { Holder, ChoiceNotifier, "if (!IsLocallyOwnedDialogue || !ShouldSyncDialogue() ||" },
                new[] { Holder, ChoiceNotifier, "menuOwnerSteamId != localSteamId ||" },
                new[] { Holder, ChoiceNotifier, "SteamP2PManager.Instance?.SendDialogueChoice(" },
                new[] { Holder, OptionsNotifier, "if (!ShouldSyncDialogue() || answers == null)" },
                new[] { Holder, OptionsNotifier, "TryAllocateLocalMenuGeneration(" },
                new[] { Holder, OptionsNotifier, "SteamP2PManager.Instance?.SendDialogueOptions(" },
                new[] { Holder, HoverNotifier, "!IsLocallyOwnedDialogue)" },
                new[] { Holder, HoverNotifier, "SteamP2PManager.Instance?.SendDialogueHover(choiceIndex);" },
                new[] { Holder, EndNotifier, "if (!IsLocallyOwnedDialogue) return;" },
                new[] { Holder, EndNotifier, "BroadcastDialogueEnd(\"Dialogue ended\");" },
                new[] { Holder, EndBroadcaster, "BroadcastDialogueMessage(MSG_DIALOGUE_END);" },
                new[] { Holder, LegacyBroadcaster, "if (memberID != myID)" },
                new[] { Holder, LegacyBroadcaster, "SteamP2PManager.Instance?.SendDialogueMessage(memberID, message);" },
                // SyncSpeechBubble has no caller today (the ambient relay below is the live bubble sender; the deviation pins count it).
                new[] { Holder, BubbleNotifier, "SteamP2PManager.Instance?.SendDialogueBubble(speakerKey, text);" },
                new[] { Holder, AmbientNotifier, "SteamP2PManager.Instance?.SendDialogueBubble(speakerKey, text);" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                // Each writer writes exactly the fields the manifest names, and sends once.
                new[] { Transport, StartSender, "w.Write", "1" },
                new[] { Transport, StartSender, "BroadcastBinary", "1" },
                new[] { Transport, StartSender, "EP2PSend.k_EP2PSendReliable", "1" },
                new[] { Transport, AdvanceSender, "BroadcastBinary", "1" },
                new[] { Transport, AdvanceSender, "EP2PSend.k_EP2PSendReliable", "1" },
                new[] { Transport, EndSender, "BroadcastBinary", "1" },
                new[] { Transport, EndSender, "EP2PSend.k_EP2PSendReliable", "1" },
                new[] { Transport, ChoiceSender, "w.Write", "5" },
                new[] { Transport, ChoiceSender, "BroadcastBinary", "1" },
                new[] { Transport, ChoiceSender, "EP2PSend.k_EP2PSendReliable", "1" },
                new[] { Transport, OptionsSender, "w.Write", "4" },
                new[] { Transport, OptionsSender, "WriteAnswerVisualData", "1" },
                new[] { Transport, OptionsSender, "BroadcastBinary", "1" },
                new[] { Transport, OptionsSender, "EP2PSend.k_EP2PSendReliable", "1" },
                new[] { Transport, HoverSender, "w.Write", "1" },
                new[] { Transport, HoverSender, "BroadcastBinary", "1" },
                new[] { Transport, HoverSender, "EP2PSend.k_EP2PSendReliable", "1" },
                new[] { Transport, BubbleSender, "w.Write", "2" },
                new[] { Transport, BubbleSender, "BroadcastBinary", "1" },
                new[] { Transport, BubbleSender, "EP2PSend.k_EP2PSendReliable", "1" },
                new[] { Transport, BubbleClosedSender, "w.Write", "3" },
                new[] { Transport, BubbleClosedSender, "BroadcastBinary", "1" },
                new[] { Transport, BubbleClosedSender, "EP2PSend.k_EP2PSendReliable", "1" },
                new[] { Transport, AnswerWriter, "writer.Write", "15" },
                new[] { Transport, AnswerWriter, "WriteAnswerVisualData", "2" },
                new[] { Transport, LegacySender, "w.Write", "8" },
                new[] { Transport, LegacySender, "SendBinary", "5" },
                new[] { Transport, LegacySender, "EP2PSend.k_EP2PSendReliable", "5" },
                // The receiver has one case per opcode, and each reader reads exactly its fields.
                new[] { Holder, Receiver, "case Network.Op.", "7" },
                new[] { Holder, StartReader, "reader.ReadString", "1" },
                new[] { Holder, StartReader, "reader.Remaining", "1" },
                new[] { Holder, EmptyReader, "reader.Remaining", "1" },
                new[] { Holder, HoverReader, "reader.ReadInt32", "1" },
                new[] { Holder, BubbleReader, "reader.ReadString", "2" },
                new[] { Holder, BubbleReader, "reader.Remaining", "2" },
                new[] { Holder, BubbleReader, "reader.ReadByte", "1" },
                new[] { Holder, ChoiceReader, "reader.ReadUInt32", "1" },
                new[] { Holder, ChoiceReader, "reader.ReadUInt64", "2" },
                new[] { Holder, ChoiceReader, "reader.ReadInt32", "1" },
                new[] { Holder, ChoiceReader, "reader.ReadString", "1" },
                new[] { Holder, OptionsReader, "reader.ReadUInt32", "1" },
                new[] { Holder, OptionsReader, "reader.ReadUInt64", "1" },
                new[] { Holder, OptionsReader, "reader.ReadBool", "1" },
                new[] { Holder, OptionsReader, "reader.ReadByte", "1" },
                new[] { Holder, AnswerReader, "reader.ReadString", "8" },
                new[] { Holder, AnswerReader, "reader.ReadBool", "3" },
                new[] { Holder, AnswerReader, "reader.ReadInt32", "3" },
                new[] { Holder, AnswerReader, "reader.ReadByte", "1" },
                new[] { Holder, AnswerReader, "ReadAnswerVisualData", "2" },
                // The reader reads a child count for every answer and uses `multiple` only to choose the answer's type, so children are
                // accepted under a plain answer too (wider than the writer; a gate on `multiple` would raise this count).
                new[] { Holder, AnswerReader, "multiple", "2" },
                // Every handler of a frame that carries a sender's own dialogue asks for an admitted remote player once.
                new[] { Holder, StartHandler, "TryEnterRemoteActor", "1" },
                new[] { Holder, AdvanceHandler, "TryEnterRemoteActor", "1" },
                new[] { Holder, ChoiceHandler, "TryEnterRemoteActor", "1" },
                new[] { Holder, OptionsHandler, "TryEnterRemoteActor", "1" },
                new[] { Holder, EndHandler, "TryEnterRemoteActor", "1" },
                new[] { Holder, BubbleHandler, "TryEnterRemoteActor", "1" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // A frame with no body writes nothing and goes to nobody alone.
                new[] { Transport, AdvanceSender, "w.Write", "SendToHost", "SendBinary" },
                new[] { Transport, EndSender, "w.Write", "SendToHost", "SendBinary" },
                // The typed senders broadcast; none addresses the host alone or one member.
                new[] { Transport, StartSender, "SendToHost", "SendBinary" },
                new[] { Transport, ChoiceSender, "SendToHost", "SendBinary" },
                new[] { Transport, OptionsSender, "SendToHost", "SendBinary" },
                new[] { Transport, HoverSender, "SendToHost", "SendBinary" },
                new[] { Transport, BubbleSender, "SendToHost", "SendBinary" },
                // The legacy writer addresses one member at a time and never the host or the lobby.
                new[] { Transport, LegacySender, "SendToHost", "BroadcastBinary" },
                // A receiver never relays or answers: no handler or reader writes a dialogue frame.
                new[] { Holder, Receiver, "SendDialogueStart", "SendDialogueAdvance", "SendDialogueEnd", "SendDialogueChoice", "SendDialogueOptions", "SendDialogueHover", "SendDialogueBubble", "SendDialogueMessage", "BroadcastDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, StartHandler, "SendDialogueStart", "SendDialogueMessage", "BroadcastDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, AdvanceHandler, "SendDialogueAdvance", "SendDialogueMessage", "BroadcastDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, ChoiceHandler, "SendDialogueChoice", "SendDialogueMessage", "BroadcastDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, OptionsHandler, "SendDialogueOptions", "SendDialogueMessage", "BroadcastDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, HoverHandler, "SendDialogueHover", "SendDialogueMessage", "BroadcastDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, EndHandler, "SendDialogueEnd", "SendDialogueMessage", "BroadcastDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, BubbleHandler, "SendDialogueBubble", "SendDialogueMessage", "BroadcastDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, StartReader, "SendDialogueStart", "SendDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, ChoiceReader, "SendDialogueChoice", "SendDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" },
                new[] { Holder, OptionsReader, "SendDialogueOptions", "SendDialogueMessage", "BroadcastBinary", "SendBinary", "SendToHost" }
            },
            // file pins
            new[]
            {
                // The one dispatch case: all seven opcodes reach the one subscriber with the authenticated sender.
                new[] { Transport, "case Op.DialogueStart: case Op.DialogueAdvance: case Op.DialogueEnd: case Op.DialogueChoice: case Op.DialogueBubble: case Op.DialogueOptions: case Op.DialogueHover: OnDialogueMessage?.Invoke(senderID, reader.Op, reader); break;" },
                new[] { Transport, "internal const uint DialogueMenuLifetimeMagic = 0x314D4C44U;" },
                new[] { Transport, "internal const ulong MaximumDialogueMenuGeneration = 0x7FFFFFFFFFFFFFFFUL;" },
                // The receiver's own subscription to that one event.
                new[] { Holder, "SteamP2PManager.Instance.OnDialogueMessage += OnDialogueMessageReceived;" }
            },
            // transport members in SteamP2PManager.cs: the one event the dispatch case raises
            new[] { "public event Action<CSteamID, Op, MsgReader> OnDialogueMessage;" });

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
