using System;
using System.Globalization;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The guest's captures of the shared writes of the scene.write:v1 families (decision CS, note CS). Each postfix runs after
    /// the native write has run, and hands the value it wrote to <see cref="SceneWriteGuestLive.Write(string, long, SceneWriteLiteral[])"/>.
    /// The sender sends only when a guest's node of that kind is running under a live token, so nothing goes out on the host
    /// or outside a token, and the native write is never changed. A capture that fails is dropped without a log line, so it
    /// cannot change the native effect.
    /// The one-time craft list and the blacklist removal are captured in their helpers (StoryFlowSharedWritePatches).
    /// The two parameter families (Flow_SetWGOParam and Flow_AddWGOParam) capture on the world object's own param setter: the
    /// postfix sends only while the running node is that kind, names the object's shared identity (its unique ID) and sends
    /// the name and value the native call used. A player character's object is not sent (its state is personal, note CS).
    /// </summary>
    [HarmonyPatch]
    internal static class SceneWriteFamilyPatches
    {
        [HarmonyPatch(typeof(GameSave), "UnlockPhrase")]
        [HarmonyPostfix]
        internal static void UnlockPhrase_Postfix(string phrase)
        {
            Send(SceneWriteFamilyAppliers.UnlockPhraseKind, Literal("Phrase", phrase));
        }

        [HarmonyPatch(typeof(GameSave), "UnlockCraft")]
        [HarmonyPostfix]
        internal static void UnlockCraft_Postfix(string craft_id)
        {
            Send(SceneWriteFamilyAppliers.UnlockCraftKind, Literal("Craft id", craft_id));
        }

        [HarmonyPatch(typeof(GameSave), "LockCraft")]
        [HarmonyPostfix]
        internal static void LockCraft_Postfix(string craft_id)
        {
            Send(SceneWriteFamilyAppliers.LockCraftKind, Literal("Craft id", craft_id));
        }

        /// <summary>
        /// Flow_LockCraftList (slice P2C-S12): the node calls GameSave.LockCraftForever once per id of its list, so this postfix runs once
        /// per id, and one write is sent for the whole run. The write names no id: the host reads the node's list from its own graph
        /// (the list is no literal, SceneWriteCraftLists). <see cref="LockCraftListRun"/> picks the first call of a run, and the send
        /// happens there, before the node's flow goes on, so the write is queued ahead of the writes of the nodes that follow and before
        /// the scene's token can close at the scene's end. The native lock still runs on this machine.
        /// </summary>
        [HarmonyPatch(typeof(GameSave), "LockCraftForever")]
        [HarmonyPostfix]
        internal static void LockCraftForever_Postfix(string craft_id)
        {
            Safely(() =>
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.LockCraftListKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                    return;
                if (!SceneWriteGraphReflection.TryReadCraftIds(frame.Node, out string[] ids) ||
                    !LockCraftListRun.TakesFirstCall(frame.Node, ids, craft_id))
                    return;
                SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.LockCraftListKind, 0L);
            });
        }

        /// <summary>The list position of the running Flow_LockCraftList (the main thread only). One run sends one write.</summary>
        private static readonly SceneWriteCraftListRun LockCraftListRun = new SceneWriteCraftListRun();

        [HarmonyPatch(typeof(GameSave), "UnlockTech")]
        [HarmonyPostfix]
        internal static void UnlockTech_Postfix(string tech_id)
        {
            // The campaign part only. Only the silent path calls the native write from the node's own flow input, so the
            // node's silent port is read, and a dialog path that runs outside the node sends nothing.
            Safely(() =>
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.UnlockTechKind ||
                    !SceneWriteGuestLive.TryReadPort(frame.Node, "silent?", out bool silent) || !silent)
                    return;
                Send(SceneWriteFamilyAppliers.UnlockTechKind, Literal("tech id", tech_id), Literal("silent?", "true"));
            });
        }

        [HarmonyPatch(typeof(GameSave), "UnlockTechBranch")]
        [HarmonyPostfix]
        internal static void UnlockTechBranch_Postfix(int branch_id)
        {
            Send(SceneWriteFamilyAppliers.UnlockTechBranchKind,
                Literal("Branch Type", branch_id.ToString(CultureInfo.InvariantCulture)));
        }

        [HarmonyPatch(typeof(DLCRefugees.RefugeesCampEngine), "SetCampMusic")]
        [HarmonyPostfix]
        internal static void SetCampMusic_Postfix(DLCRefugees.RefugeeCampMusic campMusic)
        {
            // Flow_CampMusic is synchronous, so no other camp write runs inside its native call. A member's own camp snapshot
            // applies outside a node, so only the running Flow_CampMusic node sends.
            Send(SceneWriteFamilyAppliers.CampMusicKind, Literal("Music Type", campMusic.ToString()));
        }

        [HarmonyPatch(typeof(GameSave), "AddPhraseToBlackList")]
        [HarmonyPostfix]
        internal static void AddPhraseToBlackList_Postfix(string phrase)
        {
            // Two nodes call this native write. Only the node that is running sends: the other kind is a kind mismatch.
            Send(SceneWriteFamilyAppliers.BlackListPhraseKind, Literal("Phrase", phrase));
            Send(SceneWriteFamilyAppliers.AddPhraseToBlacklistKind, Literal("Phrase ID", phrase), Literal("remove", "false"));
        }

        /// <summary>Flow_AddPhraseToBlacklist's removal, after the native Remove removed the phrase.</summary>
        internal static void BlacklistRemoved(string phraseId)
        {
            Send(SceneWriteFamilyAppliers.AddPhraseToBlacklistKind, Literal("Phrase ID", phraseId), Literal("remove", "true"));
        }

        /// <summary>
        /// Flow_RevealCrafth's one-time list add, at the point the native node writes it: its craft ID, its silent flag and its
        /// not-add flag are read from the running node. The native Add runs straight after this, in the same callback.
        /// </summary>
        internal static void RevealCraftAdding()
        {
            Safely(() =>
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.RevealCrafthKind)
                    return;
                if (!SceneWriteGuestLive.TryReadPort(frame.Node, "craft_id", out string craft) ||
                    !SceneWriteGuestLive.TryReadPort(frame.Node, "silent?", out bool silent) ||
                    !SceneWriteGuestLive.TryReadPort(frame.Node, "not_add_to_one_time?", out bool notAdd) || notAdd)
                    return;
                Send(SceneWriteFamilyAppliers.RevealCrafthKind, Literal("craft_id", craft),
                    Literal("silent?", silent ? "true" : "false"), Literal("not_add_to_one_time?", "false"));
            });
        }

        [HarmonyPatch(typeof(WorldGameObject), "SetParam", new[] { typeof(string), typeof(float) })]
        [HarmonyPostfix]
        internal static void SetWGOParam_Postfix(WorldGameObject __instance, string param_name, float value)
        {
            WorldParamSend(SceneWriteFamilyAppliers.SetWGOParamKind, __instance, param_name, value);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToParams", new[] { typeof(string), typeof(float) })]
        [HarmonyPostfix]
        internal static void AddWGOParam_Postfix(WorldGameObject __instance, string param_name, float value)
        {
            WorldParamSend(SceneWriteFamilyAppliers.AddWGOParamKind, __instance, param_name, value);
        }

        /// <summary>
        /// Flow_TeleportWGOToGDPoint on a shared object (note DC): the native teleport has run, and the postfix sends the destination tag
        /// and the node's camera flag. A player's object, and an unfed Who port (the local player), are never sent.
        /// </summary>
        /// <summary>
        /// The one decision for a teleport (note DC). This prefix runs first, before the cutscene registration prefix, and stores
        /// whether the scene lane takes the native teleport. The registration and the postfix read that stored decision only.
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), "TeleportToGDPoint", new[] { typeof(string), typeof(bool) })]
        [HarmonyPriority(Priority.First)]
        [HarmonyPrefix]
        internal static void TeleportWGO_DecidePrefix(WorldGameObject __instance, string gd_point_tag, bool dont_move_camera_while_tp)
        {
            bool takes = false;
            try
            {
                takes = TeleportLaneTakes(__instance, gd_point_tag, dont_move_camera_while_tp);
            }
            catch (Exception)
            {
                takes = false;
            }

            SceneWriteTeleportLane.Begin(__instance, takes);
        }

        /// <summary>
        /// Ends the stored decision when the native teleport throws (the postfix does not run then). A finalizer also runs after a normal
        /// return, where the postfix has already ended the decision: it ends nothing then, so an enclosing decision is kept.
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), "TeleportToGDPoint", new[] { typeof(string), typeof(bool) })]
        [HarmonyFinalizer]
        internal static Exception TeleportWGO_Finalizer(WorldGameObject __instance, Exception __exception)
        {
            if (__exception != null)
                SceneWriteTeleportLane.End(__instance);
            return __exception;
        }

        /// <summary>
        /// Sends the teleport after the native call, only when the stored decision says the lane takes it. A refused write is logged, and
        /// the registration stream is not used for it (the decision was made before the call).
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), "TeleportToGDPoint", new[] { typeof(string), typeof(bool) })]
        [HarmonyPostfix]
        internal static void TeleportWGO_Postfix(WorldGameObject __instance, string gd_point_tag, bool dont_move_camera_while_tp)
        {
            try
            {
                if (SceneWriteTeleportLane.TakenAfterNative(__instance))
                {
                    SceneWriteSendOutcome outcome = SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.TeleportWGOKind, __instance.unique_id,
                        TeleportLiterals(gd_point_tag, dont_move_camera_while_tp));
                    if (outcome != SceneWriteSendOutcome.Sent && outcome != SceneWriteSendOutcome.Queued)
                        CoopMod.Logger.LogWarning("[SceneWrite] Teleport of object " + __instance.unique_id + " to '" + gd_point_tag +
                            "' was not sent through the scene lane: " + outcome + ". The stream does not carry it.");
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                SceneWriteTeleportLane.End(__instance);
            }
        }

        /// <summary>
        /// True when the scene lane takes this teleport: the running node is the teleport node on a guest, its Who port holds this
        /// shared object, and a live token covers it. It sends nothing. The cutscene actor registration asks it before the native call
        /// (NpcVisualSync), so one path carries the teleport.
        /// </summary>
        internal static bool TeleportLaneTakes(WorldGameObject target, string gdPointTag, bool dontMoveCamera)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                bool shared = target != null && SceneWrite_IsShared(target);
                bool acts = shared && NodeActsOnPort(frame, "Who", target);
                if (!SceneWriteWorldMovementRules.TeleportSendMayTake(frame.Kind, SceneWriteLive.IsGuestRun(), shared, acts))
                    return false;
                if (string.IsNullOrEmpty(gdPointTag))
                    return false;
                return SceneWriteGuestLive.WouldTake(frame.Kind, target.unique_id, TeleportLiterals(gdPointTag, dontMoveCamera));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static SceneWriteLiteral[] TeleportLiterals(string gdPointTag, bool dontMoveCamera)
        {
            return new[]
            {
                Literal(SceneWriteFamilyAppliers.TeleportTagName, gdPointTag),
                Literal(SceneWriteFamilyAppliers.TeleportDontMoveName, dontMoveCamera ? "true" : "false"),
            };
        }

        /// <summary>
        /// Flow_StopAnyMovement's stop of an NPC (note DC). The stop is captured on the movement component's StopMovement. The prefix runs
        /// first (Priority.First), so it reads whether the runner holds the NPC's story walk before the story walk stop lane clears it. A
        /// held walk already has its stop on that lane, so it is not sent again. The player branch (is_player) is never sent.
        /// </summary>
        [HarmonyPatch(typeof(MovementComponent), nameof(MovementComponent.StopMovement))]
        [HarmonyPriority(Priority.First)]
        [HarmonyPrefix]
        internal static void StopMovement_Prefix(MovementComponent __instance, out bool __state)
        {
            __state = false;
            try
            {
                // Only the running stop node on a guest reads the walk; every other StopMovement call returns here.
                if (SceneWriteGuestLive.CurrentFrame().Kind != SceneWriteFamilyAppliers.StopAnyMovementKind || !SceneWriteLive.IsGuestRun())
                    return;
                __state = SpawnSync.Instance != null && SpawnSync.Instance.RunnerHoldsStoryWalk(__instance?.wgo);
            }
            catch (Exception)
            {
                __state = false;
            }
        }

        [HarmonyPatch(typeof(MovementComponent), nameof(MovementComponent.StopMovement))]
        [HarmonyPostfix]
        internal static void StopMovement_Postfix(MovementComponent __instance, bool __state)
        {
            Safely(() =>
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                WorldGameObject target = __instance?.wgo;
                bool shared = target != null && SceneWrite_IsShared(target);
                bool npc = shared && target.obj_def != null && target.obj_def.IsNPC();
                bool acts = shared && NodeActsOnPort(frame, "WGO", target);
                if (!SceneWriteWorldMovementRules.StopSendMayTake(frame.Kind, SceneWriteLive.IsGuestRun(), shared, npc, acts, __state))
                    return;
                SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.StopAnyMovementKind, target.unique_id);
            });
        }

        /// <summary>True when the node's named WGO port holds this object (an unfed port holds none, so nothing matches).</summary>
        private static bool NodeActsOnPort(SceneWriteNodeFrame frame, string port, WorldGameObject target)
        {
            return frame.Node != null && SceneWriteGuestLive.TryReadPort(frame.Node, port, out WorldGameObject held) &&
                held != null && ReferenceEquals(held, target);
        }

        private static bool SceneWrite_IsShared(WorldGameObject target)
        {
            return SceneWriteWorldMovementRules.IsSharedTarget(target.unique_id, target.is_player,
                target.GetComponent<PlayerComponent>() != null);
        }

        /// <summary>
        /// One parameter write of the running node of <paramref name="kind"/>, on the object the native call touched. The frame is
        /// read first, so a call outside those nodes costs one check and sends nothing.
        /// </summary>
        private static void WorldParamSend(string kind, WorldGameObject target, string name, float value)
        {
            try
            {
                if (SceneWriteGuestLive.CurrentFrame().Kind != kind || target == null || target.unique_id <= 0L)
                    return;
                if (target.is_player || target.GetComponent<PlayerComponent>() != null)
                    return;
                SceneWriteGuestLive.Write(kind, target.unique_id, new[]
                {
                    Literal("Param name", name),
                    Literal("Value", value.ToString("R", CultureInfo.InvariantCulture)),
                });
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Flow_DisableGDPoint: the native SetActive has run on the GD point's object (ObserveSetActive, GDPointStateFlowPatch). Sends
        /// the point's tag and the enable flag only while the running node is that kind on a guest. The tag is read from the registry,
        /// and a point whose object or tag is not unique sends nothing.
        /// </summary>
        /// <summary>
        /// True when a guest's Flow_DisableGDPoint under a live token takes this point change through the scene lane. The member
        /// event for the change (ZoneNavSync) is then not captured, so the write is sent once. Read before the native call.
        /// </summary>
        internal static bool GDPointLaneOwns(GameObject target)
        {
            try
            {
                if (SceneWriteGuestLive.CurrentFrame().Kind != SceneWriteFamilyAppliers.DisableGDPointKind || !SceneWriteLive.IsGuestRun())
                    return false;
                return SceneWriteLive.GDPointTagOf(target) != null && SceneWriteGuestLive.CoversCurrentNode();
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void GDPointActivated(GameObject target, bool enabled)
        {
            Safely(() =>
            {
                if (SceneWriteGuestLive.CurrentFrame().Kind != SceneWriteFamilyAppliers.DisableGDPointKind || !SceneWriteLive.IsGuestRun())
                    return;
                string tag = SceneWriteLive.GDPointTagOf(target);
                if (tag == null)
                    return;
                Send(SceneWriteFamilyAppliers.DisableGDPointKind, Literal(SceneWriteFamilyAppliers.GDPointName, tag),
                    Literal(SceneWriteFamilyAppliers.GDPointEnableName, enabled ? "true" : "false"));
            });
        }

        /// <summary>
        /// Flow_EnableGlobalCraftControl: the node's own store of the save flag has run (the postfix in StoryFlowEnableCraftControlPatch
        /// calls it with the flag the node left). Sends the flag only while the running node is that kind on a guest.
        /// </summary>
        internal static void GlobalCraftControlWritten(bool value)
        {
            Send(SceneWriteFamilyAppliers.EnableGlobalCraftControlKind, Literal("Enabled", value ? "true" : "false"));
        }

        /// <summary>
        /// Flow_SetCustomTag: the node's own store of the object's custom_tag has run (the transpiler in SceneWriteCustomTagPatch calls
        /// it right after the store). Sends the object's identity and the tag only while the running node is that kind on a guest, and
        /// never a player character's object.
        /// </summary>
        internal static void CustomTagWritten(WorldGameObject target, string tag)
        {
            try
            {
                if (SceneWriteGuestLive.CurrentFrame().Kind != SceneWriteFamilyAppliers.SetCustomTagKind || !SceneWriteLive.IsGuestRun())
                    return;
                if (!IsSharedObject(target))
                    return;
                SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.SetCustomTagKind, target.unique_id,
                    new[] { Literal(SceneWriteFamilyAppliers.CustomTagPort, tag ?? string.Empty) });
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Flow_AlwaysEnableChunk: the native store of the chunk's always_active has run (the transpiler in SceneWriteChunkPatches
        /// calls it right after the store). Sends the object's identity and the flag only while the running node is that kind on a
        /// guest, and never a player character's object.
        /// </summary>
        internal static void ChunkWritten(ChunkedGameObject chunk, bool value)
        {
            try
            {
                if (SceneWriteGuestLive.CurrentFrame().Kind != SceneWriteFamilyAppliers.AlwaysEnableChunkKind || !SceneWriteLive.IsGuestRun())
                    return;
                WorldGameObject target = chunk == null ? null : chunk.GetComponent<WorldGameObject>();
                if (!IsSharedObject(target))
                    return;
                SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.AlwaysEnableChunkKind, target.unique_id,
                    new[] { Literal(SceneWriteFamilyAppliers.AlwaysEnableName, value ? "true" : "false") });
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Flow_AddInteractionEvent on a guest's running node. The write goes to the host through the scene lane, so this returns true
        /// and the member edit (SpawnSync.NotifyInteractionEventsChanged, an unchecked member lane) must not also send it. Returns false,
        /// and changes nothing, on the host, offline, outside that node, or for an object that cannot be named.
        /// </summary>
        internal static bool InteractionEventAdded(WorldGameObject target, string eventId)
        {
            try
            {
                if (SceneWriteGuestLive.CurrentFrame().Kind != SceneWriteFamilyAppliers.AddInteractionEventKind || !SceneWriteLive.IsGuestRun() ||
                    !IsSharedObject(target) || !SceneWriteGuestLive.CoversCurrentNode())
                    return false;
                SendInteractionEvent(SceneWriteFamilyAppliers.AddInteractionEventKind, target, eventId);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Flow_RemoveInteractionEvent on a guest's running node, after the native removal removed the event.</summary>
        internal static void InteractionEventRemoved(WorldGameObject target, string eventId)
        {
            Safely(() =>
            {
                if (SceneWriteGuestLive.CurrentFrame().Kind != SceneWriteFamilyAppliers.RemoveInteractionEventKind || !SceneWriteLive.IsGuestRun() ||
                    !IsSharedObject(target))
                    return;
                SendInteractionEvent(SceneWriteFamilyAppliers.RemoveInteractionEventKind, target, eventId);
            });
        }

        private static void SendInteractionEvent(string kind, WorldGameObject target, string eventId)
        {
            SceneWriteGuestLive.Write(kind, target.unique_id, new[] { Literal(SceneWriteFamilyAppliers.InteractionEventName, eventId) });
        }

        /// <summary>
        /// Flow_DestroyWGO and Flow_DestroyWGOIfNotNull under a live token: the node's destroy of <paramref name="target"/> goes
        /// through the scene lane, host-first. True when the lane takes the write (sent, or queued behind an open start), so
        /// the caller skips the native destroy and its member notice; the host's destroy then reaches this guest. False, and
        /// changes nothing, for any other node, outside a token, or an object the node does not act on.
        /// </summary>
        internal static bool DestroyLaneTakes(WorldGameObject target)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind == SceneWriteFamilyAppliers.DestroyWGOOrStagesKind)
                    return HoldsStageDestroy(frame.Node, target);
                if (frame.Kind == SceneWriteFamilyAppliers.DestroyWGOsListKind)
                    return SceneWriteTavernEventPatches.DestroyListHolds(target);
                if (!IsDestroyKind(frame.Kind) || !SceneWriteLive.IsGuestRun() || WGODestructionSync.IsProcessingRemote ||
                    !IsSharedObject(target) || !NodeActsOn(frame, target))
                    return false;
                return Takes(SceneWriteGuestLive.Write(frame.Kind, target.unique_id));
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Flow_SpawnWGO under a live token (note DE). The native GS.Spawn has run and created the node's object, which later nodes
        /// read. The object takes a temporary ID, and the write sends the spawn's literals and the point's coordinates. The host spawns
        /// the canonical object, and its answer gives this object that ID. A write the lane does not take leaves the object under its
        /// native ID. Flow_SpawnNPC is not captured here (its node's copy port name cannot be carried, see HOST_COMMAND_PATH.md).
        /// </summary>
        [HarmonyPatch(typeof(GS), "Spawn")]
        [HarmonyPostfix]
        internal static void SpawnWGO_Postfix(string obj_id, Transform pos, string custom_tag, WorldGameObject __result)
        {
            Safely(() => SpawnThroughLane(obj_id, pos, custom_tag, __result));
        }

        private static void SpawnThroughLane(string objId, Transform point, string customTag, WorldGameObject wgo)
        {
            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            if (frame.Kind != SceneWriteFamilyAppliers.SpawnWGOKind || frame.Node == null || string.IsNullOrEmpty(objId) ||
                !SceneWriteLive.IsGuestRun() || !IsSharedObject(wgo))
                return;
            SpawnSync sync = SpawnSync.Instance;
            if (sync == null || !SceneWriteGuestLive.CoversCurrentNode())
                return;

            // The node's own flag, read from its port as its native call reads it. A port that cannot be read sends nothing.
            var written = new System.Collections.Generic.List<SceneWriteLiteral>();
            if (!SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.SpawnDoOnCameName, out bool onCame))
                return;
            written.Add(Literal(SceneWriteFamilyAppliers.SpawnDoOnCameName, onCame ? "true" : "false"));

            // GS.Spawn places the object at the point's position alone, so that position is the point the host spawns at.
            Vector3 position = point != null ? point.position : Vector3.zero;
            written.Add(Literal(SceneWriteFamilyAppliers.SpawnObjectIdName, objId));
            written.Add(Literal(SceneWriteFamilyAppliers.SpawnCustomTagName, customTag ?? string.Empty));
            written.Add(Literal(SceneWriteFamilyAppliers.SpawnPointXName, position.x.ToString("R", CultureInfo.InvariantCulture)));
            written.Add(Literal(SceneWriteFamilyAppliers.SpawnPointYName, position.y.ToString("R", CultureInfo.InvariantCulture)));
            written.Add(Literal(SceneWriteFamilyAppliers.SpawnPointZName, position.z.ToString("R", CultureInfo.InvariantCulture)));

            long nativeUniqueId = wgo.unique_id;
            long temporaryUniqueId = sync.ReserveSceneSpawnTemporaryId(wgo);
            if (temporaryUniqueId == 0L)
                return;
            // The creation is recorded before the write goes out, so an answer that comes back at once finds it. A write the
            // lane does not take removes the record again below.
            sync.NoteSceneSpawnWrite(wgo, temporaryUniqueId, objId, position);
            SceneWriteSendOutcome outcome = SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.SpawnWGOKind, 0L, written.ToArray(),
                (code, canonicalUniqueId) => sync.ApplySceneSpawnAnswer(wgo, temporaryUniqueId, objId, code, canonicalUniqueId));
            if (outcome != SceneWriteSendOutcome.Sent && outcome != SceneWriteSendOutcome.Queued)
                sync.ReleaseSceneSpawnTemporaryId(wgo, temporaryUniqueId, nativeUniqueId);
        }

        /// <summary>The destroys a running Flow_DestroyWGOOrStages has sent. Each of its objects stays until the host's destroy arrives.</summary>
        private sealed class PendingStageDestroys
        {
            public object Node;
            public System.Collections.Generic.List<WorldGameObject> Targets;
        }

        private static readonly System.Collections.Generic.List<PendingStageDestroys> pendingStageDestroys =
            new System.Collections.Generic.List<PendingStageDestroys>();

        /// <summary>
        /// Flow_DestroyWGOOrStages, before its native body runs (note d-cov5b2). The body's lookup is repeated from the node's own ports: one object
        /// with the named obj id at the world position, else every object of the first stage ID found there (the body destroys the same objects).
        /// They go through the scene lane as one list, host-first. When the lane takes it, the body's native destroys of those objects are held
        /// (<see cref="DestroyLaneTakes"/>), and the host's destroy reaches this guest. A lookup that finds nothing, an object that is not shared, or a
        /// list the lane does not take changes nothing, and the body runs as before.
        /// </summary>
        internal static void BeginStageDestroys(FlowCanvas.FlowNode node)
        {
            Safely(() => SendStageDestroys(node));
        }

        private static void SendStageDestroys(FlowCanvas.FlowNode node)
        {
            if (node == null || !SceneWriteLive.IsGuestRun())
                return;
            if (!SceneWriteGuestLive.TryReadPort(node, SceneWriteFamilyAppliers.DestroyStagesObjIdName, out string objId) || string.IsNullOrEmpty(objId))
                return;
            if (!SceneWriteGuestLive.TryReadPort(node, "world position", out Vector2 coords))
                return;

            System.Collections.Generic.List<WorldGameObject> targets = null;
            System.Collections.Generic.List<WorldGameObject> found = WorldMap.FindWGOs(new[] { objId }, coords, string.Empty);
            if (found != null && found.Count > 0)
            {
                targets = new System.Collections.Generic.List<WorldGameObject> { found[0] };
            }
            else
            {
                string[] stages = objId.GetStagesOfWGO();
                if (stages == null || stages.Length == 0)
                    return;
                targets = WorldMap.FindWGOs(stages, coords, string.Empty);
            }

            if (targets == null || targets.Count == 0)
                return;
            var ids = new long[targets.Count];
            for (int i = 0; i < targets.Count; i++)
            {
                if (!IsSharedObject(targets[i]))
                    return;
                ids[i] = targets[i].unique_id;
            }

            if (!Takes(SceneWriteGuestLive.WriteTargets(SceneWriteFamilyAppliers.DestroyWGOOrStagesKind, ids,
                    new[] { Literal(SceneWriteFamilyAppliers.DestroyStagesObjIdName, objId) }, null)))
                return;
            pendingStageDestroys.Add(new PendingStageDestroys { Node = node, Targets = targets });
        }

        /// <summary>True when the object is one of the destroys this running Flow_DestroyWGOOrStages has sent, so its native destroy is held.</summary>
        private static bool HoldsStageDestroy(object node, WorldGameObject target)
        {
            if (target == null)
                return false;
            foreach (PendingStageDestroys pending in pendingStageDestroys)
            {
                if (ReferenceEquals(pending.Node, node) && pending.Targets.Contains(target))
                    return true;
            }

            return false;
        }

        /// <summary>The node's flow input has returned: its held destroys are released. Only that node's entry is removed.</summary>
        internal static void EndStageDestroys(FlowCanvas.FlowNode node)
        {
            for (int i = pendingStageDestroys.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(pendingStageDestroys[i].Node, node))
                {
                    pendingStageDestroys.RemoveAt(i);
                    return;
                }
            }
        }

        /// <summary>
        /// Flow_ChangeWGO under a live token: the node's replacement of <paramref name="target"/> with <paramref name="newObjId"/>
        /// goes through the scene lane, host-first (the same rule as <see cref="DestroyLaneTakes"/>). True when the lane takes it.
        /// </summary>
        internal static bool ReplaceLaneTakes(WorldGameObject target, string newObjId)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.ChangeWGOKind || !SceneWriteLive.IsGuestRun() ||
                    SpawnSync.IsApplyingCanonicalWgoState || !IsSharedObject(target) ||
                    string.IsNullOrEmpty(newObjId) || !NodeActsOn(frame, target))
                    return false;
                return Takes(SceneWriteGuestLive.Write(frame.Kind, target.unique_id,
                    new[] { Literal(SceneWriteFamilyAppliers.ChangeWGOObjIdName, newObjId) }));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsDestroyKind(string kind)
        {
            return kind == SceneWriteFamilyAppliers.DestroyWGOKind || kind == SceneWriteFamilyAppliers.DestroyWGOIfNotNullKind;
        }

        /// <summary>
        /// True when the running node acts on this object: its WGO port holds it, or the port is empty and the node's owner is it
        /// (MyFlowNode.WGOParamOrSelf). Flow_DestroyWGOIfNotNull does nothing for an empty port, so its owner is not used. An
        /// unreadable port names nothing.
        /// </summary>
        private static bool NodeActsOn(SceneWriteNodeFrame frame, WorldGameObject target)
        {
            if (frame.Node == null || !SceneWriteGuestLive.TryReadPort(frame.Node, "WGO", out WorldGameObject port))
                return false;
            if (port != null)
                return ReferenceEquals(port, target);
            if (frame.Kind == SceneWriteFamilyAppliers.DestroyWGOIfNotNullKind)
                return false;
            return frame.Node is FlowCanvas.FlowNode node &&
                ReferenceEquals(FlowCanvas.Nodes.MyFlowNode.GetWGOFromNode(node), target);
        }

        private static bool Takes(SceneWriteSendOutcome outcome)
        {
            return outcome == SceneWriteSendOutcome.Sent || outcome == SceneWriteSendOutcome.Queued;
        }

        /// <summary>A world object the scene lane can name: it has a positive shared identity and is not a player character's.</summary>
        internal static bool IsSharedObject(WorldGameObject target)
        {
            return target != null && target.unique_id > 0L && !target.is_player && target.GetComponent<PlayerComponent>() == null;
        }

        /// <summary>
        /// The stock placement of Flow_RemoveNPCToStock or Flow_SpawnNPCFromStock (note d-cov5g1), after the native move reached its point (the
        /// node's OnCameToGDPoint). Sends the placement through the scene lane and returns true when the lane takes it. The canonical Flow placement
        /// request is then not sent for this arrival, so the write has one path (note DC). False, with nothing sent, for any other arrival.
        /// </summary>
        internal static bool StockPlacementTaken(WorldGameObject npc, GDPoint point)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (point == null || !IsSharedObject(npc) || !StockLiterals(frame, out string destination, out SceneWriteLiteral[] written) ||
                    point.gd_tag != destination)
                    return false;
                return Takes(SceneWriteGuestLive.Write(frame.Kind, npc.unique_id, written));
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// True when the scene lane would take the stock placement of Flow_RemoveNPCToStock for this NPC, with nothing sent. The NPC's cutscene actor
        /// registration asks it before the native move (NpcVisualSync), so the placement is carried by one path only (note DC).
        /// </summary>
        internal static bool StockLaneOwnsRegistration(object node, WorldGameObject actor)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (node == null || !ReferenceEquals(frame.Node, node) || frame.Kind != SceneWriteFamilyAppliers.RemoveNPCToStockKind ||
                    !IsSharedObject(actor) || !StockLiterals(frame, out _, out SceneWriteLiteral[] written))
                    return false;
                return SceneWriteGuestLive.WouldTake(frame.Kind, actor.unique_id, written);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// The request of a stock placement from the running node's own ports: the destination tag as the node reads it (its literal, or the value a
        /// connection feeds it), and for a spawn its lookup ports. The destination is the point the host must resolve. False when a port cannot be read.
        /// </summary>
        private static bool StockLiterals(SceneWriteNodeFrame frame, out string destination, out SceneWriteLiteral[] written)
        {
            destination = null;
            written = null;
            if (!SceneWriteStockRequest.IsPlacementKind(frame.Kind) || frame.Node == null || !SceneWriteLive.IsGuestRun())
                return false;
            if (!SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.PlacementGDPointName, out string tag) || tag == null)
                return false;
            destination = SceneWriteFamilyAppliers.PlacementTag(frame.Kind, tag);
            var list = new System.Collections.Generic.List<SceneWriteLiteral> { Literal(SceneWriteFamilyAppliers.PlacementGDPointName, tag) };
            if (frame.Kind == SceneWriteFamilyAppliers.SpawnNPCFromStockKind)
            {
                if (!SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.StockObjIdName, out string objId) || objId == null ||
                    !SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.StockCustomTagName, out string customTag) ||
                    customTag == null)
                    return false;
                list.Add(Literal(SceneWriteFamilyAppliers.StockObjIdName, objId));
                list.Add(Literal(SceneWriteFamilyAppliers.StockCustomTagName, customTag));
            }

            written = list.ToArray();
            return true;
        }

        /// <summary>
        /// The camp and tent kinds of note d-cov5h. Each prefix runs only while its node is running under a live token on a guest. When the
        /// scene lane takes the write, the native call is skipped here, so the host alone makes it and the camp's state reaches the guest by
        /// the host's own sync. A write the lane does not take runs the native call as before.
        /// </summary>
        [HarmonyPatch(typeof(DLCRefugees.RefugeesCampEngine), "UpdateRefugeeCampValues")]
        [HarmonyPrefix]
        internal static bool UpdateRefugeeCampValues_Prefix(float happiness_delta, DLCRefugees.RefugeesCampEngine.UpdateHappinessItemsMode mode)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.UpdateRefugeeHappinessKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                    return true;
                var written = new[]
                {
                    Literal(SceneWriteFamilyAppliers.HappinessDeltaName, happiness_delta.ToString("R", CultureInfo.InvariantCulture)),
                    Literal(SceneWriteFamilyAppliers.HappinessModeName, mode.ToString()),
                };
                return !Takes(SceneWriteGuestLive.Write(frame.Kind, 0L, written));
            }
            catch (Exception)
            {
                return true;
            }
        }

        [HarmonyPatch(typeof(DLCRefugees.RefugeesCampEngine), "PlaceRoadAndAuxiliaryForTent")]
        [HarmonyPrefix]
        internal static bool PlaceRoadAndAuxiliaryForTent_Prefix(WorldGameObject tent_wgo)
        {
            return TentLaneLeavesNative(SceneWriteFamilyAppliers.PlaceRoadForTentKind, tent_wgo);
        }

        [HarmonyPatch(typeof(DLCRefugees.RefugeesCampEngine), "AddItemsOnTentAppear")]
        [HarmonyPrefix]
        internal static bool AddItemsOnTentAppear_Prefix(WorldGameObject tent_object)
        {
            return TentLaneLeavesNative(SceneWriteFamilyAppliers.AddPlaceItemsToTentKind, tent_object);
        }

        /// <summary>True when the native call should still run: not this node's kind, not a guest's live run, or the lane refuses the write.</summary>
        private static bool TentLaneLeavesNative(string kind, WorldGameObject tent)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != kind || frame.Node == null || !SceneWriteLive.IsGuestRun() || !IsSharedObject(tent))
                    return true;
                return !Takes(SceneWriteGuestLive.Write(kind, tent.unique_id));
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>
        /// FLow_RemoveNPCFromKnownNPCList: the node's NPC ID goes to the host, which removes the record on its own list. The native removal
        /// is skipped only when the lane takes the write.
        /// </summary>
        [HarmonyPatch(typeof(KnownNPCList), "RemoveNPC")]
        [HarmonyPrefix]
        internal static bool RemoveNPC_Prefix(string npc_id)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.RemoveNPCFromKnownNPCListKind || frame.Node == null || !SceneWriteLive.IsGuestRun() ||
                    npc_id == null)
                    return true;
                return !Takes(SceneWriteGuestLive.Write(frame.Kind, 0L, new[] { Literal(SceneWriteFamilyAppliers.KnownNPCIdName, npc_id) }));
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static SceneWriteLiteral Literal(string name, string value)
        {
            return new SceneWriteLiteral(name, value);
        }

        /// <summary>
        /// Flow_ChangeWGO's native replace, under a live token that takes it: the native ReplaceWithObject is skipped (Harmony
        /// prefix), so the local copy keeps its state until the host's replacement arrives. A refused or unsent write runs the
        /// native call as before.
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), "ReplaceWithObject", new[] { typeof(string), typeof(bool), typeof(int) })]
        [HarmonyPrefix]
        internal static bool ChangeWGO_Prefix(WorldGameObject __instance, string new_obj_id)
        {
            return !ReplaceLaneTakes(__instance, new_obj_id);
        }

        /// <summary>
        /// Native inventory calls that the scene lane took over on this guest (note d-cov5g3). The item postfix and the member
        /// capture read it, so a taken write is not also carried by the member inventory lane (note DC: one path).
        /// </summary>
        private static int skippedNativeCalls;

        /// <summary>True while a native inventory call is skipped because the scene lane took its write.</summary>
        internal static bool IsNativeWriteSkipped => skippedNativeCalls > 0;

        /// <summary>
        /// Flow_AddItemToWGO under a live token: the node's add of a plain item to a shared object goes through the scene lane. The lane
        /// takes it when the local check says the add fits; then the native add is skipped (so the member inventory lane never sees it),
        /// and the node's result is the local check's. A refused or unsent add runs natively as before.
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", new[] { typeof(Item) })]
        [HarmonyPriority(Priority.First)]
        [HarmonyPrefix]
        internal static bool AddItemToWGO_Prefix(WorldGameObject __instance, Item item, ref bool __result, out bool __state)
        {
            __state = false;
            try
            {
                if (!AddItemLaneTakes(__instance, item, out bool predicted))
                    return true;
                __result = predicted;
                __state = true;
                skippedNativeCalls++;
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", new[] { typeof(Item) })]
        [HarmonyFinalizer]
        internal static Exception AddItemToWGO_Finalizer(bool __state, Exception __exception)
        {
            if (__state)
                skippedNativeCalls--;
            return __exception;
        }

        private static bool AddItemLaneTakes(WorldGameObject target, Item item, out bool predicted)
        {
            predicted = false;
            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            if (frame.Kind != SceneWriteFamilyAppliers.AddItemToWGOKind || frame.Node == null || !SceneWriteLive.IsGuestRun() ||
                !IsSharedObject(target) || target.data == null || !NodeActsOnPort(frame, "WGO", target) || !IsPlainItem(item))
                return false;
            // An add the local check refuses changes nothing natively either, so nothing is sent for it.
            if (!target.data.CanAddItem(item, true, true))
                return false;
            if (!SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.OneHandSlotName, out bool oneHand))
                return false;
            SceneWriteSendOutcome outcome = SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.AddItemToWGOKind, target.unique_id,
                new[]
                {
                    Literal(SceneWriteFamilyAppliers.ItemIdName, item.id),
                    Literal(SceneWriteFamilyAppliers.ItemCountName, item.value.ToString(CultureInfo.InvariantCulture)),
                    Literal(SceneWriteFamilyAppliers.OneHandSlotName, oneHand ? "true" : "false"),
                });
            predicted = Takes(outcome);
            return predicted;
        }

        /// <summary>
        /// Flow_RemoveItemFromInventory under a live token: the node's removal from a shared object's inventory goes through the scene lane. The
        /// node's literal ID and count are sent as the node reads them, with the item object's ID and count when the node removes its object. A
        /// taken removal skips the native call (so the member inventory lane never sees it). A refused or unsent removal runs natively as before.
        /// </summary>
        [HarmonyPatch(typeof(Item), "RemoveItem", new[] { typeof(Item), typeof(int), typeof(Item) })]
        [HarmonyPriority(Priority.First)]
        [HarmonyPrefix]
        internal static bool RemoveItemFromInventory_Prefix(Item __instance, Item item, int count, out bool __state)
        {
            __state = false;
            try
            {
                if (!RemoveItemLaneTakes(__instance, item, count))
                    return true;
                __state = true;
                skippedNativeCalls++;
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }

        [HarmonyPatch(typeof(Item), "RemoveItem", new[] { typeof(Item), typeof(int), typeof(Item) })]
        [HarmonyFinalizer]
        internal static Exception RemoveItemFromInventory_Finalizer(bool __state, Exception __exception)
        {
            if (__state)
                skippedNativeCalls--;
            return __exception;
        }

        private static bool RemoveItemLaneTakes(Item container, Item item, int count)
        {
            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            if (frame.Kind != SceneWriteFamilyAppliers.RemoveItemFromInventoryKind || frame.Node == null || !SceneWriteLive.IsGuestRun() ||
                container == null || item == null)
                return false;
            WorldGameObject target = ResolveNodeWgo(frame);
            if (!IsSharedObject(target) || target.data == null || !ReferenceEquals(target.data, container))
                return false;
            if (!SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.ItemIdName, out string portId) || portId == null ||
                !SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.ItemCountName, out int portCount) ||
                !SceneWriteGuestLive.TryReadPort(frame.Node, "Item", out Item portItem))
                return false;

            // The node's own branch: its item object when that is not empty, otherwise a new item of its ID and count.
            bool fromObject = portItem != null && !portItem.IsEmpty();
            if (fromObject ? !ReferenceEquals(item, portItem) : (item.id != portId || item.value != portCount))
                return false;
            var written = new System.Collections.Generic.List<SceneWriteLiteral>
            {
                Literal(SceneWriteFamilyAppliers.ItemIdName, portId),
                Literal(SceneWriteFamilyAppliers.ItemCountName, portCount.ToString(CultureInfo.InvariantCulture)),
                Literal(SceneWriteFamilyAppliers.FromItemObjectName, fromObject ? "true" : "false"),
            };
            if (fromObject)
            {
                if (!IsPlainItem(item))
                    return false;
                int objectCount = count == 0 ? item.value : count;
                written.Add(Literal(SceneWriteFamilyAppliers.ObjectItemIdName, item.id));
                written.Add(Literal(SceneWriteFamilyAppliers.ObjectItemCountName, objectCount.ToString(CultureInfo.InvariantCulture)));
            }

            return Takes(SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.RemoveItemFromInventoryKind, target.unique_id, written.ToArray()));
        }

        /// <summary>
        /// Flow_SetGameResToWGO under a live token: the node's resources go through the scene lane before the node's native sets, one literal
        /// each. The container's own parameters are in no member lane (the member inventory fingerprint leaves them out), so the native sets
        /// stay local. A GameRes with more resources than one write holds is not sent, and that is logged.
        /// </summary>
        internal static void BeginGameRes()
        {
            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            if (frame.Kind != SceneWriteFamilyAppliers.SetGameResToWGOKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                return;
            if (!SceneWriteGuestLive.TryReadPort(frame.Node, "WGO", out WorldGameObject target) || !IsSharedObject(target))
                return;
            if (!SceneWriteGuestLive.TryReadPort(frame.Node, "GameRes", out GameRes res) || res == null)
                return;
            var types = res.Types;
            if (types == null || types.Count == 0)
                return;
            if (types.Count > SceneWriteFamilyAppliers.MaximumGameResPairs)
            {
                CoopMod.Logger.LogWarning("[SceneWrite] Set GameRes on object " + target.unique_id + " holds " + types.Count +
                    " resources; one write carries " + SceneWriteFamilyAppliers.MaximumGameResPairs + ". It was not sent through the scene lane.");
                return;
            }

            var written = new System.Collections.Generic.List<SceneWriteLiteral>();
            for (int i = 0; i < types.Count; i++)
            {
                string value = res.Get(types[i], 0f).ToString("R", CultureInfo.InvariantCulture);
                written.Add(Literal(SceneWriteFamilyAppliers.GameResKey(i + 1),
                    types[i] + SceneWriteFamilyAppliers.GameResSeparator + value));
            }

            SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.SetGameResToWGOKind, target.unique_id, written.ToArray());
        }

        /// <summary>The object whose inventory is cleared by the running Flow_ClearWGOInventory, with the items the node's clear removes.</summary>
        private sealed class PendingClear
        {
            public object Node;
            public WorldGameObject Target;
            public Item Data;
            public System.Collections.Generic.List<Item> Inventory;
            public System.Collections.Generic.List<Item> Items;
        }

        private static PendingClear pendingClear;

        /// <summary>
        /// Flow_ClearWGOInventory under a live token, before the node's native clear. When the scene lane takes the clear, the items are kept aside
        /// and put back at the redraw that the node runs straight after its clear (<see cref="PutBackClearedItems"/>), so the local copy keeps its
        /// state until the host's answer arrives. A refused clear runs natively as before.
        /// </summary>
        internal static void BeginClear()
        {
            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            if (frame.Kind != SceneWriteFamilyAppliers.ClearWGOInventoryKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                return;
            WorldGameObject target = ResolveNodeWgo(frame);
            if (!IsSharedObject(target) || target.data == null || target.data.inventory == null || target.data.inventory.Count == 0)
                return;
            if (!Takes(SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.ClearWGOInventoryKind, target.unique_id)))
                return;
            pendingClear = new PendingClear
            {
                Node = frame.Node,
                Target = target,
                Data = target.data,
                Inventory = target.data.inventory,
                Items = new System.Collections.Generic.List<Item>(target.data.inventory)
            };
        }

        /// <summary>The redraw of a cleared object puts its kept items back, in order, before the node's next flow output runs.</summary>
        internal static void PutBackClearedItems(WorldGameObject redrawn)
        {
            PendingClear pending = pendingClear;
            if (!IsCurrentClear(pending) || !ReferenceEquals(pending.Target, redrawn))
                return;
            pendingClear = null;
            pending.Inventory.AddRange(pending.Items);
        }

        /// <summary>The node's flow input ended: a clear whose redraw did not run puts its kept items back now.</summary>
        internal static void EndClear()
        {
            PendingClear pending = pendingClear;
            if (pending == null)
                return;
            pendingClear = null;
            if (!IsCurrentClear(pending))
                return;
            pending.Inventory.AddRange(pending.Items);
        }

        private static bool IsCurrentClear(PendingClear pending)
        {
            if (pending == null || !SceneWriteLive.IsGuestRun())
                return false;
            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            return frame.Kind == SceneWriteFamilyAppliers.ClearWGOInventoryKind &&
                ReferenceEquals(frame.Node, pending.Node) &&
                pending.Target != null &&
                ReferenceEquals(pending.Target.data, pending.Data) &&
                pending.Data != null &&
                ReferenceEquals(pending.Data.inventory, pending.Inventory) &&
                pending.Inventory != null;
        }

        [HarmonyPatch(typeof(WorldGameObject), "Redraw", new[] { typeof(bool), typeof(bool), typeof(bool) })]
        [HarmonyPostfix]
        internal static void ClearRedraw_Postfix(WorldGameObject __instance)
        {
            Safely(() => PutBackClearedItems(__instance));
        }

        /// <summary>
        /// Flow_SetVariationByIndex under a live token: the native variation change runs, then the index goes through the scene lane. No member
        /// lane carries an object's variation (the host's WGO state does), so there is no second path.
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), "SetVariationByIndex", new[] { typeof(int) })]
        [HarmonyPostfix]
        internal static void SetVariationByIndex_Postfix(WorldGameObject __instance, int index)
        {
            Safely(() =>
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.SetVariationByIndexKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                    return;
                if (!IsSharedObject(__instance) || !ReferenceEquals(ResolveNodeWgo(frame), __instance))
                    return;
                SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.SetVariationByIndexKind, __instance.unique_id,
                    new[] { Literal(SceneWriteFamilyAppliers.VariationIndexName, index.ToString(CultureInfo.InvariantCulture)) });
            });
        }

        /// <summary>The object the running node acts on: its WGO port, or the node's owner when the port is empty (MyFlowNode.WGOParamOrSelf).</summary>
        private static WorldGameObject ResolveNodeWgo(SceneWriteNodeFrame frame)
        {
            if (frame.Node == null)
                return null;
            if (SceneWriteGuestLive.TryReadPort(frame.Node, "WGO", out WorldGameObject port) && port != null)
                return port;
            return frame.Node is FlowCanvas.FlowNode node ? FlowCanvas.Nodes.MyFlowNode.GetWGOFromNode(node) : null;
        }

        /// <summary>
        /// True when the item holds only what a plain item of its ID and count holds: no parameters beyond the fresh item's, no contents, and
        /// the generation metadata of a fresh item. A plain item is the only item the wire can carry, so any other item is not sent.
        /// </summary>
        internal static bool IsPlainItem(Item item)
        {
            if (item == null || item.IsEmpty())
                return false;
            Item fresh = new Item(item.id, item.value);
            if (!SameResources(item.GetParams(), fresh.GetParams()))
                return false;
            return (item.inventory == null || item.inventory.Count == 0) &&
                (item.secondary_inventory == null || item.secondary_inventory.Count == 0) &&
                (item.multiquality_items == null || item.multiquality_items.Count == 0) &&
                item.linked_id == fresh.linked_id && item.chance_group == fresh.chance_group && item.is_unique == fresh.is_unique &&
                item.worker_unique_id == fresh.worker_unique_id && item.equipped_as == fresh.equipped_as &&
                string.Equals(item.drop_zone_id ?? string.Empty, fresh.drop_zone_id ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(item.sub_name ?? string.Empty, fresh.sub_name ?? string.Empty, StringComparison.Ordinal);
        }

        private static bool SameResources(GameRes held, GameRes fresh)
        {
            if (held == null || fresh == null)
                return held == fresh;
            // A resource at zero is no resource (the native cleanup drops such entries), so only the non-zero ones are compared.
            var heldValues = NonZeroResources(held);
            var freshValues = NonZeroResources(fresh);
            if (heldValues.Count != freshValues.Count)
                return false;
            foreach (System.Collections.Generic.KeyValuePair<string, float> pair in heldValues)
            {
                if (!freshValues.TryGetValue(pair.Key, out float value) || value != pair.Value)
                    return false;
            }

            return true;
        }

        private static System.Collections.Generic.Dictionary<string, float> NonZeroResources(GameRes res)
        {
            var values = new System.Collections.Generic.Dictionary<string, float>(StringComparer.Ordinal);
            foreach (string type in res.Types)
            {
                float value = res.Get(type, 0f);
                if (value != 0f)
                    values[type] = value;
            }

            return values;
        }

        /// <summary>
        /// Flow_StartCampLive: the native StartCampLive has run (the camp flags and the runner's parameter). The write carries no value: the
        /// host sets the camp flags. Only the running node of that kind sends.
        /// </summary>
        [HarmonyPatch(typeof(DLCRefugees.RefugeesCampEngine), "StartCampLive")]
        [HarmonyPostfix]
        internal static void StartCampLive_Postfix()
        {
            Send(SceneWriteFamilyAppliers.StartCampLiveKind);
        }

        /// <summary>
        /// Flow_TavernEngineAddGDPoint: the native AddGDPoint added the point (its list grew by one). The point is sent by its tag.
        /// </summary>
        [HarmonyPatch(typeof(PlayersTavernEngine), "AddGDPoint")]
        [HarmonyPrefix]
        internal static void AddGDPoint_Prefix(PlayersTavernEngine __instance, out int __state)
        {
            __state = __instance == null ? -1 : __instance.GetAvailablePointsList().Count;
        }

        [HarmonyPatch(typeof(PlayersTavernEngine), "AddGDPoint")]
        [HarmonyPostfix]
        internal static void AddGDPoint_Postfix(PlayersTavernEngine __instance, GDPoint gd_point, int __state)
        {
            Safely(() =>
            {
                if (__instance == null || gd_point == null || __state < 0 || __instance.GetAvailablePointsList().Count != __state + 1)
                    return;
                Send(SceneWriteFamilyAppliers.TavernAddGDPointKind, Literal(SceneWriteGDPointRequest.Name, gd_point.gd_tag));
            });
        }

        [ThreadStatic]
        private static bool tavernClearHeld;

        /// <summary>
        /// Flow_TavernWGOsClear, before its body: the objects of the eight shapes that the guest finds go to the host as one list. The hold is
        /// set only when the scene lane takes the list (sent or queued); a list it does not take leaves the body to run as before.
        /// </summary>
        internal static void TavernClearBegin()
        {
            tavernClearHeld = false;
            Safely(() =>
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.TavernWGOsClearKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                    return;
                var ids = new System.Collections.Generic.List<long>();
                foreach (SceneWriteFamilyAppliers.TavernClearShape shape in SceneWriteFamilyAppliers.TavernClearShapes)
                {
                    System.Collections.Generic.List<WorldGameObject> found =
                        WorldMap.FindWGOs(shape.Ids, new Vector2(shape.X, shape.Y), string.Empty);
                    if (found == null) continue;
                    foreach (WorldGameObject wgo in found)
                    {
                        if (IsSharedObject(wgo) && !ids.Contains(wgo.unique_id))
                            ids.Add(wgo.unique_id);
                    }
                }

                if (ids.Count == 0)
                    return;
                SceneWriteSendOutcome outcome = SceneWriteGuestLive.WriteTargets(SceneWriteFamilyAppliers.TavernWGOsClearKind, ids.ToArray(),
                    new SceneWriteLiteral[0], null);
                tavernClearHeld = Takes(outcome);
            });
        }

        /// <summary>Flow_TavernWGOsClear, after its body: the hold ends with the node's firing.</summary>
        internal static void TavernClearEnd()
        {
            tavernClearHeld = false;
        }

        /// <summary>True while a guest's Flow_TavernWGOsClear list is taken: the body's own WorldMap.DeleteWGO calls are skipped.</summary>
        internal static bool TavernClearDeleteHeld => tavernClearHeld;

        [HarmonyPatch(typeof(WorldMap), "DeleteWGO")]
        [HarmonyPrefix]
        internal static bool DeleteWGO_Prefix(ref bool __result)
        {
            if (!tavernClearHeld)
                return true;
            __result = true;
            return false;
        }

        /// <summary>
        /// Flow_SetDurabilityFoItems, after its body (the node's loop has set the durability of the grave's items). The grave is the node's Grave
        /// WGO, or the node's own object when that port is not fed (the node's WGOParamOrSelf).
        /// </summary>
        internal static void DurabilityWritten()
        {
            Safely(() =>
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.SetDurabilityKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                    return;
                if (!SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.DurabilityName, out float durability))
                    return;
                if (!SceneWriteGuestLive.TryReadPort(frame.Node, "Grave WGO", out WorldGameObject grave) || grave == null)
                    grave = NodeOwnWgo(frame.Node);
                if (!IsSharedObject(grave))
                    return;
                SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.SetDurabilityKind, grave.unique_id,
                    new[] { Literal(SceneWriteFamilyAppliers.DurabilityName, durability.ToString("R", CultureInfo.InvariantCulture)) });
            });
        }

        /// <summary>The node's own object (MyFlowNode.wgo), read by reflection. Null when the node has none.</summary>
        private static WorldGameObject NodeOwnWgo(object node)
        {
            System.Reflection.PropertyInfo property = node?.GetType().GetProperty("wgo", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            return property?.GetValue(node, null) as WorldGameObject;
        }

        /// <summary>
        /// Flow_ProcessMerchantTraiding, before its body: the guest names its pallet and the sold count the body is about to remove. The
        /// host's pallet must hold the same count. The body still runs on the guest, so the node's outputs are as before.
        /// </summary>
        internal static void MerchantTradePrefix()
        {
            Safely(() =>
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.MerchantTradeKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                    return;
                if (!SceneWriteGuestLive.TryReadPort(frame.Node, "Pallet", out WorldGameObject pallet) || !IsSharedObject(pallet) ||
                    pallet.data == null || pallet.data.inventory == null)
                    return;
                int sold = 0;
                foreach (Item item in pallet.data.inventory)
                {
                    if (item != null && item.definition != null && SceneWriteFamilyAppliers.IsMerchantSoldItemId(item.id))
                        sold += item.value;
                }

                SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.MerchantTradeKind, pallet.unique_id,
                    new[] { Literal(SceneWriteFamilyAppliers.MerchantSoldCountName, sold.ToString(CultureInfo.InvariantCulture)) });
            });
        }

        /// <summary>
        /// Refugees.Flow_SpawnNextRefugee and its craft variant, after the native spawn. The spawned object takes a temporary ID, and the host spawns
        /// the canonical refugee for the queue head the guest spawned (the head is the last entry of the already-spawned list). The answer
        /// gives the object its canonical ID, as Flow_SpawnWGO does (note DE, SpawnThroughLane).
        /// </summary>
        [HarmonyPatch(typeof(DLCRefugees.RefugeesCampEngine), "SpawnNextRefugeeAtTransform")]
        [HarmonyPostfix]
        internal static void SpawnNextRefugee_Postfix(Transform transform, string home_point_gd_tag, WorldGameObject __result)
        {
            Safely(() => SpawnRefugeeThroughLane(transform, home_point_gd_tag, __result));
        }

        private static void SpawnRefugeeThroughLane(Transform point, string homeTag, WorldGameObject wgo)
        {
            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            if (!SceneWriteFamilyAppliers.IsRefugeeSpawnKind(frame.Kind) || frame.Node == null || point == null || wgo == null ||
                !SceneWriteLive.IsGuestRun() || !IsSharedObject(wgo))
                return;
            SpawnSync sync = SpawnSync.Instance;
            if (sync == null || !SceneWriteGuestLive.CoversCurrentNode())
                return;
            DLCRefugees.RefugeeCampData camp = MainGame.me?.save?.refugees_camp_data;
            if (camp == null || camp.refugee_already_spawned_list == null || camp.refugee_already_spawned_list.Count == 0)
                return;
            DLCRefugees.RefugeeInfo spawned = camp.refugee_already_spawned_list[camp.refugee_already_spawned_list.Count - 1];
            if (spawned == null || string.IsNullOrEmpty(spawned.obj_id))
                return;

            Vector3 position = point.position;
            var written = new System.Collections.Generic.List<SceneWriteLiteral>
            {
                Literal(SceneWriteFamilyAppliers.RefugeeHeadObjIdName, spawned.obj_id),
                Literal(SceneWriteFamilyAppliers.RefugeeHeadTagName, spawned.custom_tag ?? string.Empty),
                Literal(SceneWriteFamilyAppliers.RefugeeHomeTagName, homeTag ?? string.Empty),
                Literal(SceneWriteFamilyAppliers.SpawnPointXName, position.x.ToString("R", CultureInfo.InvariantCulture)),
                Literal(SceneWriteFamilyAppliers.SpawnPointYName, position.y.ToString("R", CultureInfo.InvariantCulture)),
                Literal(SceneWriteFamilyAppliers.SpawnPointZName, position.z.ToString("R", CultureInfo.InvariantCulture)),
            };
            string objId = spawned.obj_id;
            long nativeUniqueId = wgo.unique_id;
            long temporaryUniqueId = sync.ReserveSceneSpawnTemporaryId(wgo);
            if (temporaryUniqueId == 0L)
                return;
            // The creation is recorded before the write goes out, so an answer that comes back at once finds it. A write the
            // lane does not take removes the record again below.
            sync.NoteSceneSpawnWrite(wgo, temporaryUniqueId, objId, position);
            SceneWriteSendOutcome outcome = SceneWriteGuestLive.Write(frame.Kind, 0L, written.ToArray(),
                (code, canonicalUniqueId) => sync.ApplySceneSpawnAnswer(wgo, temporaryUniqueId, objId, code, canonicalUniqueId));
            if (outcome != SceneWriteSendOutcome.Sent && outcome != SceneWriteSendOutcome.Queued)
                sync.ReleaseSceneSpawnTemporaryId(wgo, temporaryUniqueId, nativeUniqueId);
        }

        private static void Send(string kind, params SceneWriteLiteral[] written)
        {
            Safely(() => SceneWriteGuestLive.Write(kind, 0L, written));
        }

        private static void Safely(Action action)
        {
            try
            {
                action();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>Flow_SetDurabilityFoItems: the capture runs after the node's body, on its RegisterPorts callback.</summary>
    [HarmonyPatch]
    internal static class SceneWriteDurabilityCapture
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            System.Reflection.MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(FlowCanvas.Nodes.Flow_SetDurabilityFoItems));
            if (callback != null) yield return callback;
        }

        [HarmonyPostfix]
        internal static void Postfix()
        {
            SceneWriteFamilyPatches.DurabilityWritten();
        }
    }

    /// <summary>Flow_ProcessMerchantTraiding: the capture runs before the node's body, on its RegisterPorts callback.</summary>
    [HarmonyPatch]
    internal static class SceneWriteMerchantCapture
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            System.Reflection.MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(FlowCanvas.Nodes.Flow_ProcessMerchantTraiding));
            if (callback != null) yield return callback;
        }

        [HarmonyPrefix]
        internal static void Prefix()
        {
            SceneWriteFamilyPatches.MerchantTradePrefix();
        }
    }

    /// <summary>
    /// Flow_TavernWGOsClear: before its body, the eight shapes' objects go to the host as one list, when the scene lane takes it. While that
    /// list is held, the body's own WorldMap.DeleteWGO calls are skipped (see <see cref="SceneWriteFamilyPatches.TavernClearDeleteHeld"/>).
    /// The hold ends after the body. A list the lane does not take changes nothing, and the body runs as before.
    /// </summary>
    [HarmonyPatch]
    internal static class SceneWriteTavernClearCapture
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            System.Reflection.MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(FlowCanvas.Nodes.Flow_TavernWGOsClear));
            if (callback != null) yield return callback;
        }

        [HarmonyPrefix]
        internal static void Prefix()
        {
            SceneWriteFamilyPatches.TavernClearBegin();
        }

        [HarmonyPostfix]
        internal static void Postfix()
        {
            SceneWriteFamilyPatches.TavernClearEnd();
        }
    }
}
