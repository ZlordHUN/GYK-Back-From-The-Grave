using System;
using System.Security.Cryptography;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        // Implemented in JoinerProfileManager.ReceivedSourceDiagnostics.cs,
        // which the source-linked harnesses do not compile; there the call
        // compiles away and the reason stays without its detail.
        static partial void DescribeReceivedSourceLifetimeEnd(
            TypedCheckpointCustody head, ref string detail);

        /// <summary>
        /// Immutable facts copied only from a real promoted native startup
        /// receipt. This object intentionally outlives the short startup
        /// attempt and receipt phases; its own current check is rooted in the
        /// retained admitted source and live world/session/actor references.
        /// </summary>
        private sealed class ActiveCampaignEnrollmentFacts
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly NativeStartupReceipt Receipt;
            internal readonly NativeStartupEntryAdmission Entry;
            internal readonly object ActiveWorldCustody;
            internal readonly TypedCheckpointCustody AdmittedHead;
            internal readonly CampaignRevisionReference AdmittedReference;
            internal readonly WorldGenerationNativeRoots Roots;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly SteamP2PManager Transport;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly SaveSlotData Slot;
            internal readonly object WorldRoot;
            internal readonly Item InstalledItem;
            internal readonly GameRes InstalledParameters;
            internal readonly PlayerComponent InstalledComponent;
            internal readonly WorldGameObject InstalledPlayer;
            internal readonly BaseCharacterComponent InstalledCharacterControl;
            internal readonly ulong ActorSteamId;
            internal readonly ulong WorldGenerationId;
            internal readonly ulong CharacterSessionGeneration;
            internal readonly CharacterHandleContinuation Preparation;
            internal readonly SteamIdCharacterHandle CharacterHandle;

            internal ActiveCampaignEnrollmentFacts(NativeStartupReceipt receipt)
            {
                Receipt = receipt;
                Entry = receipt.Entry;
                Owner = Entry.Owner;
                ActiveWorldCustody = Entry.ActiveWorldCustody;
                AdmittedHead = Entry.SelectedHead;
                AdmittedReference = Entry.SelectedReference;
                Roots = Entry.WorldRoots;
                Session = Entry.ActorSession;
                Transport = Entry.Transport;
                Game = Entry.Game;
                Save = Entry.Save;
                Slot = Entry.Slot;
                WorldRoot = Entry.WorldRoot;
                InstalledItem = receipt.InstalledItem;
                InstalledParameters = receipt.InstalledParameters;
                InstalledComponent = receipt.PromotedComponent;
                InstalledPlayer = receipt.PromotedPlayer;
                InstalledCharacterControl =
                    receipt.PromotedPlayer?.components?.character;
                ActorSteamId = Entry.LocalActorSteamId;
                WorldGenerationId = Entry.WorldEntryAttempt.WorldGenerationId;
                CharacterSessionGeneration = Entry.CharacterSessionGeneration;
                Preparation = Entry.Preparation;
                CharacterHandle = Entry.CharacterHandle;
            }
        }

        /// <summary>
        /// Captures an enrollment input only from the exact private receipt
        /// after it has promoted the selected actor's own Item into Game.player.
        /// This is the one point that still requires original startup-attempt
        /// freshness. Later lifetime checks deliberately do not.
        /// </summary>
        internal bool TryCaptureActiveCampaignEnrollmentFacts(
            object opaqueReceipt, out object opaqueFacts)
        {
            opaqueFacts = null;
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase) !=
                    NativeStartupReceiptPhase.SpawnPromoted ||
                !IsNativeStartupPreIntroReady(receipt))
                return false;

            var facts = new ActiveCampaignEnrollmentFacts(receipt);
            if (!IsActiveCampaignEnrollmentFactsCurrent(facts) ||
                !IsNativeStartupPreIntroReady(receipt))
                return false;
            opaqueFacts = facts;
            return IsActiveCampaignEnrollmentFactsCurrent(opaqueFacts);
        }

        /// <summary>
        /// Live validation for an already sealed own-install row. It retains
        /// the original typed source lifetime while ignoring later committed
        /// head advancement and newer per-peer load attempts in the same
        /// session/world generation.
        /// </summary>
        internal bool IsActiveCampaignEnrollmentFactsCurrent(object opaqueFacts)
        {
            if (!(opaqueFacts is ActiveCampaignEnrollmentFacts facts) ||
                !ReferenceEquals(facts.Owner, this) ||
                !IsPassiveActiveCampaignEnrollmentFactsCurrent(facts) ||
                !SteamManager.Initialized)
                return false;

            ulong localActor;
            try { localActor = SteamUser.GetSteamID().m_SteamID; }
            catch (Exception) { return false; }
            if (localActor != facts.ActorSteamId ||
                !facts.Transport.IsCurrentWorldEntryAdmissionSession(facts.Session))
                return false;

            // Steam/session validation can synchronously re-enter the load
            // path. The final fence uses only the captured identities and
            // callback-free promoted-source lifetime check.
            return IsPassiveActiveCampaignEnrollmentFactsCurrent(facts) &&
                SteamManager.Initialized;
        }

        /// <summary>
        /// Carries an enrolled source across a new late-join world-entry cycle
        /// only when the new attempt belongs to the same admitted session and
        /// promoted world generation. This is a one-time transition check; the
        /// original enrollment lifetime itself does not follow later attempts.
        /// </summary>
        internal bool IsActiveCampaignEnrollmentFactsCurrentForAttempt(
            object opaqueFacts, GameLoadSync loadSync, object cycle,
            WorldEntryLoadAttempt attempt)
        {
            if (!(opaqueFacts is ActiveCampaignEnrollmentFacts facts) ||
                !ReferenceEquals(facts.Owner, this) || loadSync == null ||
                cycle == null || attempt == null ||
                (attempt.IsNewGame && !IsNativeBootstrapEntrantEnrollmentAttempt(
                    facts, attempt)) ||
                attempt.WorldGenerationId != facts.WorldGenerationId ||
                !attempt.MatchesSession(facts.Session) ||
                !ReferenceEquals(facts.Entry.LoadSync, loadSync))
                return false;

            // The full active check may query Steam and re-enter pair setup.
            // Everything below it is callback-free and tied to the requested
            // successor pair, so a callback cannot bless a later pair.
            if (!IsActiveCampaignEnrollmentFactsCurrent(facts)) return false;

            return ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                loadSync.OwnsNativeWorldEntryCycle(cycle, attempt) &&
                ReferenceEquals(SteamP2PManager.Instance, facts.Transport) &&
                ReferenceEquals(facts.Transport.WorldEntryAdmissionSession,
                    facts.Session) &&
                ReferenceEquals(facts.Transport.ActiveWorldEntryAttempt,
                    attempt) &&
                attempt.WorldGenerationId == facts.WorldGenerationId &&
                attempt.MatchesSession(facts.Session) &&
                IsPassiveActiveCampaignEnrollmentFactsCurrent(facts);
        }

        // A new-game entrant's own-install belongs to its exact admitting
        // attempt only; it is never carried to another attempt.
        private static bool IsNativeBootstrapEntrantEnrollmentAttempt(
            ActiveCampaignEnrollmentFacts facts, WorldEntryLoadAttempt attempt) =>
            facts.Entry != null && ReferenceEquals(attempt, facts.Entry.WorldEntryAttempt) &&
            facts.Entry.BootstrapH2Reference != null &&
            facts.Entry.BootstrapH2Reference.Equals(facts.AdmittedReference);

        internal bool IsActiveCampaignEnrollmentFactsBoundToSession(
            object opaqueFacts, SteamP2PManager transport,
            ActorOperationSessionBinding session) =>
            opaqueFacts is ActiveCampaignEnrollmentFacts facts &&
            ReferenceEquals(facts.Owner, this) &&
            ReferenceEquals(facts.Transport, transport) &&
            ReferenceEquals(facts.Session, session);

        internal void RetireActiveCampaignEnrollmentBinding(
            object opaqueFacts, object exactRegistration)
        {
            if (opaqueFacts is ActiveCampaignEnrollmentFacts facts &&
                ReferenceEquals(facts.Owner, this) &&
                ReferenceEquals(facts.Entry.Owner, this))
                facts.Entry.LoadSync?.RetireNativeStartupEnrollmentBinding(
                    exactRegistration);
        }

        /// <summary>
        /// Callback-free final closure tying the immutable enrollment facts
        /// back to the exact private startup receipt and its short phase.
        /// </summary>
        internal bool IsPassiveActiveCampaignEnrollmentReceiptCurrent(
            object opaqueFacts, object opaqueReceipt,
            bool allowCompletedReceipt)
        {
            if (!(opaqueFacts is ActiveCampaignEnrollmentFacts facts) ||
                !(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(facts.Owner, this) ||
                !ReferenceEquals(facts.Receipt, receipt) ||
                !ReferenceEquals(receipt.Entry, facts.Entry) ||
                !ReferenceEquals(receipt.InstalledItem, facts.InstalledItem) ||
                !ReferenceEquals(receipt.InstalledParameters,
                    facts.InstalledParameters) ||
                !ReferenceEquals(receipt.PromotedComponent,
                    facts.InstalledComponent) ||
                !ReferenceEquals(receipt.PromotedPlayer,
                    facts.InstalledPlayer))
                return false;

            NativeStartupReceiptPhase phase =
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase);
            if (phase != NativeStartupReceiptPhase.SpawnPromoted &&
                phase != NativeStartupReceiptPhase.TailCompleting &&
                !(allowCompletedReceipt &&
                  phase == NativeStartupReceiptPhase.TailCompleted))
                return false;

            return IsPassiveActiveCampaignEnrollmentFactsCurrent(facts) &&
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase) ==
                    phase;
        }

        internal bool TryGetPassiveActiveCampaignEnrollmentControlTarget(
            object opaqueFacts, object opaqueReceipt,
            bool allowCompletedReceipt,
            out BaseCharacterComponent controlTarget)
        {
            controlTarget = null;
            if (!(opaqueFacts is ActiveCampaignEnrollmentFacts facts) ||
                !IsPassiveActiveCampaignEnrollmentReceiptCurrent(opaqueFacts,
                    opaqueReceipt, allowCompletedReceipt))
                return false;

            controlTarget = facts.InstalledCharacterControl;
            return controlTarget != null &&
                ReferenceEquals(controlTarget.wgo, facts.InstalledPlayer) &&
                ReferenceEquals(facts.InstalledPlayer?.components?.character,
                    controlTarget);
        }

        private bool IsPassiveActiveCampaignEnrollmentFactsCurrent(
            ActiveCampaignEnrollmentFacts facts) =>
            FirstStaleActiveCampaignEnrollmentFact(facts) == null;

        // The passive enrollment fence, step by step. Null while every fact
        // still holds; otherwise names the first one that no longer does, so
        // a refusal can say what changed.
        private string FirstStaleActiveCampaignEnrollmentFact(
            ActiveCampaignEnrollmentFacts facts)
        {
            if (facts == null || !ReferenceEquals(facts.Owner, this) ||
                !ReferenceEquals(JoinerProfileManager.Instance, this) ||
                !ReferenceEquals(facts.Entry.Owner, this) ||
                !ReferenceEquals(facts.Receipt.Entry, facts.Entry))
                return "enrollment owner replaced";
            if (facts.AdmittedHead == null || facts.Roots == null ||
                facts.Session == null || facts.Transport == null ||
                facts.ActorSteamId == 0UL || facts.WorldGenerationId == 0UL ||
                facts.CharacterSessionGeneration == 0UL ||
                facts.Preparation == null || facts.CharacterHandle == null ||
                facts.InstalledItem == null || facts.InstalledParameters == null ||
                facts.InstalledComponent == null || facts.InstalledPlayer == null ||
                facts.InstalledCharacterControl == null)
                return "enrollment facts incomplete";
            if (!ReferenceEquals(MainGame.me, facts.Game) ||
                !ReferenceEquals(facts.Game?.save, facts.Save))
                return "game or save replaced";
            if (!ReferenceEquals(facts.Game?.save_slot, facts.Slot))
                return "save slot replaced";
            if (!ReferenceEquals(facts.Game?.world_root, facts.WorldRoot))
                return "world root replaced";
            if (!ReferenceEquals(facts.Slot?.linked_save, facts.Save))
                return "save slot no longer linked to the save";
            if (!ReferenceEquals(facts.Game?.player, facts.InstalledPlayer) ||
                !ReferenceEquals(facts.Game?.player_char,
                    facts.InstalledCharacterControl) ||
                !ReferenceEquals(facts.InstalledComponent.wgo,
                    facts.InstalledPlayer) ||
                !ReferenceEquals(facts.InstalledCharacterControl.wgo,
                    facts.InstalledPlayer) ||
                !ReferenceEquals(facts.InstalledPlayer.components?.character,
                    facts.InstalledCharacterControl))
                return "player object replaced";
            if (!ReferenceEquals(facts.InstalledPlayer.data,
                    facts.InstalledItem))
                return "player data replaced";
            if (!ReferenceEquals(StartupSavedInventoryField?.GetValue(facts.Save),
                    facts.InstalledItem))
                return "the save's player inventory replaced";
            if (!ReferenceEquals(facts.InstalledItem.GetParams(),
                    facts.InstalledParameters))
                return "player parameters replaced";
            if (!ReferenceEquals(SteamP2PManager.Instance, facts.Transport) ||
                !ReferenceEquals(facts.Transport.WorldEntryAdmissionSession,
                    facts.Session))
                return "transport or world-entry session replaced";
            if (!ReferenceEquals(SteamLobbyManager.Instance, facts.Entry.Lobby) ||
                !ReferenceEquals(OnlineCoopManager.Instance, facts.Entry.Online) ||
                facts.Entry.Lobby?.IsInLobby != true ||
                facts.Entry.Lobby.CurrentLobbyID.m_SteamID != facts.Session.LobbyId ||
                facts.Entry.Lobby.IsHost != facts.Entry.WasLocalHost)
                return "lobby changed";
            if (!(facts.Entry.SoloHostInstall
                    ? facts.Entry.IsSoloHostEnrollmentProjectionCurrent(
                        facts.InstalledComponent)
                    : facts.Entry.Online?.IsOnlineCoopEnabled == true &&
                      facts.Entry.Online.IsHost == facts.Entry.WasLocalHost))
                return "co-op mode changed";
            if (facts.Session.LocalActorSteamId != facts.ActorSteamId ||
                !SteamIdCharacterResolver.IsSessionActive ||
                SteamIdCharacterResolver.SessionGeneration !=
                    facts.CharacterSessionGeneration ||
                !SteamIdCharacterResolver.TryResume(facts.Preparation,
                    out SteamIdCharacterHandle resumedCharacter, out _) ||
                !ReferenceEquals(resumedCharacter, facts.CharacterHandle))
                return "character session changed";
            if (!ReferenceEquals(facts.AdmittedHead.SelectedReference,
                    facts.AdmittedReference))
                return "selected campaign reference changed";
            if (!facts.AdmittedHead.IsSourceLifetimeCurrent())
            {
                string detail = null;
                DescribeReceivedSourceLifetimeEnd(facts.AdmittedHead, ref detail);
                return string.IsNullOrEmpty(detail)
                    ? "campaign source lifetime ended"
                    : "campaign source lifetime ended: " + detail;
            }
            if (!facts.AdmittedHead.TryGetCharacter(facts.ActorSteamId,
                    out TypedCheckpointCharacter selectedCharacter) ||
                !ReferenceEquals(selectedCharacter, facts.Entry.SelectedCharacter))
                return "selected character record changed";
            if (!LocalHostNativeReadCoordinator
                    .IsActiveCampaignEnrollmentSourcePassiveCurrent(
                        facts.ActiveWorldCustody, facts.Save,
                        facts.AdmittedHead, facts.Roots, facts.Session,
                        facts.Transport, facts.ActorSteamId,
                        facts.WorldGenerationId))
                return "native read source changed";
            return null;
        }

        /// <summary>
        /// Reads the campaign's current committed head for an active enrollment.
        /// The enrollment's admitted reference is admission evidence only; a
        /// selection or publication change after admission is observed here, and
        /// the passive enrollment fence is rechecked before and after the read.
        /// This is a head reader, not session or mutation authority.
        /// </summary>
        internal bool TryReadActiveCampaignHead(object opaqueFacts,
            out CampaignRevisionReference head, out string error)
        {
            head = null;
            error = "active campaign enrollment is unavailable";
            if (!(opaqueFacts is ActiveCampaignEnrollmentFacts facts) ||
                !ReferenceEquals(facts.Owner, this))
                return false;
            if (!LiveCampaignHeadReader.TryRead(facts.AdmittedHead,
                    () => IsPassiveActiveCampaignEnrollmentFactsCurrent(facts),
                    out head, out LiveCampaignHeadFailure failure))
            {
                head = null;
                error = "active campaign head is unavailable: " +
                    LiveCampaignHeadReader.Describe(failure);
                return false;
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// What this enrollment installed, for the world-entry barrier's receipt:
        /// the exact admitted checkpoint reference and the SHA-256 of
        /// <paramref name="steamId"/>'s encoded character record as that checkpoint
        /// carries it (the record's content address in the manifest, since the
        /// admission verified every component against it). Passive: it re-reads
        /// neither the head nor storage, and only reports while the enrollment's own
        /// passive fence holds before and after the lookup. It is a description of
        /// the installed source, not session or mutation authority.
        /// </summary>
        internal bool TryReadActiveCampaignInstalledEvidence(object opaqueFacts,
            ulong steamId, out CampaignRevisionReference installed,
            out byte[] recordDigest, out string error)
        {
            installed = null;
            recordDigest = null;
            error = "active campaign enrollment is unavailable";
            if (!(opaqueFacts is ActiveCampaignEnrollmentFacts facts) ||
                !ReferenceEquals(facts.Owner, this) || steamId == 0UL)
                return false;
            if (facts.AdmittedReference == null ||
                !IsPassiveActiveCampaignEnrollmentFactsCurrent(facts) ||
                !ReferenceEquals(facts.AdmittedHead.SelectedReference,
                    facts.AdmittedReference))
            {
                error = "the installed campaign checkpoint is no longer the current exact source";
                return false;
            }
            if (!facts.AdmittedHead.TryGetCharacter(steamId,
                    out TypedCheckpointCharacter character) || character == null)
            {
                error = "the installed campaign checkpoint has no record for that player";
                return false;
            }
            byte[] encoded = character.GetEncodedBytes();
            if (encoded == null || encoded.Length == 0)
            {
                error = "the installed campaign checkpoint holds an empty record for that player";
                return false;
            }
            byte[] digest;
            using (SHA256 sha = SHA256.Create()) digest = sha.ComputeHash(encoded);
            if (!IsPassiveActiveCampaignEnrollmentFactsCurrent(facts))
            {
                error = "the installed campaign checkpoint changed while it was read";
                return false;
            }
            installed = facts.AdmittedReference;
            recordDigest = digest;
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// The head an admitted gameplay operation can authenticate through this
        /// enrollment. A local-store enrollment re-reads the selected store's
        /// committed head exactly like <see cref="TryReadActiveCampaignHead"/>.
        /// A received-entry (client) enrollment has no local publication store, so
        /// that reader refuses it by design: its view is the exact received
        /// reference, returned only while the received source still owns the
        /// current save and the passive enrollment fence holds. That view is the
        /// head this client was admitted under; the client cannot observe a later
        /// host publication, so it never reports a head advance.
        /// </summary>
        internal bool TryReadActiveCampaignHeadView(object opaqueFacts,
            out CampaignRevisionReference head, out string error)
        {
            head = null;
            error = "active campaign enrollment is unavailable";
            if (!(opaqueFacts is ActiveCampaignEnrollmentFacts facts) ||
                !ReferenceEquals(facts.Owner, this))
                return false;
            if (!facts.AdmittedHead.IsReceivedEntrySource)
                return TryReadActiveCampaignHead(opaqueFacts, out head, out error);

            if (facts.AdmittedReference == null ||
                !IsPassiveActiveCampaignEnrollmentFactsCurrent(facts) ||
                !facts.AdmittedHead.IsSourceLifetimeCurrent() ||
                !ReferenceEquals(facts.AdmittedHead.SelectedReference,
                    facts.AdmittedReference) ||
                !IsPassiveActiveCampaignEnrollmentFactsCurrent(facts))
            {
                error = "the received campaign head is no longer the current exact source (" +
                    (FirstStaleActiveCampaignEnrollmentFact(facts) ??
                        (facts.AdmittedReference == null ? "no admitted reference" :
                         !facts.AdmittedHead.IsSourceLifetimeCurrent() ? "campaign source lifetime ended" :
                         "selected campaign reference changed")) + ")";
                return false;
            }
            head = facts.AdmittedReference;
            error = string.Empty;
            return true;
        }
    }
}
