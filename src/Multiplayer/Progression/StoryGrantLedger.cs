using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The running game's end of the campaign grant ledger for catalogued story
    /// grants: it turns a quest or task-milestone success into immutable
    /// personal-grant events of the campaign and delivers what those events owe
    /// the local character, with the receipt in the same character revision as the
    /// native mutation.
    /// <para>
    /// Only the host of a typed campaign records events: it reads the live head
    /// through the session-keyed enrollment and appends through
    /// <see cref="PersonalGrantProducer"/>, so the next checkpoint publishes the
    /// events and retires the pending appends. Delivery goes through
    /// <see cref="PersonalGrantCharacterTracker"/> and the character revision
    /// transaction: an event is delivered when the loaded save has reached the
    /// quest or milestone that recorded it, the item fits, and the native
    /// application (the catalogue's own grant leaf, which keeps the character's
    /// per-grant receipt) completes. A character that already holds that receipt
    /// adopts the event without a second grant, so the legacy path and this one
    /// can never give an item twice. Nothing here removes the legacy path: if the
    /// ledger cannot be reached, the legacy receipts alone decide, as before.
    /// </para>
    /// <para>
    /// Not covered: unique story tokens, which keep their own reconciliation. A
    /// personal reward source (the shared starter chest, claimed one unit at a time)
    /// records one event per claimed unit after the legacy allocation; the aggregate
    /// pre-unit receipt is adopted instead of granting a second item. The shared
    /// Gerry shovel records one campaign event whose occurrence is the adapter's own
    /// native receipt. Only the host records events. A client has no ledger of its
    /// own until a checkpoint replica reaches it; once its materialized slot names
    /// the campaign store it delivers what that replica owes to its own character
    /// and adopts by the native per-grant receipt, which the record body carries into
    /// the next checkpoint, while the host remains the only writer of ledger events.
    /// Every entry point is a no-op for a legacy save, never throws and never
    /// changes what the legacy path would do.
    /// </para>
    /// </summary>
    internal static partial class StoryGrantLedger
    {
        private const int DeliveriesPerPass = 64;
        private const int UnrecordedCapacity = 64;

        private sealed class Binding
        {
            internal SteamP2PManager Transport;
            internal ActorOperationSessionBinding Session;
            internal MainGame Game;
            internal GameSave Save;
            internal SaveSlotData Slot;
            internal string StoreRoot;
            internal Guid CampaignId;
            internal ulong Actor;
            internal ActorOperationSessionRole Role;
            internal PersonalGrantCharacterTracker Tracker;
        }

        private sealed class Pass
        {
            internal GameSave Save;
            internal WorldGameObject Player;
            internal Item Personal;
        }

        private sealed class PendingCutsceneGrant
        {
            internal Binding Binding;
            internal StoryGrantCutsceneFence Fence;
            internal PersonalGrantDeclaration Declaration;
        }

        private static readonly List<PersonalGrantDeclaration> unrecorded =
            new List<PersonalGrantDeclaration>();
        private static readonly List<PendingCutsceneGrant> unrecordedCutscenes =
            new List<PendingCutsceneGrant>();
        private static readonly HashSet<string> noted = new HashSet<string>(StringComparer.Ordinal);
        private static Binding binding;
        private static Pass pass;
        private static bool working;

        internal static void ResetSession()
        {
            binding = null;
            HostCheckpointClientGrantReceipts.Unregister();
            pass = null;
            working = false;
            unrecorded.Clear();
            unrecordedCutscenes.Clear();
            noted.Clear();
        }

        /// <summary>
        /// A quest succeeded: the host records its catalogued personal grants and
        /// delivers what is now due to its own character.
        /// </summary>
        internal static void OnQuestSucceeded(string questId)
        {
            if (string.IsNullOrEmpty(questId) || working) return;
            try
            {
                if (StoryCatalogRuntime.TryGetLedgerQuestGrants(questId,
                        out StoryCatalogPersonalItemGrant[] grants))
                    Record(questId, grants);
            }
            catch (Exception ex) { Note("quest", ex); }
        }

        /// <summary>
        /// A cutscene completed by a live transition: the host records its
        /// catalogued personal grants as immutable events of the campaign. The
        /// legacy allocation has already run, so the character's own receipt
        /// adopts the event instead of granting a second item.
        /// </summary>
        internal static StoryGrantCutsceneFence CaptureCutsceneCompletion(
            string scriptName)
        {
            if (string.IsNullOrEmpty(scriptName) ||
                !StoryCatalogRuntime.TryGetCutsceneForScript(scriptName,
                    out StoryCatalogCutscene cutscene) || cutscene == null ||
                !StoryCatalogRuntime.TryGetLedgerCutsceneGrants(cutscene.cutsceneId,
                    out StoryCatalogPersonalItemGrant[] grants) || grants.Length == 0)
                return null;
            try
            {
                if (!TryBind(out Binding bound) ||
                    bound.Role != ActorOperationSessionRole.Host ||
                    !TryCreateCurrentCutsceneFence(bound,
                        out StoryGrantCutsceneFence fence))
                    return null;
                return fence;
            }
            catch (Exception ex)
            {
                Note("cutscene capture", ex);
                return null;
            }
        }

        /// <summary>
        /// Captures the host campaign context for a live starter-source claim
        /// before its native inventory callbacks. A client or a legacy save has
        /// no typed context and keeps the legacy claim path without being rebound
        /// later to a different campaign.
        /// </summary>
        internal static StoryGrantCutsceneFence CaptureStarterClaimContext(
            WorldGameObject expectedPlayer)
        {
            if (expectedPlayer == null) return null;
            try
            {
                if (!TryBind(out Binding bound) ||
                    bound.Role != ActorOperationSessionRole.Host ||
                    !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out SteamIdCharacterHandle handle,
                        out WorldGameObject player,
                        out CharacterHandleFailure _) || handle == null ||
                    handle.SteamId != bound.Actor ||
                    !ReferenceEquals(player, expectedPlayer) ||
                    !TryCreateCurrentCutsceneFence(bound,
                        out StoryGrantCutsceneFence fence) || fence == null ||
                    !TryGetCapturedBinding(fence, out Binding stillBound) ||
                    !ReferenceEquals(stillBound, bound))
                    return null;
                return fence;
            }
            catch (Exception ex)
            {
                Note("starter capture", ex);
                return null;
            }
        }

        internal static void OnCutsceneCompleted(string cutsceneId,
            StoryGrantCutsceneFence captured)
        {
            if (string.IsNullOrEmpty(cutsceneId) || captured == null || working) return;
            try
            {
                if (StoryCatalogRuntime.TryGetLedgerCutsceneGrants(cutsceneId,
                        out StoryCatalogPersonalItemGrant[] grants))
                    RecordCutscene(cutsceneId, grants, captured);
            }
            catch (Exception ex) { Note("cutscene", ex); }
        }

        /// <summary>
        /// A host claimed units from a personal reward source: one immutable event
        /// per claimed unit, so the reward is campaign state instead of only this
        /// character's copy. The legacy allocation has already run for the units it
        /// could deliver; a unit it could not deliver stays owed and is delivered by
        /// the ledger once the character has room. Units already recorded are the
        /// same event and write nothing.
        /// </summary>
        internal static void OnStarterClaimed(string questId,
            IReadOnlyList<StoryCatalogPersonalItemGrant> unitGrants,
            StoryGrantCutsceneFence captured)
        {
            if (string.IsNullOrEmpty(questId) || unitGrants == null ||
                unitGrants.Count == 0 || captured == null || working)
                return;
            try
            {
                if (!TryGetCapturedBinding(captured, out Binding bound) ||
                    bound.Role != ActorOperationSessionRole.Host) return;
                var declarations = new List<PersonalGrantDeclaration>(unitGrants.Count);
                for (int i = 0; i < unitGrants.Count; i++)
                {
                    StoryCatalogPersonalItemGrant unit = unitGrants[i];
                    if (unit == null || unit.count != 1 ||
                        !StoryQuestItemPolicy.IsPersonalGrantItem(unit.itemId))
                        continue;
                    if (PersonalGrantDeclaration.TryCreate(questId, unit.receiptId,
                            unit.itemId, 1, out PersonalGrantDeclaration declaration))
                        declarations.Add(declaration);
                }
                if (declarations.Count == 0) return;
                working = true;
                try
                {
                    if (!TryGetCapturedBinding(captured, out Binding stillBound) ||
                        !ReferenceEquals(stillBound, bound))
                        return;
                    // Refused appends use the captured fence's retry lane. They
                    // are discarded if this actor/session/world/campaign ends;
                    // retries never bind to the next live context.
                    Append(bound, declarations, captured);
                    if (TryGetCapturedBinding(captured, out stillBound) &&
                        ReferenceEquals(stillBound, bound))
                        DeliverPass(bound);
                }
                finally { working = false; }
            }
            catch (Exception ex) { Note("starter", ex); }
        }

        /// <summary>
        /// Captures the authenticated host's typed campaign and native world before
        /// a Gerry-shovel drop-removal callback can replace them.
        /// </summary>
        internal static StoryGrantCutsceneFence CaptureSharedGerryShovelCollectionContext()
        {
            try
            {
                if (!TryBind(out Binding bound) ||
                    bound.Role != ActorOperationSessionRole.Host ||
                    !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out SteamIdCharacterHandle handle,
                        out WorldGameObject _, out CharacterHandleFailure _) ||
                    handle == null || handle.SteamId != bound.Actor ||
                    !TryCreateCurrentCutsceneFence(bound,
                        out StoryGrantCutsceneFence fence) || fence == null ||
                    !TryGetCapturedBinding(fence, out Binding stillBound) ||
                    !ReferenceEquals(stillBound, bound))
                    return null;
                return fence;
            }
            catch (Exception ex)
            {
                Note("shared-shovel capture", ex);
                return null;
            }
        }

        /// <summary>
        /// Records the shared Gerry shovel once as campaign grant state. The native
        /// adapter keeps the per-character receipt and item; this event makes the
        /// entitlement durable for absent or later characters. Repeated observations
        /// have the same occurrence identity and append no duplicate event.
        /// </summary>
        internal static void OnSharedGerryShovelCollected(
            StoryGrantCutsceneFence captured)
        {
            if (captured == null || working) return;
            try
            {
                if (!TryGetCapturedBinding(captured, out Binding bound)) return;
                var grant = new StoryCatalogPersonalItemGrant
                {
                    itemId = SharedGerryShovelGrantPolicy.ItemId,
                    count = SharedGerryShovelGrantPolicy.Count,
                    receiptId = SharedGerryShovelGrantPolicy.ReceiptId
                };
                Record(bound, SharedGerryShovelGrantPolicy.ProducerKey,
                    new[] { grant }, captured);
            }
            catch (Exception ex) { Note("shared-shovel", ex); }
        }

        /// <summary>
        /// Records again what the store refused earlier (while its world still stands)
        /// and delivers what the ledger owes the local character and the loaded save
        /// has reached: at world entry, after a join, and after each success.
        /// </summary>
        internal static void DeliverDue()
        {
            if (working) return;
            try
            {
                if (!TryBind(out Binding bound)) return;
                working = true;
                try
                {
                    RecordUnrecorded(bound);
                    DeliverPass(bound);
                }
                finally { working = false; }
            }
            catch (Exception ex) { Note("delivery", ex); }
        }

        /// <summary>
        /// The host checkpoint's seam for the local character's record: when this
        /// session tracks the character's grant transaction on that head, the
        /// receipts and the body are taken as one pair (see
        /// <see cref="PersonalGrantCharacterTracker.TryCaptureRecordParts"/>);
        /// otherwise the caller keeps the receipts the parent record carries.
        /// </summary>
        internal static PersonalGrantCaptureStatus TryCaptureRecordParts(
            CampaignRevisionReference head, ulong actorSteamId, ulong expectedRevision,
            byte[] parentCapsule, Func<bool> isCurrent, Func<byte[]> captureProfileBody,
            Func<byte[]> readCapturedBodyDigest,
            out CampaignCharacterCapsuleGrantReceipts receipts,
            out CampaignCharacterArtifactProjectionSection artifacts, out byte[] profileBody,
            out int unresolvedDeliveries, out string refusal)
        {
            receipts = null;
            artifacts = null;
            profileBody = null;
            unresolvedDeliveries = 0;
            refusal = string.Empty;
            Binding bound = binding;
            if (bound == null || bound.Actor != actorSteamId ||
                bound.Role != ActorOperationSessionRole.Host)
                return PersonalGrantCaptureStatus.NotTracked;
            try
            {
                PersonalGrantCaptureStatus status = bound.Tracker.TryCaptureRecordParts(head,
                    expectedRevision, parentCapsule, isCurrent, captureProfileBody,
                    readCapturedBodyDigest, out receipts, out artifacts, out profileBody,
                    out unresolvedDeliveries, out refusal);
                if (status == PersonalGrantCaptureStatus.Captured && unresolvedDeliveries > 0)
                    CoopMod.Logger.LogWarning("[StoryGrantLedger] " + unresolvedDeliveries +
                        " grant delivery(ies) are unresolved; the save goes ahead without " +
                        "their receipt and a later session may deliver them again.");
                return status;
            }
            catch (Exception ex)
            {
                Note("capture", ex);
                receipts = null;
                artifacts = null;
                profileBody = null;
                unresolvedDeliveries = 0;
                refusal = "the member's grant capture failed unexpectedly";
                return PersonalGrantCaptureStatus.Refused;
            }
        }

        // ------------------------------------------------------------------
        // Recording

        private static void Record(string producerKey, StoryCatalogPersonalItemGrant[] grants)
        {
            if (grants == null || grants.Length == 0 || !TryBind(out Binding bound)) return;
            Record(bound, producerKey, grants, null);
        }

        private static void RecordCutscene(string producerKey,
            StoryCatalogPersonalItemGrant[] grants, StoryGrantCutsceneFence captured)
        {
            if (grants == null || grants.Length == 0 || captured == null ||
                !TryGetCapturedBinding(captured, out Binding bound)) return;
            Record(bound, producerKey, grants, captured);
        }

        private static void Record(Binding bound, string producerKey,
            StoryCatalogPersonalItemGrant[] grants, StoryGrantCutsceneFence captured)
        {
            // Only the host records events. A client delivery binding exists only to
            // spend the ledger the replica already carries.
            if (bound.Role != ActorOperationSessionRole.Host) return;
            var declarations = new List<PersonalGrantDeclaration>();
            for (int i = 0; i < grants.Length; i++)
            {
                StoryCatalogPersonalItemGrant grant = grants[i];
                if (grant == null) continue;
                // A quest item is shared story state, held by the shared-token rule or by the
                // host's story record; it is never a personal event of the ledger.
                if (!StoryQuestItemPolicy.IsPersonalGrantItem(grant.itemId))
                {
                    NoteOnce("token:" + grant.itemId, "'" + grant.itemId +
                        "' is a shared story token and is not recorded as a personal grant");
                    continue;
                }
                if (PersonalGrantDeclaration.TryCreate(producerKey, grant.receiptId,
                        grant.itemId, grant.count, out PersonalGrantDeclaration declaration))
                    declarations.Add(declaration);
                else
                    NoteOnce("declaration:" + producerKey + ":" + grant.receiptId,
                        "grant '" + grant.receiptId + "' of '" + producerKey +
                        "' cannot be recorded as an event; the legacy receipt alone covers it");
            }
            if (declarations.Count == 0) return;

            working = true;
            try
            {
                if (captured == null)
                {
                    Append(bound, declarations);
                    DeliverPass(bound);
                }
                else if (TryGetCapturedBinding(captured, out Binding stillBound) &&
                    ReferenceEquals(bound, stillBound))
                {
                    Append(bound, declarations, captured);
                    if (TryGetCapturedBinding(captured, out stillBound) &&
                        ReferenceEquals(bound, stillBound))
                        DeliverPass(bound);
                }
            }
            finally { working = false; }
        }

        private static void RecordUnrecorded(Binding bound)
        {
            if (bound.Role != ActorOperationSessionRole.Host) return;
            if (unrecorded.Count != 0)
            {
                var again = new List<PersonalGrantDeclaration>();
                for (int i = 0; i < unrecorded.Count; i++)
                    if (IsReached(unrecorded[i].ProducerKey)) again.Add(unrecorded[i]);
                unrecorded.Clear();
                if (again.Count != 0) Append(bound, again);
            }

            if (unrecordedCutscenes.Count == 0) return;
            PendingCutsceneGrant[] pending = unrecordedCutscenes.ToArray();
            unrecordedCutscenes.Clear();
            for (int i = 0; i < pending.Length; i++)
            {
                PendingCutsceneGrant item = pending[i];
                if (item == null || item.Declaration == null || item.Fence == null ||
                    !ReferenceEquals(item.Binding, bound) ||
                    !TryGetCapturedBinding(item.Fence, out Binding capturedBound) ||
                    !ReferenceEquals(capturedBound, item.Binding))
                    continue;
                if (!IsReached(item.Declaration.ProducerKey))
                {
                    unrecordedCutscenes.Add(item);
                    continue;
                }
                Append(item.Binding,
                    new List<PersonalGrantDeclaration> { item.Declaration }, item.Fence);
            }
        }

        private static void Append(Binding bound, List<PersonalGrantDeclaration> declarations)
        {
            Append(bound, declarations, null);
        }

        private static void Append(Binding bound,
            List<PersonalGrantDeclaration> declarations,
            StoryGrantCutsceneFence captured)
        {
            Func<CampaignRevisionReference> readHead = captured == null
                ? ReadHead(bound)
                : ReadHead(bound, captured);
            PersonalGrantAppendReport report = null;
            Action append = () => PersonalGrantProducer.TryAppend(bound.StoreRoot,
                readHead, declarations, out report);
            if (captured == null)
                append();
            else if (!TryCreateCurrentCutsceneFence(bound,
                    out StoryGrantCutsceneFence current) ||
                !StoryGrantCutsceneFence.RunAppendIfCurrent(captured, current, append))
                return;
            if (report == null) return;
            for (int i = 0; i < report.Count; i++)
            {
                PersonalGrantAppendResult result = report.Get(i);
                if (result.Disposition != PersonalGrantAppendDisposition.Refused) continue;
                if (captured == null)
                {
                    if (unrecorded.Count < UnrecordedCapacity)
                        unrecorded.Add(result.Declaration);
                }
                else if (unrecordedCutscenes.Count < UnrecordedCapacity)
                {
                    unrecordedCutscenes.Add(new PendingCutsceneGrant
                    {
                        Binding = bound,
                        Fence = captured,
                        Declaration = result.Declaration
                    });
                }
                NoteOnce("append:" + result.Failure,
                    "a personal grant event was not recorded (" + result.Failure +
                    "); it is tried again at the next opportunity and the legacy receipt " +
                    "covers it meanwhile");
            }
            if (report.Appended > 0)
                CoopMod.Logger.LogInfo("[StoryGrantLedger] Recorded " + report.Appended +
                    " personal grant event(s) in the campaign ledger");
        }

        // ------------------------------------------------------------------
        // Delivery

        private static void DeliverPass(Binding bound)
        {
            if (SaveCutWriterGate.IsActive || SaveCutWriterGate.IsCheckpointHeld) return;
            if (!TryBeginPass(bound, out Pass current)) return;
            pass = current;
            try
            {
                if (!bound.Tracker.TryDeliverDue(DeliveriesPerPass,
                        out PersonalGrantDeliveryReport report))
                {
                    if (report != null && report.Status != PersonalGrantTrackerStatus.Busy)
                        NoteOnce("tracker:" + report.Status,
                            "the campaign ledger could not be used for the local character (" +
                            report.Status + "); the legacy receipts alone decide");
                    return;
                }
                if (report.Delivered > 0)
                    CoopMod.Logger.LogInfo("[StoryGrantLedger] Delivered " + report.Delivered +
                        " personal grant event(s) to the local character");
                if (report.UnresolvedDelivery)
                    NoteOnce("unresolved",
                        "a personal grant delivery is unresolved; it is not repeated this " +
                        "session and a save does not wait for it");
            }
            finally { pass = null; }
        }

        private static bool TryBeginPass(Binding bound, out Pass current)
        {
            current = null;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            if (!MainGame.game_started || MainGame.game_starting || game == null || save == null ||
                !ReferenceEquals(game, bound.Game) || !ReferenceEquals(save, bound.Save) ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle handle, out WorldGameObject player,
                    out CharacterHandleFailure _) || handle == null ||
                handle.SteamId != bound.Actor || player?.data == null)
                return false;
            current = new Pass { Save = save, Player = player, Personal = player.data };
            return true;
        }

        // The settlement fence of a delivery: the exact session, game, save and local
        // character the pass began with, a host world, and no stopped-save cut or
        // checkpoint in flight. It reads nothing from the store.
        private static bool IsPassCurrent()
        {
            Pass current = pass;
            Binding bound = binding;
            if (current == null || bound == null || SaveCutWriterGate.IsActive ||
                SaveCutWriterGate.IsCheckpointHeld)
                return false;
            try
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                if (online == null || !online.IsOnlineCoopEnabled ||
                    transport == null || !ReferenceEquals(transport, bound.Transport) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, bound.Session) ||
                    !MainGame.game_started || MainGame.game_starting ||
                    !ReferenceEquals(MainGame.me, bound.Game) ||
                    !ReferenceEquals(MainGame.me?.save, current.Save))
                    return false;
                bool hostNow = online.IsHost;
                if (bound.Role == ActorOperationSessionRole.Host)
                {
                    if (!hostNow || bound.Actor != bound.Session.HostSteamId) return false;
                }
                else if (hostNow || bound.Actor == bound.Session.HostSteamId) return false;
                return SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out SteamIdCharacterHandle handle, out WorldGameObject player,
                        out CharacterHandleFailure _) && handle != null &&
                    handle.SteamId == bound.Actor && ReferenceEquals(player, current.Player) &&
                    ReferenceEquals(player?.data, current.Personal);
            }
            catch (Exception) { return false; }
        }

        // The world's say over one owed event: a catalogue event whose recorded reward
        // decodes, whose quest or milestone the loaded save has reached, and that the
        // character either already holds or has room for. Anything else stays owed.
        private static bool IsDue(GrantEventRecord grant)
        {
            Pass current = pass;
            if (current == null || grant == null ||
                !string.Equals(grant.ProducerId, StoryPersonalGrantEvent.ProducerId,
                    StringComparison.Ordinal) ||
                !StoryPersonalGrantEvent.TryDecodeReward(grant, out string itemId, out int count,
                    out _) || !StoryQuestItemPolicy.IsPersonalGrantItem(itemId) ||
                !IsReached(grant.ProducerKey))
                return false;
            // A starter unit is also already received when the character holds the
            // pre-unit aggregate receipt of the legacy full allocation, and the shared
            // shovel when it holds the other receipt of that one reward and that receipt
            // proves delivery (LedgerGrantApplication.GetEquivalentReceipts): the event's
            // receipt is adopted without an item, even with no room to add one.
            if (HasGrantReceipt(current.Personal, grant)) return true;
            return current.Personal.CanAddItem(new Item(itemId, count), true, true);
        }

        private static bool HasGrantReceipt(Item personal, GrantEventRecord grant)
        {
            if (personal == null || grant == null) return false;
            if (personal.GetParam(grant.OccurrenceKey, 0f) >= 0.5f) return true;
            return LedgerGrantApplication.HoldsAnyReceipt(personal,
                LedgerGrantApplication.GetEquivalentReceipts(personal, grant.ProducerKey,
                    grant.OccurrenceKey));
        }

        private static bool IsReached(string producerKey)
        {
            GameSave save = MainGame.me?.save;
            if (save == null || string.IsNullOrEmpty(producerKey)) return false;
            // The shared shovel is produced by a world drop collection, not by
            // catalogue story state; the campaign event itself is the evidence.
            if (string.Equals(producerKey, SharedGerryShovelGrantPolicy.ProducerKey,
                    StringComparison.Ordinal))
                return true;
            if (StoryCatalogRuntime.IsKnownQuestId(producerKey))
                return save.quests?.IsQuestSucced(producerKey) == true;
            // A cutscene event is due only once this character's own loaded state
            // has reached the catalogued completion the legacy allocation used.
            if (StoryCatalogRuntime.TryGetCutscene(producerKey,
                    out StoryCatalogCutscene cutscene))
                return QuestSideEffectSync.IsCutscenePersonalGrantCompletionReached(cutscene);
            KnownNPCList knownNpcs = save.known_npcs;
            return knownNpcs != null && StoryCatalogRuntime.IsLedgerMilestoneReached(
                producerKey, knownNpcs.GetNPC);
        }

        // ------------------------------------------------------------------
        // The host's campaign and its tracker

        private static bool TryBind(out Binding bound)
        {
            bound = null;
            try
            {
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
                OnlineCoopManager online = OnlineCoopManager.Instance;
                MainGame game = MainGame.me;
                if (!MainGame.game_started || transport == null || session == null ||
                    online == null || !online.IsOnlineCoopEnabled || game == null ||
                    game.save == null || game.save_slot == null ||
                    session.LocalActorSteamId == 0UL)
                    return false;
                // The host records and delivers its own character. A client has no
                // ledger of its own until a checkpoint replica reaches it; once the
                // materialized slot names the campaign store it delivers from that
                // replica to its own character and never records an event.
                bool hostRole = session.Role == ActorOperationSessionRole.Host &&
                    online.IsHost && session.LocalActorSteamId == session.HostSteamId;
                bool clientRole = session.Role == ActorOperationSessionRole.Client &&
                    !online.IsHost && session.LocalActorSteamId != session.HostSteamId;
                if (!hostRole && !clientRole) return false;

                Binding existing = binding;
                if (existing != null && ReferenceEquals(existing.Transport, transport) &&
                    ReferenceEquals(existing.Session, session) &&
                    ReferenceEquals(existing.Game, game) &&
                    ReferenceEquals(existing.Save, game.save) &&
                    ReferenceEquals(existing.Slot, game.save_slot))
                {
                    bound = existing;
                    return true;
                }

                // The slot's receipt names the campaign's store. A game that was not
                // opened from a campaign checkpoint save has none and keeps the legacy
                // path alone.
                if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(game.save_slot,
                        PlatformSpecific.GetSaveFolder(),
                        out CheckpointNativeMaterializationReadReceipt receipt) ||
                    receipt == null || receipt.Record == null)
                    return false;

                var created = new Binding
                {
                    Transport = transport,
                    Session = session,
                    Game = game,
                    Save = game.save,
                    Slot = game.save_slot,
                    StoreRoot = CheckpointReplicaInstallStore.StoreRootPath(receipt.CatalogRoot,
                        receipt.StoreId),
                    CampaignId = receipt.CampaignId,
                    Actor = session.LocalActorSteamId,
                    Role = session.Role
                };
                var environment = new PersonalGrantDeliveryEnvironment(IsPassCurrent, IsDue,
                    (grant, itemId, count) => QuestSideEffectSync.TryApplyLedgerGrant(
                        grant.ProducerKey, grant.OccurrenceKey, itemId, count,
                        IsPassCurrent));
                if (!PersonalGrantCharacterTracker.TryCreate(created.Actor, created.StoreRoot,
                        session.Epoch, ReadHead(created),
                        PersonalGrantCharacterTracker.StoreRecordReader(created.StoreRoot,
                            CheckpointPublicationStore.DefaultFilesForAuxiliaryStores),
                        environment, out created.Tracker))
                    return false;
                if (created.Role == ActorOperationSessionRole.Host)
                {
                    // Member records are framed by the host. A client body carries its
                    // delivered receipts natively; the host decodes the profile body's
                    // receipt list when it frames that member's next revision and derives
                    // rows only from the one grant tip its checkpoint attempt already read
                    // for the parent head, binding them to that revision. A client never
                    // records and never frames.
                    HostCheckpointClientGrantReceipts.Register(
                        JoinerProfileManager.TryReadCheckpointBodyGrantReceipts);
                }
                binding = created;
                bound = created;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryGetCapturedBinding(StoryGrantCutsceneFence captured,
            out Binding bound)
        {
            bound = null;
            Binding currentBinding = binding;
            if (captured == null || currentBinding == null ||
                !TryCreateCurrentCutsceneFence(currentBinding,
                    out StoryGrantCutsceneFence current) || !captured.Matches(current))
                return false;
            bound = currentBinding;
            return true;
        }

        private static bool TryCreateCurrentCutsceneFence(Binding bound,
            out StoryGrantCutsceneFence fence)
        {
            fence = null;
            if (bound == null || !ReferenceEquals(binding, bound) ||
                bound.Transport == null || bound.Session == null || bound.Game == null ||
                bound.Save == null || bound.Slot == null || bound.Actor == 0UL ||
                bound.CampaignId == Guid.Empty)
                return false;

            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            MainGame game = MainGame.me;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ulong generation = transport?.ActiveWorldGenerationId ?? 0UL;
            if (!MainGame.game_started || MainGame.game_starting ||
                !ReferenceEquals(transport, bound.Transport) ||
                !ReferenceEquals(session, bound.Session) ||
                !ReferenceEquals(game, bound.Game) ||
                !ReferenceEquals(game?.save, bound.Save) ||
                !ReferenceEquals(game?.save_slot, bound.Slot) ||
                game?.world_root == null ||
                online == null || !online.IsOnlineCoopEnabled || !online.IsHost ||
                session == null ||
                lobby == null || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != bound.Actor ||
                session.LocalActorSteamId != session.HostSteamId || generation == 0UL ||
                !transport.IsActiveWorldGenerationCurrent(session, generation) ||
                !SteamP2PManager.IsExactCurrentLobbyOwner(
                    new Steamworks.CSteamID(bound.Actor)) ||
                !ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out ActorOperationSessionBinding liveSession,
                    out ActorOperationSessionFailure _) ||
                !ReferenceEquals(liveSession, session))
                return false;

            if (ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(
                    transport, session, out CampaignOperationBinding headBinding) !=
                    CampaignOperationBindingStatus.Bound || headBinding?.AdmittedHead == null ||
                headBinding.AdmittedHead.CampaignId != bound.CampaignId)
                return false;

            // The enrollment lookup above may cross a publication boundary. Close
            // capture with the same exact native and session identities that will
            // be carried through the cutscene callback.
            if (!ReferenceEquals(binding, bound) ||
                !ReferenceEquals(SteamP2PManager.ExistingInstance, transport) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(game.save, bound.Save) ||
                !ReferenceEquals(game.save_slot, bound.Slot) ||
                game.world_root == null || generation != transport.ActiveWorldGenerationId ||
                !transport.IsActiveWorldGenerationCurrent(session, generation) ||
                !ReferenceEquals(OnlineCoopManager.Instance, online) || !online.IsHost ||
                !ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out liveSession, out _) || !ReferenceEquals(liveSession, session) ||
                !SteamP2PManager.IsExactCurrentLobbyOwner(
                    new Steamworks.CSteamID(bound.Actor)))
                return false;

            fence = new StoryGrantCutsceneFence(bound, transport, session, game,
                bound.Save, bound.Slot, game.world_root, session.LocalActorSteamId,
                generation, headBinding.AdmittedHead.CampaignId);
            return true;
        }

        // The live head, read through the enrollment bound to this exact transport and
        // session each time it is asked; a replaced session or another campaign reads
        // as no head.
        private static Func<CampaignRevisionReference> ReadHead(Binding bound)
        {
            SteamP2PManager transport = bound.Transport;
            ActorOperationSessionBinding session = bound.Session;
            Guid campaignId = bound.CampaignId;
            return () =>
            {
                SteamP2PManager live = SteamP2PManager.ExistingInstance;
                if (live == null || !ReferenceEquals(live, transport) ||
                    !ReferenceEquals(live.WorldEntryAdmissionSession, session) ||
                    ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(live, session,
                        out CampaignOperationBinding head) != CampaignOperationBindingStatus.Bound ||
                    head == null)
                    return null;
                CampaignRevisionReference admitted = head.AdmittedHead;
                return admitted != null && admitted.CampaignId == campaignId ? admitted : null;
            };
        }

        private static Func<CampaignRevisionReference> ReadHead(Binding bound,
            StoryGrantCutsceneFence captured)
        {
            Func<CampaignRevisionReference> readBoundHead = ReadHead(bound);
            return () =>
            {
                if (!TryGetCapturedBinding(captured, out Binding current) ||
                    !ReferenceEquals(current, bound))
                    return null;
                CampaignRevisionReference head = readBoundHead();
                if (head == null || head.CampaignId != captured.CampaignId ||
                    !TryGetCapturedBinding(captured, out current) ||
                    !ReferenceEquals(current, bound))
                    return null;
                return head;
            };
        }

        // ------------------------------------------------------------------
        // Diagnostics

        private static void NoteOnce(string key, string message)
        {
            if (noted.Add(key))
                CoopMod.Logger.LogWarning("[StoryGrantLedger] " + message);
        }

        private static void Note(string step, Exception ex)
        {
            NoteOnce("fault:" + step + ":" + ex.GetType().Name,
                "the " + step + " step failed unexpectedly (" + ex.GetType().Name +
                "); the legacy path is unaffected");
        }
    }
}
