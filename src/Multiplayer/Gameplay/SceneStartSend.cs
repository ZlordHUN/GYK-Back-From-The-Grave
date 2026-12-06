using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The guest's side of scene.start:v1 (decisions 89-92) and the host's approval fan-out. The guest holds a
    /// name-started lobby-host scene, asks the host, and runs the held start only on an accepted answer, under a
    /// one-use token. A refusal, a timeout or a missing host drops the hold and nothing runs. The host sends one
    /// approval notice to every member on opcode 131 when it accepts. The pure parts live in
    /// <see cref="SceneStartGuestHold"/>, <see cref="SceneStartApprovedToken"/> and <see cref="SceneStartApprovals"/>.
    /// </summary>
    internal static class SceneStartSend
    {
        /// <summary>No answer came back: the request failed or the host did not answer inside the window.</summary>
        public const byte NoAnswerCode = 0;

        private static readonly SceneStartGuestHold hold = new SceneStartGuestHold();
        private static readonly SceneStartApprovedToken token = new SceneStartApprovedToken();
        /// <summary>The observers' approvals of this session (decision 89-92). The host records its own here too.</summary>
        public static SceneStartApprovals Approvals
        {
            get
            {
                if (SceneStartApprovalGate.Store == null)
                    SceneStartApprovalGate.Store = new SceneStartApprovals(CurrentHostSteamId, CurrentSessionGeneration);
                return SceneStartApprovalGate.Store;
            }
        }

        /// <summary>
        /// Holds one name-started lobby-host scene and sends the request. The caller returns at once (the child
        /// does not run yet) and does not run the child itself. False when nothing was held (the caller then
        /// suppresses the child as it does today).
        /// </summary>
        public static bool TryHoldAndAsk(string sceneName, long callingObjectId, float x, float y, float z,
            string zoneId, object player, object onFinished, float now)
        {
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null || string.IsNullOrEmpty(sceneName))
                return false;

            byte[] nonce = Guid.NewGuid().ToByteArray();
            var held = new SceneStartGuestHold.Held(sceneName, nonce, callingObjectId, player, onFinished, now);
            if (!hold.TryHold(held))
                return false;

            // The event object of the zero-health start that runs now (decision 106, note ET). Only an event object is named.
            SceneStartObjectEventContext.State eventObject = SceneStartObjectEventContext.Current;
            if (!SceneStartObjectEvents.IsEventObject(eventObject.ObjId))
                eventObject = new SceneStartObjectEventContext.State();

            return SendHeld(sender, transport, SceneStartWire.NamedKind, sceneName, callingObjectId, x, y, z, zoneId, nonce,
                eventObject.UniqueId, eventObject.ObjId);
        }

        /// <summary>
        /// Holds a craft end of one of the reviewed tavern scripts (decision 113, note FX) and sends its craft-end request for the
        /// guest's own position and zone. The completed station is the calling object. The held start runs natively on an
        /// accepted answer, under its token. The native start is always suppressed by the caller when this returns true, so a
        /// refusal or a lost answer runs nothing.
        /// </summary>
        public static bool TryHoldCraftEnd(WorldGameObject station, string scriptName, float now)
        {
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null || station == null || !SceneStartCraftEnd.IsCraftEndScene(scriptName))
                return false;

            // The approved run is the native start itself: it is not held again.
            if (token.IsOpenFor(scriptName))
                return false;

            Vector3 position = MainGame.me?.player?.transform?.position ?? Vector3.zero;
            string zone = MainGame.me?.player?.GetMyWorldZone()?.id ?? "";
            byte[] nonce = Guid.NewGuid().ToByteArray();
            var held = new SceneStartGuestHold.Held(scriptName, nonce, station.unique_id, MainGame.me?.player, null, now)
            {
                AttachTo = station,
            };
            if (!hold.TryHold(held))
                return false;

            SendHeld(sender, transport, SceneStartWire.CraftEndKind, scriptName, station.unique_id, position.x, position.y,
                position.z, zone, nonce, 0L, null);
            return true;
        }

        /// <summary>Encodes and sends one held request. A failed encode or send drops the hold, so nothing runs.</summary>
        private static bool SendHeld(HostCommandClientSender sender, SteamP2PManager transport, byte kind, string sceneName,
            long callingObjectId, float x, float y, float z, string zoneId, byte[] nonce, long eventUniqueId, string eventObjectId)
        {
            byte[] intent = Guid.NewGuid().ToByteArray();
            if (!SceneStartWire.TryEncodePayload(kind, callingObjectId, x, y, z, zoneId,
                    sender.SessionEpoch, sequence++, nonce, sceneName, eventUniqueId, eventObjectId,
                    out byte[] payload) ||
                !SceneStartCommandHandler.DeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
            {
                hold.Clear();
                return false;
            }

            if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(),
                    new Pending(nonce).HandleStartAnswer,
                    out byte[] message, out HostCommandClientFailure _))
            {
                hold.Clear();
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }

        /// <summary>Drops a hold that no answer reached inside the window. Called once per frame from the transport.</summary>
        public static void Tick(float now)
        {
            hold.Tick(now);
        }

        /// <summary>True when the host approved this runner's scene and the approval is still open.</summary>
        public static bool IsApprovedSceneRunner(ulong runner, string sceneId)
        {
            return SceneStartApprovalGate.IsApprovedSceneRunner(runner, StoryCatalogRuntime.CopyKeyOf(sceneId));
        }

        /// <summary>
        /// Decisions 93 and CS, d-cov3c: a guest's own start of an open-route lobby-host scene asks the host for the runner's
        /// write token. Called once per copy, when the copy starts (its run or attach prefix), before the first write.
        /// The scene is not held: it runs at once, and its writes wait in the pending token's queue until the host answers.
        /// False when nothing was asked (the scene then runs as it does today, with its writes local).
        /// </summary>
        public static bool TryAnnounceOpenStart(string sceneName, long callingObjectId, float x, float y, float z,
            string zoneId, out byte[] startTokenNonce)
        {
            startTokenNonce = null;
            HostCommandClientSender client = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (client == null || transport == null || string.IsNullOrEmpty(sceneName))
                return false;
            byte[] nonce = Guid.NewGuid().ToByteArray();
            var announce = new SceneStartOpenAnnounce(SceneWriteGuestLive.TokenTable, SceneWriteGuestLive.Writer,
                new OpenStartTransport(client, transport), () => sequence++);
            if (!announce.TryAnnounce(sceneName, callingObjectId, x, y, z, zoneId, nonce))
                return false;
            startTokenNonce = nonce;
            return true;
        }

        /// <summary>
        /// Decision 116 (note GG, slice s-body3a): a guest's start of a reviewed object graph on its object (body_spawn on body_spawn_o)
        /// asks the host for that object's write token. Called from the object's attached-script start, before its first reviewed
        /// write. The dialogue runs at once; the writes wait in the pending token until the host answers. False when nothing was asked.
        /// </summary>
        public static bool TryAnnounceObjectGraph(long objectUniqueId, float x, float y, float z, string zoneId,
            out byte[] startTokenNonce)
        {
            startTokenNonce = null;
            HostCommandClientSender client = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (client == null || transport == null || objectUniqueId <= 0L)
                return false;
            byte[] nonce = Guid.NewGuid().ToByteArray();
            var announce = new SceneObjectGraphAnnounce(SceneWriteGuestLive.TokenTable, SceneWriteGuestLive.Writer,
                new OpenStartTransport(client, transport), () => sequence++);
            // A new start of the object begins a new unit (slice s-body3b): the flag of an earlier run is forgotten first.
            SceneObjectGraphChainGuest.Forget(SceneObjectGraphs.KeyOf(SceneObjectGraphs.BodySpawnScene, objectUniqueId));
            if (!announce.TryAnnounce(SceneObjectGraphs.BodySpawnScene, objectUniqueId, x, y, z, zoneId, nonce))
                return false;
            startTokenNonce = nonce;
            return true;
        }

        /// <summary>
        /// Slice s-body3b: the guest's copy of a reviewed object graph (body_spawn on body_spawn_o) ended. The object's token closes
        /// on this guest, and one object-graph end (kind <see cref="SceneStartWire.ObjectGraphEndKind"/>) tells the host to release the
        /// runner's token for the object, naming the original start nonce separately from the fresh end-request nonce. Nothing is sent when the guest holds no open token for the object, so an unannounced run
        /// sends nothing. The answer is not needed: a refused end changes nothing on the host.
        /// </summary>
        public static bool TryReleaseObjectGraph(long objectUniqueId, byte[] startTokenNonce,
            float x, float y, float z, string zoneId)
        {
            HostCommandClientSender client = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (client == null || transport == null || objectUniqueId <= 0L)
                return false;
            string key = SceneObjectGraphs.KeyOf(SceneObjectGraphs.BodySpawnScene, objectUniqueId);
            if (!SceneWriteGuestLive.TokenTable.TryGet(key, out SceneWriteGuestToken held) ||
                held.Source != SceneWriteTokenSource.OpenStart ||
                !SceneWriteGuestTokens.SameBytes(held.Nonce, startTokenNonce))
                return false;
            SceneWriteGuestLive.TokenTable.Close(key, startTokenNonce);
            SceneObjectGraphChainGuest.Forget(key);
            if (!SceneStartWire.TryEncodePayload(SceneStartWire.ObjectGraphEndKind, objectUniqueId, x, y, z, zoneId,
                    client.SessionEpoch, sequence++, Guid.NewGuid().ToByteArray(), SceneObjectGraphs.BodySpawnScene,
                    0L, null, startTokenNonce, out byte[] payload) ||
                !SceneStartCommandHandler.DeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
                return false;
            return new OpenStartTransport(client, transport).Send(trigger, payload, _ => { });
        }

        /// <summary>
        /// Slice g-life1, note GH: a guest's open copy of a lobby-host scene ended (its native run terminated, CustomFlowScript.TerminateMe).
        /// The guest's open-start token of the scene closes, and one end (kind <see cref="SceneStartWire.ObjectGraphEndKind"/>, naming the
        /// scene and original start nonce separately from the fresh request nonce) tells the host to release the runner's open copy record once. Nothing is sent when the guest holds no open token for
        /// the scene, so an unannounced copy sends nothing. A copy that never terminates sends nothing: the host's backstop ends its record.
        /// </summary>
        public static bool TryReleaseOpenStart(string sceneName, byte[] startTokenNonce)
        {
            if (string.IsNullOrEmpty(sceneName) || !SceneWriteGuestLive.TokenTable.TryGet(sceneName, out SceneWriteGuestToken held) ||
                held.Source != SceneWriteTokenSource.OpenStart ||
                !SceneWriteGuestTokens.SameBytes(held.Nonce, startTokenNonce))
                return false;
            SceneWriteGuestLive.TokenTable.Close(sceneName, startTokenNonce);
            HostCommandClientSender client = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            long callingObjectId = MainGame.me?.player?.unique_id ?? 0L;
            Vector3 position = MainGame.me?.player?.transform?.position ?? Vector3.zero;
            string zone = MainGame.me?.player?.GetMyWorldZone()?.id ?? "";
            if (client == null || transport == null || callingObjectId <= 0L)
                return false;
            if (!SceneStartWire.TryEncodePayload(SceneStartWire.ObjectGraphEndKind, callingObjectId, position.x, position.y,
                    position.z, zone, client.SessionEpoch, sequence++, Guid.NewGuid().ToByteArray(), sceneName,
                    0L, null, startTokenNonce, out byte[] payload) ||
                !SceneStartCommandHandler.DeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
                return false;
            return new OpenStartTransport(client, transport).Send(trigger, payload, _ => { });
        }

        /// <summary>
        /// P2EH-S2: the sermon starter's pray graph ended on this guest (CustomFlowScript.TerminateMe). The guest's sermon token is
        /// taken out of its table, and one end (kind <see cref="SceneStartWire.ObjectGraphEndKind"/>, scene
        /// <see cref="SceneStartBook.SermonScene"/>) names the sermon's press nonce in the start-nonce tail, with a fresh request
        /// nonce, so the host releases exactly this runner's live pray copy and its write-ledger entries. Nothing is sent when the
        /// guest holds no sermon token (an open-start or approved token of the same scene is not a sermon). The token is taken
        /// before the send, so a failed send leaves the host's copy to its other ends (a replacement, a give-back, the starter's
        /// departure), as before. A refused or late end changes nothing on the host. Every outcome after the token was taken
        /// leaves one line in this guest's log (not sent, and why; or the host's answer), so a live run can tell an end that
        /// worked from one that did not (live check C3).
        /// </summary>
        public static bool TryReleaseSermonCopy()
        {
            if (!SceneWriteGuestLive.TryTakeSermon(out byte[] pressNonce))
                return false;
            // This runs at the head of the TerminateMe postfix: a read or send that throws sends nothing and never reaches the
            // native completion that follows it.
            try
            {
                HostCommandClientSender client = HostCommandClientSender.Current;
                SteamP2PManager transport = SteamP2PManager.Instance;
                long callingObjectId = MainGame.me?.player?.unique_id ?? 0L;
                Vector3 position = MainGame.me?.player?.transform?.position ?? Vector3.zero;
                string zone = MainGame.me?.player?.GetMyWorldZone()?.id ?? "";
                if (client == null || transport == null || callingObjectId <= 0L)
                {
                    LogSermonEnd(true, "not sent: no host command sender, transport or player id.");
                    return false;
                }

                if (!SceneStartWire.TryEncodePayload(SceneStartWire.ObjectGraphEndKind, callingObjectId, position.x, position.y,
                        position.z, zone, client.SessionEpoch, sequence++, Guid.NewGuid().ToByteArray(), SceneStartBook.SermonScene,
                        0L, null, pressNonce, out byte[] payload) ||
                    !SceneStartCommandHandler.DeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
                {
                    LogSermonEnd(true, "not sent: the request could not be built (empty zone or position).");
                    return false;
                }

                if (!new OpenStartTransport(client, transport).Send(trigger, payload, LogSermonEndAnswer))
                {
                    LogSermonEnd(true, "not sent: the host command sender refused it.");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                LogSermonEnd(true, "not sent: " + ex.GetType().Name + ".");
                return false;
            }
        }

        /// <summary>The host's answer to the sermon starter's pray end, as one log line. A missing answer is its own line.</summary>
        private static void LogSermonEndAnswer(HostCommandOutcome answer)
        {
            if (answer == null || answer.Kind != HostCommandOutcomeKind.Completed || answer.Result == null ||
                (answer.Result.Disposition != HostCommandDisposition.Committed &&
                 answer.Result.Disposition != HostCommandDisposition.Rejected) ||
                !SceneStartWire.TryReadAnswer(answer.Result.GetCanonicalResult(), out byte code))
            {
                LogSermonEnd(true, "no answer from the host; its pray copy ends by replacement, give-back or departure.");
                return;
            }

            string name = code == SceneStartWire.AcceptedCode ? "Accepted"
                : code == SceneStartWire.NotInScopeCode ? "NotInScope"
                : code == SceneStartWire.StaleCode ? "Stale"
                : "code " + code;
            LogSermonEnd(code != SceneStartWire.AcceptedCode, "the host answered " + name + ".");
        }

        private static void LogSermonEnd(bool warning, string message)
        {
            try
            {
                if (warning)
                    CoopMod.Logger.LogWarning("[SceneStart] Sermon pray end: " + message);
                else
                    CoopMod.Logger.LogInfo("[SceneStart] Sermon pray end: " + message);
            }
            catch (Exception)
            {
                // A missing logger must not stop the native completion that follows the pray end.
            }
        }

        /// <summary>The host's live reads of one object for an object-graph start (decision 116). The game's world objects.</summary>
        internal sealed class ObjectGraphFacts : ISceneObjectGraphHostFacts
        {
            public bool TryReadObject(long objectUniqueId, out string objId, out float x, out float y, out string zoneId)
            {
                objId = null;
                x = y = 0f;
                zoneId = null;
                WorldGameObject target = SceneWriteLive.FindByUniqueId(objectUniqueId);
                if (target == null)
                    return false;
                Vector3 position = target.transform != null ? target.transform.position : target.pos3;
                objId = target.obj_id;
                x = position.x;
                y = position.y;
                zoneId = target.GetMyWorldZone()?.id ?? "";
                return true;
            }

            public float ClockSeconds()
            {
                return UnityEngine.Time.realtimeSinceStartup;
            }
        }

        /// <summary>The Steam transport of one open start: the client sender's frame, sent to the host.</summary>
        private sealed class OpenStartTransport : ISceneStartOpenTransport
        {
            private readonly HostCommandClientSender client;
            private readonly SteamP2PManager transport;

            public OpenStartTransport(HostCommandClientSender client, SteamP2PManager transport)
            {
                this.client = client;
                this.transport = transport;
            }

            public ulong SessionEpoch => client.SessionEpoch;

            public bool Send(ActorOperationTriggerIdentity trigger, byte[] payload, Action<HostCommandOutcome> onAnswer)
            {
                byte[] intent = Guid.NewGuid().ToByteArray();
                if (!client.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(), onAnswer,
                        out byte[] message, out HostCommandClientFailure _))
                    return false;
                transport.SendHostCommandRequestFromClient(client.HostSteamId, message);
                return true;
            }
        }

        /// <summary>True when a guest's start of this scene is announced to the host for its write token (d-cov3c).</summary>
        public static bool IsOpenStartRoute(string sceneName)
        {
            return !string.IsNullOrEmpty(sceneName) && StoryCatalogRuntime.RequiresLobbyHostExecution(sceneName) &&
                (StoryCatalogRuntime.IsOpenStartScene(sceneName) || IsMixedOpenTrigger(sceneName));
        }

        /// <summary>
        /// True when the name is an open trigger of a mixed scene, which an open copy announces (note GC, decision 93). A name
        /// of any other scene is false, so its announce rule is unchanged.
        /// </summary>
        internal static bool IsMixedOpenTrigger(string sceneName)
        {
            StoryCatalogCutscene cutscene;
            if (string.IsNullOrEmpty(sceneName) || !StoryCatalogRuntime.TryGetCutsceneForScript(sceneName, out cutscene) ||
                cutscene == null || StoryCatalogRuntime.CopyKeyOf(sceneName) == sceneName)
                return false;
            return SceneStartCatalogRules.OpenStartAccepted(sceneName, cutscene.triggerScripts,
                StoryCatalogRuntime.TriggerRoutes(cutscene));
        }

        /// <summary>
        /// Note GC (decision 93): a guest's FireEvent start of a mixed scene's open trigger ("graph:event" on an attached graph)
        /// announces its copy, as an attached-graph start does. Any other event announces nothing. Nothing is held.
        /// </summary>
        public static bool TryAnnounceFireEventOpenStart(string eventName, long callingObjectId, float x, float y, float z,
            string zoneId)
        {
            if (!IsFireEventOpenStartRoute(eventName))
                return false;
            return TryAnnounceOpenStart(eventName, callingObjectId, x, y, z, zoneId, out _);
        }

        /// <summary>True when a FireEvent name is the open trigger of a lobby-host mixed scene (note GC, decision 93).</summary>
        internal static bool IsFireEventOpenStartRoute(string eventName)
        {
            StoryCatalogCutscene cutscene;
            if (string.IsNullOrEmpty(eventName) || !StoryCatalogRuntime.TryGetCutsceneForScript(eventName, out cutscene) ||
                cutscene == null || !StoryCatalogRuntime.RequiresLobbyHostExecution(eventName))
                return false;
            return SceneStartCatalogRules.FireEventOpenStartAccepted(eventName, StoryCatalogRuntime.CopyKeyOf(eventName),
                cutscene.triggerScripts, StoryCatalogRuntime.TriggerRoutes(cutscene));
        }

        /// <summary>The flow-script prefix lets the one approved call through (decision CG a).</summary>
        public static bool TryConsumeToken(string sceneName)
        {
            return token.TryConsume(sceneName);
        }

        public static bool IsTokenOpenFor(string sceneName)
        {
            return token.IsOpenFor(sceneName);
        }

        /// <summary>One request's answer receiver. It reports the host's answer once.</summary>
        private sealed class Pending
        {
            private readonly byte[] nonce;
            private bool reported;

            public Pending(byte[] nonce)
            {
                this.nonce = nonce;
            }

            internal void HandleStartAnswer(HostCommandOutcome answer)
            {
                if (reported)
                    return;
                reported = true;
                ApplyAnswer(nonce, answer);
            }
        }

        /// <summary>
        /// Runs the held start on an accepted answer, under the token, with the same name, calling object, player
        /// and On finished. Any other answer drops the hold and nothing runs.
        /// </summary>
        private static void ApplyAnswer(byte[] nonce, HostCommandOutcome answer)
        {
            byte code = NoAnswerCode;
            if (answer != null && answer.Kind == HostCommandOutcomeKind.Completed && answer.Result != null &&
                (answer.Result.Disposition == HostCommandDisposition.Committed ||
                 answer.Result.Disposition == HostCommandDisposition.Rejected) &&
                SceneStartWire.TryReadAnswer(answer.Result.GetCanonicalResult(), out byte read))
            {
                code = read;
            }

            SceneStartGuestHold.Held held = hold.Resolve(nonce, code, Now());
            if (held == null)
                return;

            token.Set(held.SceneId, nonce);
            // The write token lives as long as the copy runs (decision CS): it opens here and closes when the copy's
            // On finished fires (CustomFlowScript.TerminateMe), or at once when the start throws.
            bool opened = SceneWriteGuestLive.OpenApproved(held.SceneId, nonce);
            try
            {
                CustomFlowScript.OnFinishedDelegate finished = SceneWriteGuestLive.WrapApprovedFinished(held.SceneId, nonce,
                    held.OnFinished as CustomFlowScript.OnFinishedDelegate);
                if (held.AttachTo is WorldGameObject station)
                    station.AttachFlowScript(held.SceneId, null, finished);
                else
                    GS.RunFlowScript(held.SceneId, finished);
            }
            catch (Exception)
            {
                if (opened)
                    SceneWriteGuestLive.CloseApproved(held.SceneId, nonce);
                throw;
            }
            finally
            {
                token.Clear();
            }
        }

        /// <summary>
        /// A remote scene of this runner ended on this machine (the existing end path, SceneTeleportSeams.NotifySceneEnded).
        /// The observers close the runner's approvals; the host also ends the runner's copies in its book.
        /// </summary>
        internal static void OnRemoteSceneEnded(ulong runner)
        {
            Approvals.CloseRunner(runner);
            HostCommandComposition.Current?.SceneStarts?.EndRunner(runner);
        }

        /// <summary>
        /// Called for each result the host sends a member. Sends the approval notice only when the answer is the committed
        /// acceptance of the member's staged start (decisions 89-92).
        /// </summary>
        internal static void DeliverHostResult(ulong recipient, byte[] message)
        {
            HostCommandComposition composition = HostCommandComposition.Current;
            if (composition == null)
                return;
            SceneStartDispatch.Deliver(recipient, message, composition.SceneStarts,
                SceneStartHostSeams.Current.FanOut);
        }

        /// <summary>
        /// A new session: the approvals, the hold and the token of the previous session are cleared. Called where the
        /// session's host seams are installed.
        /// </summary>
        internal static void ResetForSession()
        {
            SceneStartApprovalGate.Store = null;
            SceneStartApprovalGate.ResetRunLedger(scene => StoryCatalogRuntime.IsSharedWriteCovered(scene));
            hold.Clear();
            token.Clear();
            SceneObjectGraphChainGuest.Clear();
            SceneWriteGuestLive.ResetForSession();
        }

        private static float Now()
        {
            return UnityEngine.Time.realtimeSinceStartup;
        }

        private static ulong sequence = 1UL;

        private static ulong CurrentHostSteamId()
        {
            HostCommandClientSender sender = HostCommandClientSender.Current;
            if (sender != null)
                return sender.HostSteamId;
            return OnlineCoopManager.Instance != null && OnlineCoopManager.Instance.IsHost
                ? SteamUser.GetSteamID().m_SteamID
                : 0UL;
        }

        internal static ulong CurrentSessionGeneration()
        {
            HostCommandClientSender sender = HostCommandClientSender.Current;
            if (sender != null)
                return sender.SessionEpoch;
            SceneStartBook book = HostCommandComposition.Current?.SceneStarts;
            return book != null ? book.Generation : 0UL;
        }
    }

    /// <summary>
    /// The live host reads for scene.start:v1. The scene lookup, the guest's live position, the catalog preconditions,
    /// the one-shot record, the host's own runs and the host's cutscene activity are read here, and the lobby fan-out
    /// is wired. The coverage is the catalog's generated sharedWriteCoverage status (decision 90, d-scene3b): one
    /// lobby-host scene reads as covered, and every other scene reads as not covered.
    /// </summary>
    internal static class SceneStartLive
    {
        public static SceneStartHostSeams Seams()
        {
            var fanOut = new SceneStartLiveFanOut(
                SceneStartSend.CurrentSessionGeneration,
                () => SteamUser.GetSteamID().m_SteamID,
                AdmittedMembers,
                (member, message) => SteamP2PManager.Instance?.SendHostCommandSceneApproval(member, message));
            return new SceneStartHostSeams(new Facts(), fanOut, new SceneStartCoverage(StoryCatalogRuntime.IsSharedWriteCovered),
                new SceneStartSend.ObjectGraphFacts());
        }

        internal static ulong[] AdmittedMembers()
        {
            var members = new System.Collections.Generic.List<ulong>();
            if (SteamLobbyManager.Instance == null)
                return members.ToArray();
            CSteamID lobby = SteamLobbyManager.Instance.CurrentLobbyID;
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < count; i++)
                members.Add(SteamMatchmaking.GetLobbyMemberByIndex(lobby, i).m_SteamID);
            return members.ToArray();
        }

        private sealed class Facts : ISceneStartHostFacts
        {
            public bool TryReadScene(string sceneId, out bool lobbyHostScene, out byte startKind)
            {
                StoryCatalogCutscene cutscene = null;
                bool known = !string.IsNullOrEmpty(sceneId) &&
                    StoryCatalogRuntime.TryGetCutsceneForScript(sceneId, out cutscene) && cutscene != null;
                lobbyHostScene = known && StoryCatalogRuntime.RequiresLobbyHostExecution(sceneId);
                // d-cov3c: a named route, or every trigger an open route. A mixed scene reads its own lane per request
                // (note GC): a named trigger is a named request, an open trigger an open request, one copy for both.
                bool named = known && SceneStartCatalogRules.NamedStartAccepted(
                    sceneId, cutscene.triggerScripts, StoryCatalogRuntime.TriggerRoutes(cutscene));
                // A FireEvent name ("graph:event", note GC) is an open trigger too: it is accepted only by its exact trigger value.
                bool mixedOpen = known && !named && !StoryCatalogRuntime.IsOpenStartScene(sceneId) &&
                    (SceneStartCatalogRules.OpenStartAccepted(
                        sceneId, cutscene.triggerScripts, StoryCatalogRuntime.TriggerRoutes(cutscene)) ||
                     SceneStartCatalogRules.FireEventOpenStartAccepted(sceneId, StoryCatalogRuntime.CopyKeyOf(sceneId),
                        cutscene.triggerScripts, StoryCatalogRuntime.TriggerRoutes(cutscene)));
                // Decision 113 (note FX): a named start of a reviewed tavern craft end is the craft-end kind.
                startKind = !known ? (byte)0
                    : named && SceneStartCraftEnd.IsCraftEndScene(sceneId) ? SceneStartWire.CraftEndKind
                    : mixedOpen ? SceneStartWire.OpenKind
                    : SceneStartCatalogRules.StartKind(named, StoryCatalogRuntime.IsOpenStartScene(sceneId));
                return known;
            }

            public bool CraftEndHolds(string sceneId, ulong runner, long stationUniqueId)
            {
                ZombieWorkerBook book = ZombieWorkerFinishHook.Installed;
                ZombieWorkerHostSeams seams = ZombieWorkerHostSeams.Current;
                if (book == null || seams.Stations == null || !SceneStartCraftEnd.IsCraftEndScene(sceneId))
                    return false;
                float now = seams.ClockSeconds == null ? 0f : seams.ClockSeconds();
                return ZombieWorkerAuthority.ProvesCraftEnd(book, seams.Stations, runner, stationUniqueId, sceneId, now,
                    out bool _);
            }

            public bool ObjectEventAdmitted(string sceneId, ulong runner, long eventUniqueId, string eventObjId)
            {
                StoryCatalogCutscene cutscene;
                if (!StoryCatalogRuntime.TryGetCutsceneForScript(sceneId, out cutscene) || cutscene == null)
                    return false;
                if (!SceneStartObjectEvents.IsEventScene(sceneId, cutscene.triggerScripts))
                    return true;
                return SceneStartObjectEvents.Admits(sceneId, cutscene.triggerScripts, runner, eventUniqueId, eventObjId,
                    CombatSync.TryReadObjectDeathWinner);
            }

            public bool TryReadLivePosition(ulong runner, out float x, out float y, out float z, out string zoneId)
            {
                x = y = z = 0f;
                zoneId = null;
                WorldGameObject guest = OnlineCoopManager.Instance?.GetRemotePlayer(new CSteamID(runner));
                if (guest == null)
                    return false;
                Vector3 position = guest.transform.position;
                x = position.x;
                y = position.y;
                z = position.z;
                zoneId = guest.GetMyWorldZone()?.id ?? "";
                return true;
            }

            public bool PreconditionsMet(string sceneId, ulong runner)
            {
                // The prerequisites are the host's quest ledger; the runner's own record is not read here.
                StoryCatalogCutscene cutscene;
                if (!StoryCatalogRuntime.TryGetCutsceneForScript(sceneId, out cutscene) || cutscene == null)
                    return false;
                return SceneStartCatalogRules.PreconditionsHold(cutscene.personalGrantPrerequisiteQuestIds, QuestSucceeded);
            }

            public bool AlreadyDone(string sceneId)
            {
                StoryCatalogCutscene cutscene;
                return StoryCatalogRuntime.TryGetCutsceneForScript(sceneId, out cutscene) && cutscene != null &&
                    SceneStartCatalogRules.AlreadyDone(cutscene.linkedQuestIds, StoryCatalogRuntime.IsOneTimeCatalogQuest,
                        QuestSucceeded);
            }

            public string CopyKey(string sceneId)
            {
                return StoryCatalogRuntime.CopyKeyOf(sceneId);
            }

            public bool HostRunsScene(string sceneId)
            {
                // The host's own copies that ran on the syncable broadcast path (the ledger records them there).
                return SceneStartApprovalGate.RunLedger.IsLive(SteamUser.GetSteamID().m_SteamID,
                    StoryCatalogRuntime.CopyKeyOf(sceneId));
            }

            public bool HostActivityUnseen()
            {
                // Host copies the ledger cannot see: a named run outside the broadcast path, and attach-routed talk and
                // object scenes, leave no record. Any cutscene presentation the host is showing counts as possible
                // activity. Not proven idle, so a covered start is Busy (decision 90, fail closed).
                return GraveyardKeeperCoop.Patches.CutsceneSyncPatches.HasActiveLocalCutscenePresentation();
            }

            private static bool QuestSucceeded(string questId)
            {
                QuestLifecycleLedger ledger = HostCommandComposition.Current?.Quests;
                return ledger != null && ledger.TryGet(questId, out QuestLifecycleRecord record) &&
                    record.State == QuestLifecycleState.Succeeded;
            }
        }
    }

    /// <summary>
    /// The host's live approval fan-out (decisions 89-92). It records the approval in the host's own store and
    /// sends the same notice to every admitted member on opcode 131. An unavailable transport sends nothing.
    /// </summary>
    internal sealed class SceneStartLiveFanOut : ISceneStartApprovalFanOut
    {
        private readonly Func<ulong> currentGeneration;
        private readonly Func<ulong> hostSteamId;
        private readonly Func<ulong[]> admittedMembers;
        private readonly Action<ulong, byte[]> sendToMember;

        public SceneStartLiveFanOut(Func<ulong> currentGeneration, Func<ulong> hostSteamId,
            Func<ulong[]> admittedMembers, Action<ulong, byte[]> sendToMember)
        {
            this.currentGeneration = currentGeneration ?? throw new ArgumentNullException(nameof(currentGeneration));
            this.hostSteamId = hostSteamId ?? throw new ArgumentNullException(nameof(hostSteamId));
            this.admittedMembers = admittedMembers ?? throw new ArgumentNullException(nameof(admittedMembers));
            this.sendToMember = sendToMember ?? throw new ArgumentNullException(nameof(sendToMember));
        }

        public void SendApproval(ulong runner, string sceneId, byte[] nonce, ulong sessionGeneration, ulong hostSequence)
        {
            if (sessionGeneration != currentGeneration() ||
                !SceneStartWire.TryEncodeNotice(runner, sceneId, nonce, sessionGeneration, hostSequence, out byte[] record) ||
                !HostCommandMessageCodec.TryEncodeSceneStartNotice(record, out byte[] message))
                return;

            SceneStartSend.Approvals.TryAccept(hostSteamId(), record);
            foreach (ulong member in admittedMembers())
            {
                if (member != 0UL && member != hostSteamId())
                    sendToMember(member, message);
            }
        }
    }
}
