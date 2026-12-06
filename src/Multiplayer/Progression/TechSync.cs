using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class TechSync : SyncBehaviour
    {
        public static TechSync Instance => GetInstance<TechSync>();

        internal bool IsInstallingSnapshot => applyingSnapshot;

        private const string CraftUnlockPrefix = "craft:";
        private const string TechUnlockPrefix = "tech-unlock:";
        private const string TechRevealPrefix = "tech-reveal:";
        private const string TechPresentationPrefix = "tech-presentation:";
        private const string TutorialPresentationPrefix = "tutorial:";
        private const string PresentationAdvancePrefix = "presentation-advance:";
        private const string TechPresentationKind = "tech";
        private const string TutorialPresentationKind = "tutorial";
        private const int MaxTutorialIdLength = 128;
        private const float TechPresentationAggregationSeconds = 10f;

        protected override string LogPrefix => "[TechSync]";

        private static FieldInfo baseGuiOnHideField;
        private static FieldInfo tutorialOnClosedField;
        private bool sharedTechPopupOpen;
        private bool sharedTutorialOpen;
        private bool sharedTechGateAdvanced;
        private bool sharedTutorialGateAdvanced;
        // What a peer's acknowledgement may commit against. Every popup open
        // records a new gate: the presentation lifecycle, the transport's
        // active native world generation, the save that was current then and
        // the popup's ID. The game re-opens the same window object for the next
        // popup, so the window cannot tell two popups apart; the ID does, and
        // the lifecycle, world and save tell a popup of this lifecycle from one
        // that outlived a world or save change.
        private PresentationGate sharedTechGate;
        private PresentationGate sharedTutorialGate;
        // Replaced by every sync enable and disable (ResetPresentationState).
        private object presentationLifecycle = new object();
        private readonly LaneObserver outdatedAdvances = new LaneObserver();
        // The dialogue-end check that belongs to a shared popup's close. It is
        // keyed by the popup ID, not by the frame: the check may run in a later
        // frame than the close. See PresentationCloseGuard.
        private PresentationCloseGuard techCloseGuard;
        private PresentationCloseGuard tutorialCloseGuard;
        private bool finishDialogueAfterLocalTutorialHide;
        private bool applyingUnlockEvent;
        private bool applyingRemoteTechPresentation;
        private bool applyingRemoteTutorialPresentation;
        // Set just before the game opens a tutorial window, read by the opens
        // that share it. A window this player has seen before is a replay.
        private string openingTutorialId;
        private bool openingTutorialIsReplay;
        private bool remoteTechPresentationActive;
        private bool sharedTechAggregatesUnlocks;
        private float techPresentationAggregationUntil;
        private string sharedTechId = string.Empty;
        private bool sharedTechReveal;
        private bool sharedTechPseudo;

        // A popup is identified by its ID (TechPresentationPopupId), its
        // lifecycle, its world generation and its save. The ID is the one a
        // tech-presentation frame carried, or the one this game computed for a
        // popup it opened itself.
        private sealed class PresentationGate
        {
            internal object Lifecycle;
            internal ulong WorldGenerationId;
            internal GameSave Save;
            internal string PopupId;
        }

        // The close guard for one shared popup close. The close records it with
        // the popup's ID; the next dialogue-end check of that window takes it
        // once. Each close replaces the guard of its kind (none for a close that
        // is not shared), each open of the kind clears it, and a presentation
        // reset clears it. So it suppresses only the check that belongs to the
        // close it was recorded for, in the same frame or a later one.
        private sealed class PresentationCloseGuard
        {
            internal BaseGUI Window;
            internal object Lifecycle;
            internal string PopupId;
            internal bool Suppress;
        }

        // Per lifecycle, how many popups of each kind and content id this game
        // has opened. A local open takes the next count, so two machines that
        // open the same popup in step compute the same ID.
        private readonly Dictionary<string, int> presentationOpenCounts =
            new Dictionary<string, int>(StringComparer.Ordinal);
        private const int MaximumTrackedPresentationOpens = 256;
        // The popup ID a tech-presentation frame carries, set only while that
        // frame opens its popup.
        private string remotePresentationPopupId;

        /// <summary>
        /// Acknowledgements stopped because the popup's lifecycle, world
        /// generation or save was no longer current when they arrived or while
        /// they were being applied.
        /// </summary>
        internal int OutdatedAdvanceCount => outdatedAdvances.Count;

        protected override void OnSyncEnabled()
        {
            ResetObservedTechUnlocks();
            ResetFishingRecipeUnlocks();
            ResetSnapshotSchedule();
            ResetPresentationState();
            ResetEventObservers();
            outdatedAdvances.Reset();
        }

        protected override void OnSyncDisabled()
        {
            ResetObservedTechUnlocks();
            ResetFishingRecipeUnlocks();
            ResetPresentationState();
        }

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnTechSyncReceived -= OnTechSyncReceived;
                SteamP2PManager.Instance.OnTechSyncReceived += OnTechSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnTechSyncReceived -= OnTechSyncReceived;
            }
        }
        private void OnTechSyncReceived(CSteamID senderID, byte[] payload)
        {
            if (payload == null || payload.Length == 0) return;
            if (payload[0] == TechSnapshotCodec.Version)
            {
                ReceiveSnapshot(senderID, payload);
                return;
            }
            // The text event lane remains a separate compatibility boundary.
            // Never reinterpret legacy binary snapshots as progression events.
            if (payload.Length > MaxLegacyEventBytes ||
                !CanReceiveLegacyEventFrom(senderID)) return;

            string asText = null;
            try { asText = System.Text.Encoding.UTF8.GetString(payload); } catch { }

            // The inventory admits the text. A text that starts with no row is
            // refused here, before any state changes. The row's sender rule
            // and identifier bound then apply, and its kind picks the handler.
            TechLegacyEventLaneRow row = TechLegacyEventLane.MatchAdmitted(asText);
            if (row == null) return;
            // The host alone announces a confirmation. Any other peer's frame of
            // that kind decides nothing and is noted once per peer per session.
            if (row.Sender == TechLegacySender.HostOnly && !IsAuthoritativeHost(senderID))
            {
                NoteAdvanceFromNonHost(senderID);
                return;
            }
            if (!LegacySenderRuleAdmits(row, senderID)) return;
            string body = asText.Substring(row.Prefix.Length);

            switch (row.Kind)
            {
                case TechLegacyEventKind.FishingRecipe:
                    ReceiveFishingRecipeUnlock(senderID, payload);
                    return;
                case TechLegacyEventKind.CraftUnlock:
                    if (row.BoundsIdentifier && !string.IsNullOrEmpty(body) &&
                        !TechLegacyEventLane.IsBoundedIdentifier(body))
                    {
                        // The text lane admits 16 KiB, but the technology snapshot
                        // cannot encode an identifier above its string bound. Once
                        // such an id is in unlocked_crafts every later host capture
                        // fails closed, so it must never get there. The id itself is
                        // left out of the log: it is the oversized input.
                        CoopMod.Logger.LogWarning(
                            $"{LogPrefix} Refused craft unlock event: id is not a well-formed identifier of at most " +
                            $"{TechLegacyEventLane.MaximumIdentifierBytes} UTF-8 bytes ({body.Length} characters)");
                        return;
                    }
                    HandleCraftUnlockEvent(senderID, body);
                    return;
                case TechLegacyEventKind.TechUnlock:
                    HandleTechUnlockEvent(senderID, body);
                    return;
                case TechLegacyEventKind.TechReveal:
                    HandleTechRevealEvent(senderID, body);
                    return;
                case TechLegacyEventKind.TechPresentation:
                    HandleTechPresentation(body);
                    return;
                case TechLegacyEventKind.TutorialPresentation:
                    HandleTutorialPresentation(body);
                    return;
                case TechLegacyEventKind.PresentationAdvance:
                    HandlePresentationAdvance(senderID, body);
                    return;
                default:
                    return;
            }
        }

        private void HandleCraftUnlockEvent(CSteamID senderID, string craftId)
        {
            // The identifier bound was applied by the dispatcher, from the row.
            if (string.IsNullOrEmpty(craftId)) return;
            if (MainGame.me?.save == null) return;
            if (!IsRealCraftDefinition(craftId))
            {
                // Every unlock a native script or a technology makes names a
                // craft the game defines, so another id never came from a real
                // sender and never enters the unlocked list.
                NoteRefusedCraft(senderID, craftId);
                return;
            }

            if (MainGame.me.save.unlocked_crafts != null && MainGame.me.save.unlocked_crafts.Contains(craftId))
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Craft already unlocked: {craftId}");
                return;
            }

            applyingUnlockEvent = true;
            try
            {
                MainGame.me.save.UnlockCraft(craftId);
            }
            finally
            {
                applyingUnlockEvent = false;
            }
            RefreshTechDependentState();
            if (sharedTechPopupOpen ||
                GUIElements.me?.tech_dialog?.is_shown == true ||
                IsTechPresentationAggregationActive)
            {
                // A remotely applied tech can grant extra crafts from its apply
                // script after the aggregate popup has closed. Apply the state,
                // but do not present the same unlock a second time.
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Applied craft unlock without redundant popup during aggregate tech presentation: {craftId}");
            }
            else
            {
                ShowBlueprintPopup(craftId);
            }
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied craft unlock event: {craftId}");
        }

        private void HandleTechUnlockEvent(CSteamID sender, string techId)
        {
            // A notification is not permission for every observer to execute
            // ApplyTech/FlowScript. Clients install only the host's full state.
            if (!IsHost)
            {
                QueueObservedTechUnlock(sender, techId);
                return;
            }
            var save = MainGame.me?.save;
            if (string.IsNullOrEmpty(techId) || save == null)
                return;

            if (save.unlocked_techs != null &&
                save.unlocked_techs.Contains(techId))
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Tech already unlocked: {techId}");
                // Reconfirm a duplicate request without repeating native work.
                if (!ReferenceEquals(MainGame.me?.save, save) || !IsHost || !IsSyncEnabled || !IsOnline) return;
                MarkDirty();
                BroadcastTechUnlock(techId);
                return;
            }

            TechDefinition tech = GameBalance.me?.GetDataOrNull<TechDefinition>(techId);
            if (tech == null)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Cannot apply unknown tech unlock: {techId}");
                return;
            }

            if (!ReferenceEquals(MainGame.me?.save, save) || !IsHost || !IsSyncEnabled || !IsOnline) return;
            // Observe first: a story script can unlock a technology without its
            // parents, so a missing parent is counted and logged, and the unlock
            // still applies. The price is the sender's own, so none is checked.
            ObserveTechPrerequisites(sender, tech, save);
            applyingUnlockEvent = true;
            applyingRemoteTechPresentation = true;
            remoteTechPresentationActive = true;
            try
            {
                save.UnlockTech(techId);
            }
            finally
            {
                applyingUnlockEvent = false;
                applyingRemoteTechPresentation = false;
            }

            if (!ReferenceEquals(MainGame.me?.save, save)) return;
            if (!IsHost || !IsSyncEnabled || !IsOnline) return;
            Func<bool> hostCurrent = () => ReferenceEquals(MainGame.me?.save, save) &&
                IsHost && IsSyncEnabled && IsOnline;
            MarkDirty();
            BroadcastTechUnlock(techId);
            if (!hostCurrent()) return;
            RefreshTechDependentState(hostCurrent);
            if (!hostCurrent()) return;
            // The actual commit can arrive after its presentation was opened or
            // dismissed. Apply state, but do not reopen/reset that observer UI.
            if (HasPresentedRemoteUnlock(save, techId))
            {
                remoteTechPresentationActive = sharedTechPopupOpen;
                return;
            }
            applyingRemoteTechPresentation = true;
            try
            {
                GUIElements.me?.tech_dialog?.Open(
                    tech,
                    null,
                    true,
                    false,
                    false,
                    true);
            }
            finally
            {
                applyingRemoteTechPresentation = false;
            }
            remoteTechPresentationActive = sharedTechPopupOpen;
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied tech unlock event and popup: {techId}");
        }

        private void HandleTechPresentation(string payload)
        {
            if (string.IsNullOrEmpty(payload) || MainGame.me?.save == null)
                return;

            // flags|base64(tech id)|popup id. Base64 has no separator, so the
            // frame has exactly three fields. A frame without a well-formed
            // popup ID for its technology presents nothing.
            string[] fields = payload.Split('|');
            if (fields.Length != 3)
                return;

            string presentationFlags = fields[0];
            if (presentationFlags.Length < 1 ||
                presentationFlags.Length > 2 ||
                (presentationFlags[0] != '0' &&
                 presentationFlags[0] != '1') ||
                (presentationFlags.Length > 1 &&
                 presentationFlags[1] != '0' &&
                 presentationFlags[1] != '1'))
            {
                return;
            }

            bool revealTech = presentationFlags[0] == '1';
            bool showTechTreeAfter =
                presentationFlags.Length > 1 &&
                presentationFlags[1] == '1';
            string techId;
            try
            {
                techId = Encoding.UTF8.GetString(Convert.FromBase64String(fields[1]));
            }
            catch
            {
                return;
            }

            // The ID must name this frame's technology; any other popup ID is
            // refused before the frame can change anything.
            string popupKind;
            int popupOpenCount;
            string popupContentId;
            if (!TechPresentationPopupId.TryParse(fields[2], out popupKind, out popupOpenCount, out popupContentId) ||
                !string.Equals(popupKind, TechPresentationKind, StringComparison.Ordinal) ||
                !string.Equals(popupContentId, techId, StringComparison.Ordinal))
            {
                return;
            }

            TechDefinition tech = GameBalance.me?.GetDataOrNull<TechDefinition>(techId);
            if (tech == null)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Cannot present unknown tech unlock: {techId}");
                return;
            }

            if (sharedTechPopupOpen &&
                string.Equals(sharedTechId, techId, StringComparison.Ordinal))
            {
                return;
            }

            var save = MainGame.me.save;
            var popup = GUIElements.me?.tech_dialog;
            if (popup == null) return;
            ExtendTechPresentationAggregationWindow();
            applyingRemoteTechPresentation = true;
            remotePresentationPopupId = fields[2];
            remoteTechPresentationActive = true;
            try
            {
                // Opening is not confirmation. The owning native popup commits
                // the unlock/reveal, then publishes it on the state event lane.
                // A pseudo observer has neither a native mutation nor a Flow
                // callback, even when it acknowledges before the owner.
                popup.Open(tech, null, true, false, showTechTreeAfter, true);
                if (!revealTech && ReferenceEquals(MainGame.me?.save, save))
                    RememberPresentedRemoteUnlock(save, techId);
            }
            finally
            {
                applyingRemoteTechPresentation = false;
                remotePresentationPopupId = null;
            }
            remoteTechPresentationActive = sharedTechPopupOpen;

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Displayed synchronized tech presentation: {techId} " +
                $"(show_tree_after={showTechTreeAfter})");
        }

        internal void BroadcastCraftUnlock(string craftId)
        {
            if (!IsSyncEnabled ||
                !IsOnline ||
                string.IsNullOrEmpty(craftId))
                return;

            if (applyingUnlockEvent ||
                applyingRemoteTechPresentation ||
                remoteTechPresentationActive ||
                IsTechPresentationAggregationActive)
            {
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Suppressed craft event covered by aggregate tech presentation: {craftId}");
                return;
            }

            SteamP2PManager.Instance?.BroadcastTechSyncUnlock(
                Encoding.UTF8.GetBytes(CraftUnlockPrefix + craftId));
            CoopMod.Logger.LogInfo($"{LogPrefix} Broadcast craft unlock event: {craftId}");
        }

        internal void BroadcastTechUnlock(string techId)
        {
            if (applyingUnlockEvent || !IsSyncEnabled || !IsOnline || string.IsNullOrEmpty(techId))
                return;

            // A later host snapshot can temporarily replace optimistic client
            // membership. Keep the local commit's no-popup hint independently
            // so its host echo does not reopen a popup for the initiating actor.
            var save = MainGame.me?.save;
            if (!IsHost && save?.unlocked_techs?.Contains(techId) == true)
                RememberPresentedRemoteUnlock(save, techId);
            SteamP2PManager.Instance?.BroadcastTechSyncUnlock(
                Encoding.UTF8.GetBytes(TechUnlockPrefix + techId));
            CoopMod.Logger.LogInfo($"{LogPrefix} Broadcast tech unlock event: {techId}");
        }

        private void ShowBlueprintPopup(string craftId)
        {
            try
            {
                TechDefinition techDef = BuildBlueprintTechDefinition(craftId);
                if (techDef == null) return;

                GUIElements.me?.tech_dialog?.Open(techDef, null, true, false, false, true);
                CoopMod.Logger.LogInfo($"{LogPrefix} Showed blueprint popup for craft: {craftId}");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogDebug($"{LogPrefix} Could not show popup for craft '{craftId}': {ex.Message}");
            }
        }
        private static TechDefinition BuildBlueprintTechDefinition(string craftId)
        {
            if (string.IsNullOrEmpty(craftId) || GameBalance.me == null)
                return null;

            // Object/build crafts are stored as ObjectCraftDefinition. Querying only
            // CraftDefinition returns null for entries such as the donkey picture
            // blueprint, which previously skipped the client's popup.
            CraftDefinition craftDef = GameBalance.me.GetDataOrNull<CraftDefinition>(craftId)
                                    ?? GameBalance.me.GetDataOrNull<ObjectCraftDefinition>(craftId);

            string labelId = craftId;
            if (craftDef?.output != null)
            {
                foreach (Item item in craftDef.output)
                {
                    if (item != null && item.id != "r" && item.id != "g" && item.id != "b")
                    {
                        labelId = item.id;
                        break;
                    }
                }
            }

            var techDef = new TechDefinition
            {
                id = labelId,
                price = new GameRes()
            };
            techDef.crafts.Add(craftId);
            return techDef;
        }

        partial void ClassifyTutorialReplay(string tutorialId, ref bool replay);

        /// <summary>
        /// Called just before the game opens a tutorial window. User decision
        /// 12-04: a tutorial opens for everyone together once; when a player
        /// triggers it again (talking to Gerry again replays the grave digging
        /// one), it opens only for that player. The game marks each window on
        /// the player who saw it, also when another player's open showed it.
        /// </summary>
        internal void NoteTutorialOpening(string tutorialId)
        {
            bool replay = false;
            if (!applyingRemoteTutorialPresentation && !string.IsNullOrEmpty(tutorialId))
                ClassifyTutorialReplay(tutorialId, ref replay);
            openingTutorialId = tutorialId;
            openingTutorialIsReplay = replay;
        }

        /// <summary>True while the window being opened is one this player has seen before.</summary>
        internal bool IsLocalTutorialReplay(string tutorialId) =>
            openingTutorialIsReplay && !string.IsNullOrEmpty(tutorialId) &&
            string.Equals(openingTutorialId, tutorialId, StringComparison.Ordinal);

        internal void BroadcastTutorialPresentation(string tutorialId)
        {
            if (!IsSyncEnabled ||
                !IsOnline ||
                applyingRemoteTutorialPresentation ||
                string.IsNullOrEmpty(tutorialId))
                return;

            // These are opened manually from the pause menu rather than granted by
            // shared story progression.
            if (tutorialId == "controls" || tutorialId == "controls_pc")
                return;

            if (IsLocalTutorialReplay(tutorialId))
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Kept replayed tutorial local: {tutorialId}");
                return;
            }

            SteamP2PManager.Instance?.BroadcastTechSyncUnlock(
                Encoding.UTF8.GetBytes(TutorialPresentationPrefix + tutorialId));
            CoopMod.Logger.LogInfo($"{LogPrefix} Broadcast tutorial presentation: {tutorialId}");
        }

        private void HandleTutorialPresentation(string tutorialId)
        {
            if (string.IsNullOrEmpty(tutorialId) || tutorialId.Length > MaxTutorialIdLength)
                return;

            TutorialGUI tutorial = GUIElements.me?.tutorial;
            if (tutorial == null)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Cannot show remote tutorial '{tutorialId}' - TutorialGUI unavailable");
                return;
            }

            applyingRemoteTutorialPresentation = true;
            try
            {
                tutorial.Open(tutorialId, null);
            }
            finally
            {
                applyingRemoteTutorialPresentation = false;
            }
            CoopMod.Logger.LogInfo($"{LogPrefix} Showed synchronized tutorial: {tutorialId}");
        }

        internal void NotifyTechPopupOpened(
            TechDefinition tech,
            bool forcedUnlock,
            bool revealTech,
            bool showTechTreeAfter,
            bool pseudoTech)
        {
            // Any open of this kind ends the previous popup's close guard.
            techCloseGuard = null;
            if (!IsSyncEnabled || !IsOnline || !forcedUnlock)
                return;

            sharedTechPopupOpen = true;
            sharedTechId = tech?.id ?? string.Empty;
            sharedTechReveal = revealTech;
            sharedTechPseudo = pseudoTech;
            sharedTechAggregatesUnlocks =
                !pseudoTech || applyingRemoteTechPresentation;
            sharedTechGateAdvanced = false;
            // Every open takes the next count, also a remote one, so the counts
            // of two machines stay in step. A remote open keeps the ID its frame
            // carried, never the local count.
            string localPopupId = NextLocalPresentationPopupId(TechPresentationKind, sharedTechId);
            string popupId = applyingRemoteTechPresentation ? remotePresentationPopupId : localPopupId;
            sharedTechGate = CapturePresentationGate(popupId);
            if (sharedTechAggregatesUnlocks)
            {
                ExtendTechPresentationAggregationWindow();
            }

            if (!pseudoTech &&
                !applyingRemoteTechPresentation &&
                !string.IsNullOrEmpty(sharedTechId))
            {
                if (popupId == null)
                {
                    // Without an ID a peer could not match the acknowledgement,
                    // so no frame is sent. The local popup still opens.
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Did not broadcast tech presentation: no popup id for {sharedTechId}");
                    return;
                }

                string encodedId = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(sharedTechId));
                SteamP2PManager.Instance?.BroadcastTechSyncUnlock(
                    Encoding.UTF8.GetBytes(
                        TechPresentationPrefix +
                        (revealTech ? "1" : "0") +
                        (showTechTreeAfter ? "1|" : "0|") +
                        encodedId + "|" + popupId));
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Broadcast tech presentation: {sharedTechId} " +
                    $"(show_tree_after={showTechTreeAfter})");
            }
        }

        // The next popup ID for a local open of this kind and content id in the
        // current lifecycle, or null when none can be formed (no content id, an
        // ID above the bound, or too many distinct ids this lifecycle).
        private string NextLocalPresentationPopupId(string presentationKind, string contentId)
        {
            if (string.IsNullOrEmpty(contentId)) return null;

            string key = presentationKind + "|" + contentId;
            int opened;
            if (!presentationOpenCounts.TryGetValue(key, out opened))
            {
                if (presentationOpenCounts.Count >= MaximumTrackedPresentationOpens) return null;
                opened = 0;
            }
            if (opened >= TechPresentationPopupId.MaximumOpenCount) return null;

            opened++;
            presentationOpenCounts[key] = opened;
            string popupId;
            return TechPresentationPopupId.TryFormat(presentationKind, contentId, opened, out popupId)
                ? popupId
                : null;
        }

        internal void NotifyTutorialPopupOpened(string tutorialId)
        {
            // Any open of this kind ends the previous popup's close guard.
            tutorialCloseGuard = null;
            if (!IsSyncEnabled || !IsOnline || string.IsNullOrEmpty(tutorialId))
                return;

            if (tutorialId == "controls" || tutorialId == "controls_pc")
                return;

            // A replay kept on this machine is no shared popup. It takes an id
            // no shared open reaches, so every machine's open count for this
            // tutorial stays in step, and its close confirms nothing; the id
            // only keeps the close guard that holds the dialogue for the
            // FlowScript callback.
            bool localReplay = IsLocalTutorialReplay(tutorialId);
            string popupId = null;
            if (localReplay)
            {
                TechPresentationPopupId.TryFormat(
                    TutorialPresentationKind,
                    tutorialId,
                    TechPresentationPopupId.MaximumOpenCount,
                    out popupId);
            }
            else
            {
                popupId = NextLocalPresentationPopupId(TutorialPresentationKind, tutorialId);
            }

            sharedTutorialOpen = true;
            sharedTutorialGateAdvanced = localReplay;
            sharedTutorialGate = CapturePresentationGate(popupId);
            finishDialogueAfterLocalTutorialHide = false;
        }

        internal void NotifyPresentationClosing(BaseGUI gui)
        {
            // A close of either window replaces that window's guard first, so a
            // close that is not shared, or that happens while sync is off, leaves
            // no guard for a later check to take.
            if (gui is TechUnlockDialogGUI) techCloseGuard = null;
            else if (gui is TutorialGUI) tutorialCloseGuard = null;

            if (!IsSyncEnabled || !IsOnline || gui == null)
                return;

            if (gui is TechUnlockDialogGUI && sharedTechPopupOpen)
            {
                if (sharedTechAggregatesUnlocks)
                {
                    ExtendTechPresentationAggregationWindow();
                }
                bool gateWasAlreadyAdvanced = sharedTechGateAdvanced;
                sharedTechPopupOpen = false;
                remoteTechPresentationActive = false;
                techCloseGuard = NewCloseGuard(gui, sharedTechGate, !IsHost || gateWasAlreadyAdvanced);
                AdvancePresentationGateIfFirst(TechPresentationKind, sharedTechGate, ref sharedTechGateAdvanced);
                return;
            }

            if (gui is TutorialGUI && sharedTutorialOpen)
            {
                sharedTutorialOpen = false;
                // TutorialGUI invokes its FlowScript callback after BaseGUI.Hide
                // returns. Always suppress the generic BaseGUI dialogue-end check
                // and evaluate the completed callback from TutorialGUI.Hide's
                // concrete postfix instead. Either peer may own the FlowScript;
                // host-only completion leaves a client-owned interaction locked.
                tutorialCloseGuard = NewCloseGuard(gui, sharedTutorialGate, true);
                finishDialogueAfterLocalTutorialHide = true;
                AdvancePresentationGateIfFirst(TutorialPresentationKind, sharedTutorialGate, ref sharedTutorialGateAdvanced);
            }
        }

        internal void NotifyTutorialPopupHidden()
        {
            if (!finishDialogueAfterLocalTutorialHide)
                return;

            finishDialogueAfterLocalTutorialHide = false;
            TryFinishDialogueAfterLocalPresentation(null);
        }

        internal bool ShouldSuppressDialogueEndForPresentation(BaseGUI gui)
        {
            if (gui is TechUnlockDialogGUI)
                return TakeCloseGuard(ref techCloseGuard, gui);

            if (gui is TutorialGUI)
                return TakeCloseGuard(ref tutorialCloseGuard, gui);

            return false;
        }

        // The guard for a shared popup's close, or null when the close is not
        // shared or has no popup ID to match. A popup with no ID is not guarded,
        // because nothing identifies its close.
        private PresentationCloseGuard NewCloseGuard(BaseGUI window, PresentationGate gate, bool suppress)
        {
            if (gate?.PopupId == null)
                return null;

            return new PresentationCloseGuard
            {
                Window = window,
                Lifecycle = presentationLifecycle,
                PopupId = gate.PopupId,
                Suppress = suppress
            };
        }

        // Consumes the guard. The first check after a close takes it whether or
        // not it suppresses, so a second check of the same close is never
        // suppressed. Only a guard recorded for this window, under the current
        // lifecycle, suppresses.
        private bool TakeCloseGuard(ref PresentationCloseGuard guard, BaseGUI window)
        {
            PresentationCloseGuard taken = guard;
            guard = null;
            return taken != null &&
                   taken.Suppress &&
                   ReferenceEquals(taken.Window, window) &&
                   ReferenceEquals(taken.Lifecycle, presentationLifecycle) &&
                   taken.PopupId != null;
        }

        // The sender rule of an inventory row. Both kinds need a remote peer of
        // this session; a member-only exchange's receiver checks its session,
        // actor and role. A row with no answer admits nothing.
        private bool LegacySenderRuleAdmits(TechLegacyEventLaneRow row, CSteamID sender)
        {
            switch (row.Sender)
            {
                case TechLegacySender.AnyPeer:
                case TechLegacySender.MemberOnly:
                    return IsExpectedRemotePeer(sender);
                case TechLegacySender.HostOnly:
                    return IsAuthoritativeHost(sender);
                default:
                    return false;
            }
        }

        private void AdvancePresentationGateIfFirst(
            string presentationKind, PresentationGate gate, ref bool gateAdvanced)
        {
            if (gateAdvanced)
                return;

            gateAdvanced = true;
            // A popup that outlived its lifecycle, world generation or save
            // closes for this player only. The acknowledgement names a kind,
            // not a popup, so a peer would take it for whichever popup of that
            // kind it has open now.
            if (!IsPresentationWorldCurrent(gate))
            {
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Closed an outdated {presentationKind} popup without a shared acknowledgement");
                return;
            }

            // A popup with no ID cannot be matched by the host, so nothing is
            // confirmed or announced for it.
            if (gate.PopupId == null)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Closed a {presentationKind} popup with no popup id without a shared confirmation");
                return;
            }

            // A member asks the host to confirm the popup it closed. The host
            // decides the same question for its own close, here, and announces it.
            if (!IsHost)
            {
                SendPopupConfirmation(presentationKind, gate.PopupId);
                return;
            }

            AnnouncePresentationAdvance(presentationKind, gate.PopupId);
        }

        // A member's confirmation: one request on the host command route with a
        // fresh intent. Nothing is applied here; the host's announcement applies it.
        // A send that cannot start leaves the popup closed and changes nothing else.
        private void SendPopupConfirmation(string presentationKind, string popupId)
        {
            if (!TechPopupConfirmSend.TrySendMemberConfirmation(presentationKind, popupId, out string reason))
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Shared {presentationKind} popup not confirmed: {reason}");
                return;
            }

            CoopMod.Logger.LogInfo($"{LogPrefix} Sent confirmation of shared {presentationKind} popup to the host");
        }

        // The host's announcement of a confirmation it committed, to every machine.
        private void AnnouncePresentationAdvance(string presentationKind, string popupId)
        {
            SteamP2PManager.Instance?.BroadcastTechSyncUnlock(
                Encoding.UTF8.GetBytes(PresentationAdvancePrefix + presentationKind + "|" + popupId));
            CoopMod.Logger.LogInfo($"{LogPrefix} Announced confirmed shared presentation: {presentationKind}");
        }

        // The host's test of a member's confirmation, and of its own: the popup
        // of this kind and ID is open here, its gate holds, and no confirmation
        // has advanced it yet. Only the host answers.
        internal bool IsPopupConfirmable(string presentationKind, string popupId)
        {
            if (!IsHost || !IsSyncEnabled || !IsOnline)
                return false;

            bool tech = presentationKind == TechPresentationKind;
            if (!tech && presentationKind != TutorialPresentationKind)
                return false;

            PresentationGate gate = tech ? sharedTechGate : sharedTutorialGate;
            // An open popup whose world no longer holds is counted as outdated, as an
            // acknowledgement is, and confirms nothing.
            bool open = tech ? sharedTechPopupOpen : sharedTutorialOpen;
            if (!open)
            {
                NoteUnmatchedConfirmation(presentationKind);
                return false;
            }

            if (!IsPresentationWorldCurrent(gate))
            {
                NoteOutdatedAdvance(presentationKind, "on arrival");
                return false;
            }

            return TechPopupConfirmRule.Accepts(
                tech ? sharedTechPopupOpen : sharedTutorialOpen,
                gate?.PopupId,
                tech ? sharedTechGateAdvanced : sharedTutorialGateAdvanced,
                IsPresentationWorldCurrent(gate),
                popupId);
        }

        // The host commits a member's confirmation once: the popup is marked
        // confirmed, the confirmation is announced to every machine, and the
        // host's local callback runs once, as an accepted acknowledgement does.
        internal void ApplyHostPopupConfirmation(string presentationKind, string popupId)
        {
            HandlePopupConfirmationCommit(presentationKind, popupId);
        }

        private void HandlePopupConfirmationCommit(string presentationKind, string popupId)
        {
            if (presentationKind == TechPresentationKind) sharedTechGateAdvanced = true;
            else sharedTutorialGateAdvanced = true;

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Confirmed a member's shared {presentationKind} popup; local popup remains open");
            // The announcement goes out after the commit and before the callback, so
            // a popup the callback chains is announced after this one, not before it.
            // A commit that a native unlock stops is withdrawn before the callback is
            // reached, and then nothing is announced.
            InvokeAndClearLocalPresentationCallback(presentationKind,
                () => AnnouncePresentationAdvance(presentationKind, popupId));
        }

        // kind|popup id. Only an acknowledgement for the popup of this kind that
        // is open here, by its ID, can advance it. A kind-only body, a malformed
        // ID or a body of another shape is refused; one for another popup is
        // counted as unmatched. Neither changes any popup state.
        private void HandlePresentationAdvance(CSteamID senderID, string body)
        {
            string presentationKind;
            string popupId;
            if (!TechPresentationPopupId.TryParseAdvance(body, out presentationKind, out popupId))
            {
                NoteRefusedAdvance(senderID, body);
                return;
            }

            if (presentationKind != TechPresentationKind &&
                presentationKind != TutorialPresentationKind)
            {
                // A real sender names one of the two popups it closed.
                NoteRefusedAdvance(senderID, presentationKind);
                return;
            }

            // The announcement is the host's (the receiver checked the sender). An
            // ID that is not the open popup's ID is for an earlier popup, or for one
            // this game never opened: it is counted and commits nothing. The
            // announcement of this machine's own confirmation finds its popup
            // closed and already confirmed, and is ignored without a count.
            if (!TechPresentationPopupId.Matches(OpenPresentationPopupId(presentationKind), popupId))
            {
                if (IsAlreadyConfirmedClosedPopup(presentationKind, popupId))
                    return;
                ObserveUnmatchedAdvance(senderID, presentationKind);
                return;
            }

            if (presentationKind == TechPresentationKind)
            {
                if (sharedTechGateAdvanced)
                    return;

                // Only an acknowledgement for the popup opened under the
                // current lifecycle, world generation and save is accepted. A
                // refused one leaves the flag, the native callback and the
                // local close untouched, so the local player's own close
                // still commits the unlock.
                if (!IsPresentationAdvanceAccepted(TechPresentationKind))
                    return;

                sharedTechGateAdvanced = true;
                CoopMod.Logger.LogInfo($"{LogPrefix} Remote player acknowledged blueprint popup; local popup remains open");
                InvokeAndClearLocalPresentationCallback(TechPresentationKind);
                return;
            }

            if (presentationKind == TutorialPresentationKind)
            {
                if (sharedTutorialGateAdvanced)
                    return;

                if (!IsPresentationAdvanceAccepted(TutorialPresentationKind))
                    return;

                sharedTutorialGateAdvanced = true;
                CoopMod.Logger.LogInfo($"{LogPrefix} Remote player acknowledged tutorial; local tutorial remains open");
                InvokeAndClearLocalPresentationCallback(TutorialPresentationKind);
            }
        }

        private bool IsAlreadyConfirmedClosedPopup(string presentationKind, string popupId)
        {
            bool tech = presentationKind == TechPresentationKind;
            PresentationGate gate = tech ? sharedTechGate : sharedTutorialGate;
            return !(tech ? sharedTechPopupOpen : sharedTutorialOpen) &&
                   (tech ? sharedTechGateAdvanced : sharedTutorialGateAdvanced) &&
                   gate != null &&
                   TechPresentationPopupId.Matches(gate.PopupId, popupId);
        }

        private void InvokeAndClearLocalPresentationCallback(string presentationKind, Action beforeCallback = null)
        {
            try
            {
                GJCommons.VoidDelegate callback = null;
                PresentationGate gate = presentationKind == TechPresentationKind
                    ? sharedTechGate
                    : sharedTutorialGate;

                if (presentationKind == TechPresentationKind && sharedTechPopupOpen)
                {
                    // Nothing is committed for a popup that outlived its
                    // lifecycle, world generation or save.
                    if (!IsPresentationWorldCurrent(gate))
                    {
                        WithdrawOutdatedAdvance(presentationKind, gate, "before the unlock");
                        return;
                    }

                    ApplyPendingLocalTechUnlock();

                    // The unlock can run native scripts that end the lifecycle
                    // or replace the save or the world. The callback is read
                    // and cleared only while the gate still holds; otherwise it
                    // stays in place and the popup is no longer marked
                    // acknowledged, so the local close runs and publishes it.
                    if (!IsPresentationWorldCurrent(gate))
                    {
                        WithdrawOutdatedAdvance(presentationKind, gate, "after the unlock");
                        return;
                    }

                    // The unlock re-opened the window for another popup. The
                    // callback now on the window is that popup's, not this one's.
                    if (!IsSamePresentation(gate, presentationKind))
                    {
                        CoopMod.Logger.LogInfo(
                            $"{LogPrefix} The acknowledged {presentationKind} popup was replaced during its unlock; " +
                            "the callback stays with the popup that replaced it");
                        return;
                    }

                    if (baseGuiOnHideField == null)
                    {
                        baseGuiOnHideField = typeof(BaseGUI).GetField(
                            "_on_hide",
                            BindingFlags.Instance | BindingFlags.NonPublic);
                    }

                    TechUnlockDialogGUI popup = GUIElements.me?.tech_dialog;
                    if (popup != null && baseGuiOnHideField != null)
                    {
                        callback = baseGuiOnHideField.GetValue(popup) as GJCommons.VoidDelegate;
                        baseGuiOnHideField.SetValue(popup, null);
                    }
                }
                else if (presentationKind == TutorialPresentationKind && sharedTutorialOpen)
                {
                    if (!IsPresentationWorldCurrent(gate))
                    {
                        WithdrawOutdatedAdvance(presentationKind, gate, "before the callback");
                        return;
                    }

                    if (tutorialOnClosedField == null)
                    {
                        tutorialOnClosedField = typeof(TutorialGUI).GetField(
                            "_on_closed",
                            BindingFlags.Instance | BindingFlags.NonPublic);
                    }

                    TutorialGUI tutorial = GUIElements.me?.tutorial;
                    if (tutorial != null && tutorialOnClosedField != null)
                    {
                        callback = tutorialOnClosedField.GetValue(tutorial) as GJCommons.VoidDelegate;
                        tutorialOnClosedField.SetValue(tutorial, null);
                    }
                }

                if (callback == null)
                {
                    // Observer-side synchronized popups intentionally have no
                    // FlowScript callback. Only the canonical peer advances.
                    beforeCallback?.Invoke();
                    return;
                }

                beforeCallback?.Invoke();
                callback();
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Advanced local {presentationKind} gate without closing its local popup");

                // The callback is native game code: it can end the lifecycle or
                // replace the save or the world. The dialogue is finished only
                // for the popup that was acknowledged, while its world holds.
                if (!IsPresentationWorldCurrent(gate))
                {
                    NoteOutdatedAdvance(presentationKind, "after the callback");
                    return;
                }

                // The callback is also how the game chains popups: the next
                // flow node re-opens the same window object, which records a
                // new gate. That is ordinary flow, and the shared dialogue
                // stays open for the popup that is showing now.
                if (!IsSamePresentation(gate, presentationKind))
                {
                    CoopMod.Logger.LogInfo(
                        $"{LogPrefix} The {presentationKind} callback opened the next popup; the shared dialogue stays open for it");
                    return;
                }

                TryFinishDialogueAfterLocalPresentation(
                    presentationKind == TechPresentationKind
                        ? (BaseGUI)GUIElements.me?.tech_dialog
                        : GUIElements.me?.tutorial);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Failed to advance local {presentationKind} gate: {ex.Message}");
            }
        }

        private void ApplyPendingLocalTechUnlock()
        {
            if (sharedTechPseudo ||
                string.IsNullOrEmpty(sharedTechId) ||
                MainGame.me?.save == null)
            {
                return;
            }

            var save = MainGame.me.save;
            PresentationGate gate = sharedTechGate;
            string techId = sharedTechId;
            bool reveal = sharedTechReveal;
            ExtendTechPresentationAggregationWindow();
            applyingUnlockEvent = true;
            try
            {
                if (reveal)
                {
                    save.RevealHiddenTech(techId);
                }
                else if (save.unlocked_techs == null ||
                         !save.unlocked_techs.Contains(techId))
                {
                    save.UnlockTech(techId);
                }
            }
            finally
            {
                applyingUnlockEvent = false;
            }
            // The native unlock can run scripts that end the lifecycle or
            // replace the save or the world; publish only while they hold. A
            // popup that the unlock merely re-opened is still published: the
            // unlock ran here under the current lifecycle, world and save, and
            // unpublished it would be reverted by the next host snapshot.
            if (!ReferenceEquals(MainGame.me?.save, save) ||
                !IsPresentationWorldCurrent(gate))
            {
                return;
            }
            // The native postfix was suppressed while advancing this local
            // owner on a remote acknowledgement. Publish the completed state
            // explicitly; observers no longer pre-apply it when opening UI.
            if (reveal) BroadcastTechReveal(save, techId);
            else if (save.unlocked_techs?.Contains(techId) == true)
                BroadcastTechUnlock(techId);
            RefreshTechDependentState(() => IsPresentationWorldCurrent(gate));
        }

        private PresentationGate CapturePresentationGate(string popupId)
        {
            // The active world generation, not the sync sequence lease: the
            // lease also needs the world-entry attempt, which is revoked for the
            // rest of the session when a player of the starting roster leaves
            // or is lost, although the world itself is unchanged.
            return new PresentationGate
            {
                Lifecycle = presentationLifecycle,
                WorldGenerationId = SteamP2PManager.Instance?.ActiveWorldGenerationId ?? 0UL,
                Save = MainGame.me?.save,
                PopupId = popupId
            };
        }

        // The ID of the popup of this kind that is open here, or null when none
        // is open. Only this ID can be acknowledged.
        private string OpenPresentationPopupId(string presentationKind)
        {
            if (presentationKind == TechPresentationKind)
                return sharedTechPopupOpen ? sharedTechGate?.PopupId : null;
            return sharedTutorialOpen ? sharedTutorialGate?.PopupId : null;
        }

        // Read-only observation of the ID the recorded gate holds, open or
        // closed. The tests use it to address an acknowledgement.
        internal string RecordedPresentationPopupId(string presentationKind)
        {
            return presentationKind == TechPresentationKind
                ? sharedTechGate?.PopupId
                : sharedTutorialGate?.PopupId;
        }

        // The popup's world still holds: sync is on, and the presentation
        // lifecycle, the active native world generation and the save are the
        // ones the popup opened under. A popup opened with no active world
        // generation or no save is never current. The generation query reads
        // the native roots, so the identity comparisons come after it.
        private bool IsPresentationWorldCurrent(PresentationGate gate)
        {
            return gate != null &&
                   gate.Save != null &&
                   IsSyncEnabled &&
                   IsOnline &&
                   SteamP2PManager.Instance?.IsActiveWorldGenerationIdCurrent(gate.WorldGenerationId) == true &&
                   ReferenceEquals(presentationLifecycle, gate.Lifecycle) &&
                   ReferenceEquals(MainGame.me?.save, gate.Save);
        }

        // The popup of this kind that this game last opened is still the one
        // the gate was recorded for: the same popup ID, lifecycle, world
        // generation and save. Every open records a new gate with a new ID, also
        // when the game re-opens the same window object, and a sync reset drops it.
        private bool IsSamePresentation(PresentationGate gate, string presentationKind)
        {
            PresentationGate current = presentationKind == TechPresentationKind ? sharedTechGate : sharedTutorialGate;
            return gate != null &&
                   current != null &&
                   TechPresentationPopupId.Matches(gate.PopupId, current.PopupId) &&
                   ReferenceEquals(gate.Lifecycle, current.Lifecycle) &&
                   gate.WorldGenerationId == current.WorldGenerationId &&
                   ReferenceEquals(gate.Save, current.Save);
        }

        // True when the acknowledged popup is open here and its world still
        // holds. An acknowledgement for a popup that is not open was counted
        // as unmatched and commits nothing; one for a popup whose world no
        // longer holds is counted as outdated. Neither changes any popup state.
        private bool IsPresentationAdvanceAccepted(string presentationKind)
        {
            bool tech = presentationKind == TechPresentationKind;
            if (!(tech ? sharedTechPopupOpen : sharedTutorialOpen))
                return false;

            if (IsPresentationWorldCurrent(tech ? sharedTechGate : sharedTutorialGate))
                return true;

            NoteOutdatedAdvance(presentationKind, "on arrival");
            return false;
        }

        // An acknowledgement that was accepted on arrival and then stopped
        // before the native callback was taken. The popup is no longer marked
        // acknowledged: left marked, the local player's own close would be
        // suppressed as a duplicate of an unlock that was never published.
        private void WithdrawOutdatedAdvance(
            string presentationKind, PresentationGate gate, string stage)
        {
            if (IsSamePresentation(gate, presentationKind))
            {
                if (presentationKind == TechPresentationKind) sharedTechGateAdvanced = false;
                else sharedTutorialGateAdvanced = false;
            }

            NoteOutdatedAdvance(presentationKind, stage);
        }

        private void NoteOutdatedAdvance(string presentationKind, string stage)
        {
            if (!outdatedAdvances.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Stopped presentation advance '{presentationKind}' ({stage}): the popup is no " +
                $"longer the one opened under the current sync lifecycle, world generation and save; any " +
                $"callback not yet run stays with the local popup (stale advances so far: {outdatedAdvances.Count})");
        }

        internal void NotifyTechUnlockStarting(string techId)
        {
            if (!sharedTechPopupOpen ||
                !sharedTechAggregatesUnlocks ||
                string.IsNullOrEmpty(techId) ||
                !string.Equals(sharedTechId, techId, StringComparison.Ordinal))
            {
                return;
            }

            ExtendTechPresentationAggregationWindow();
        }

        internal bool ShouldSuppressDuplicateSharedTechUnlock(string techId)
        {
            if (!IsSyncEnabled ||
                !IsOnline ||
                !sharedTechPopupOpen ||
                !sharedTechGateAdvanced ||
                sharedTechPseudo ||
                string.IsNullOrEmpty(techId) ||
                !string.Equals(sharedTechId, techId, StringComparison.Ordinal) ||
                MainGame.me?.save?.unlocked_techs == null ||
                !MainGame.me.save.unlocked_techs.Contains(techId))
            {
                return false;
            }

            ExtendTechPresentationAggregationWindow();
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Suppressed duplicate shared tech execution after remote acknowledgement: {techId}");
            return true;
        }

        private bool IsTechPresentationAggregationActive =>
            Time.realtimeSinceStartup < techPresentationAggregationUntil;

        private void ExtendTechPresentationAggregationWindow()
        {
            techPresentationAggregationUntil =
                Time.realtimeSinceStartup + TechPresentationAggregationSeconds;
        }

        private void TryFinishDialogueAfterLocalPresentation(BaseGUI ignoredPresentation)
        {
            if (DialogueSync.Instance?.IsInSyncedDialogue != true)
                return;

            var playerCharacter = MainGame.me?.player_char;
            if (playerCharacter == null || !playerCharacter.control_enabled)
                return;

            if (SpeechBubbleGUI.all != null && SpeechBubbleGUI.all.Count > 0)
                return;

            if (BaseGUI.opened_windows != null)
            {
                foreach (BaseGUI gui in BaseGUI.opened_windows)
                {
                    if (gui != null && gui != ignoredPresentation && gui.is_shown)
                        return;
                }
            }

            DialogueSync.Instance.NotifyDialogueEnd();
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Local presentation callback completed the shared dialogue");
        }

        private static bool IsExpectedRemotePeer(CSteamID senderID)
        {
            var onlineCoop = OnlineCoopManager.Instance;
            return onlineCoop != null &&
                   onlineCoop.IsOnlineCoopEnabled &&
                   onlineCoop.IsRemotePlayer(senderID);
        }

        private void ResetPresentationState()
        {
            ResetPresentedRemoteUnlocks();
            sharedTechPopupOpen = false;
            sharedTutorialOpen = false;
            sharedTechGateAdvanced = false;
            sharedTutorialGateAdvanced = false;
            sharedTechGate = null;
            sharedTutorialGate = null;
            presentationOpenCounts.Clear();
            remotePresentationPopupId = null;
            presentationLifecycle = new object();
            techCloseGuard = null;
            tutorialCloseGuard = null;
            finishDialogueAfterLocalTutorialHide = false;
            applyingRemoteTechPresentation = false;
            applyingRemoteTutorialPresentation = false;
            remoteTechPresentationActive = false;
            sharedTechAggregatesUnlocks = false;
            techPresentationAggregationUntil = 0f;
            sharedTechId = string.Empty;
            sharedTechReveal = false;
            sharedTechPseudo = false;
        }
        private void RefreshTechDependentState()
            => RefreshTechDependentState(null);

        private void RefreshTechDependentState(Func<bool> isStillCurrent)
        {
            var save = MainGame.me?.save;
            try
            {
                if (isStillCurrent != null && !isStillCurrent()) return;
                var allObjects = WGORegistry.Instance?.SnapshotAll() ?? MainGame.me?.GetListOfWorldObjects();
                if (allObjects != null)
                {
                    for (int i = 0; i < allObjects.Count; i++)
                    {
                        if (isStillCurrent != null && !isStillCurrent()) return;
                        var wgo = allObjects[i];
                        if (wgo?.components?.craft != null)
                        {
                            wgo.components.craft.FillCraftsList();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug($"{LogPrefix} Error refreshing craft lists: {ex.Message}");
            }
            if (isStillCurrent == null || isStillCurrent())
                RefreshOpenTechTree(save);
        }
    }
}
