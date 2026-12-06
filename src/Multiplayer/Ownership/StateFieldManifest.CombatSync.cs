namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string CombatSyncFile = "Multiplayer/Gameplay/CombatSync.cs";
        private const string CombatSyncDropCreateFile = "Multiplayer/Gameplay/CombatSync.DropCreate.cs";
        private const string CombatSyncDropPositionFile = "Multiplayer/Gameplay/CombatSync.DropPosition.cs";
        private const string CombatSyncFloorDropsFile = "Multiplayer/Gameplay/CombatSync.FloorDrops.cs";
        private const string FloorDropFrameCodecFile = "Multiplayer/Progression/FloorDropFrameCodec.cs";
        private const string CombatSyncDropClaimsFile = "Multiplayer/Gameplay/CombatSync.DropClaims.cs";
        private const string CombatSyncMobTargetsFile = "Multiplayer/Gameplay/CombatSync.MobTargets.cs";
        private const string CombatSyncSpawnersFile = "Multiplayer/Gameplay/CombatSync.Spawners.cs";
        private const string CombatDeathFrameFile = "Multiplayer/Gameplay/CombatDeathFrameCodec.cs";
        private const string CombatSyncPatchesFile = "Patches/Online/Gameplay/CombatSyncPatches.cs";

        // The CombatSync frame (opcode 29) is one byte of version, one byte of
        // sub-type, then a per-sub-type body, so it has no CLR record and its
        // rules are named Group.Field, where the group is a sub-type or a field
        // set several sub-types share. Each sub-type's route is its own fact:
        // eight sub-types are written by any peer and applied by every receiver
        // (the peer world-edit lane), one is refused, three are written only by the
        // host, four are written only to the host. The route table is pinned in
        // CombatSyncWireVocabulary and compared with CombatReceivePolicy.
        private static PayloadDefinition[] CreateCombatSyncPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = CombatSyncFramePayloadId, PrimaryFile = CombatSyncFile,
                CaptureSiteToken = "internal const byte SubWgoHpChange = 0;",
                CodecSiteToken = "private void OnCombatSyncReceivedCore(CSteamID senderID, byte[] payload)",
                RequiresScopedChildSplit = true,
                RequiredLanes = new[]
                {
                    StateFieldLane.Envelope, StateFieldLane.AdmittedPeerWorldEdit,
                    StateFieldLane.SenderSessionRuntime, StateFieldLane.SharedCampaign,
                    StateFieldLane.AdmittedCombatOperation
                },
                BuildRules = BuildCombatSyncRules
            }
        };

        private static StateFieldRule[] BuildCombatSyncRules()
        {
            const string batch = "SubType == 0 || SubType == 4 || SubType == 5";
            const string claim = "SubType == 11 || SubType == 12 || SubType == 13 || SubType == 16";
            const string pin = "SubType == 9 || SubType == 10";
            const string cs = CombatSyncFile;
            const string create = CombatSyncDropCreateFile;
            const string dropPosition = CombatSyncDropPositionFile;
            const string claims = CombatSyncDropClaimsFile;
            const string mob = CombatSyncMobTargetsFile;
            const string spawn = CombatSyncSpawnersFile;
            const string death = CombatDeathFrameFile;
            const string patches = CombatSyncPatchesFile;
            const string objectDeathCoordinator = "Multiplayer/Gameplay/ObjectDeathCoordinator.cs";
            const string objectDeathCodec = "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs";
            const string batchWrite = "bw.Write(wgoFieldBatchBuffer[i].Value);";
            const string dropPositionCapture = "SendDropPositionEvent(netId, drop.res.id ?? string.Empty, drop.res.value, pos);";
            return Rules(
                // ---- Frame header, every sub-type ---------------------------
                CombatFraming("Version", "Always", "private const byte PayloadVersion = 2;", cs,
                    "byte version = reader.ReadByte();", cs),
                CombatFraming("SubType", "Always", "internal const byte SubWgoHpChange = 0;", cs,
                    "byte subType = reader.ReadByte();", cs),
                CombatFraming("Sequence", "Always", "TryReserveNextSequence(sequenceOperation, out uint sequence)", cs,
                    "bw.Write(sequence);", cs),

                // ---- 0, 4, 5: batched field updates, any peer ---------------
                CombatFraming("WgoFieldBatch.Count", batch, "int count = queue.PeekBatch(", cs,
                    "bw.Write((ushort)count);", cs),
                CombatFraming("WgoFieldBatch.WgoUniqueId", batch, "if (wgoUniqueId <= 0) return;", cs,
                    "bw.Write(wgoFieldBatchBuffer[i].WgoUniqueId);", cs),
                CombatPeerEdit("WgoHpChange.Hp", "SubType == 0",
                    "sync.QueueWgoHpChange(__instance.unique_id, value);", patches, batchWrite, cs,
                    "wgo.hp = appliedHp;", cs),
                CombatPeerEdit("WgoDurabilityChange.Durability", "SubType == 4",
                    "sync.QueueWgoDurabilityChange(wgo.unique_id, Mathf.Clamp01(value));", patches, batchWrite, cs,
                    "wgo.data.durability = applied;", cs),
                CombatPeerEdit("WgoProgressChange.Progress", "SubType == 5",
                    "sync.QueueWgoProgressChange(__instance.unique_id, value);", patches, batchWrite, cs,
                    "wgo.progress = Mathf.Clamp01(applied);", cs),

                // ---- 1: the death event; nothing sends it, the route refuses it
                CombatFraming("WgoDeath.WgoUniqueId", "SubType == 1",
                    "internal const byte SubWgoDeath = 1;", cs, "bw.Write(wgoUniqueId);", cs),
                CombatFraming("WgoDeath.ObjId", "SubType == 1",
                    "internal const byte SubWgoDeath = 1;", cs, "bw.Write(wgoObjId ?? \"\");", cs),

                // ---- 2: a loose drop with its full Item JSON, any peer ------
                CombatFraming("DropCreate.ItemId", "SubType == 2",
                    "internal void NotifyLocalDropCreated(DropResGameObject drop)", cs, "bw.Write(itemId ?? \"\");", cs),
                CombatFraming("DropCreate.Value", "SubType == 2",
                    "internal void NotifyLocalDropCreated(DropResGameObject drop)", cs, "bw.Write(value);", cs),
                CombatPeerEdit("DropCreate.Position", "SubType == 2",
                    "Vector3 pos = GetDropPosition(drop);", cs, "bw.Write(x);", cs,
                    "DropResGameObject created = DropResGameObject.Drop(", create),
                CombatPeerEdit("DropCreate.ZoneId", "SubType == 2",
                    "drop.zone_id ?? drop.res.drop_zone_id ?? string.Empty,", cs, "bw.Write(zoneId ?? \"\");", cs,
                    "created.zone_id = zoneId ?? string.Empty;", create),
                CombatFraming("DropCreate.NetId", "SubType == 2",
                    "string netId = EnsureDropNetId(drop);", cs, "bw.Write(netId ?? \"\");", cs),
                CombatItemJson("DropCreate.ItemJson", "SubType == 2",
                    "NativeItemStateBoundary.TrySerialize(drop.res,", cs, "bw.Write(itemJson ?? \"\");", cs),

                // ---- 27: a floor drop, holder to host and host to the floor's occupants (decision DX) ----
                CombatFraming("FloorDropCreate.Level", "SubType == 27",
                    "Level = level,", CombatSyncFloorDropsFile, "bw.Write(frame.Level);", FloorDropFrameCodecFile),
                CombatFraming("FloorDropCreate.ReservedTo", "SubType == 27",
                    "ReservedTo = reservedTo,", CombatSyncFloorDropsFile, "bw.Write(frame.ReservedTo);", FloorDropFrameCodecFile),
                CombatFraming("FloorDropCreate.ItemId", "SubType == 27",
                    "ItemId = drop.res.id,", CombatSyncFloorDropsFile, "bw.Write(frame.ItemId);", FloorDropFrameCodecFile),
                CombatFraming("FloorDropCreate.Value", "SubType == 27",
                    "Value = drop.res.value,", CombatSyncFloorDropsFile, "bw.Write(frame.Value);", FloorDropFrameCodecFile),
                CombatPeerEdit("FloorDropCreate.Position", "SubType == 27",
                    "X = pos.x,", CombatSyncFloorDropsFile, "bw.Write(frame.X);", FloorDropFrameCodecFile,
                    "DropResGameObject created = DropResGameObject.Drop(", CombatSyncFloorDropsFile),
                CombatPeerEdit("FloorDropCreate.ZoneId", "SubType == 27",
                    "ZoneId = drop.zone_id ?? drop.res.drop_zone_id ?? string.Empty,", CombatSyncFloorDropsFile,
                    "bw.Write(frame.ZoneId ?? string.Empty);", FloorDropFrameCodecFile,
                    "created.zone_id = frame.ZoneId ?? string.Empty;", CombatSyncFloorDropsFile),
                CombatFraming("FloorDropCreate.NetId", "SubType == 27",
                    "NetId = netId,", CombatSyncFloorDropsFile, "bw.Write(frame.NetId ?? string.Empty);", FloorDropFrameCodecFile),
                CombatFraming("FloorDropCreate.ItemJson", "SubType == 27",
                    "NativeItemStateBoundary.TrySerialize(drop.res,", cs, "bw.Write(frame.ItemJson);", FloorDropFrameCodecFile),

                // ---- 3: a drop collected, any peer --------------------------
                CombatFraming("DropCollect.ItemId", "SubType == 3",
                    "string itemId = drop.res.id ?? string.Empty;", cs, "bw.Write(itemId ?? \"\");", cs),
                CombatFraming("DropCollect.Value", "SubType == 3",
                    "internal void NotifyLocalDropCollected(DropResGameObject drop)", cs, "bw.Write(value);", cs),
                CombatFraming("DropCollect.Position", "SubType == 3",
                    "Vector3 pos = GetDropPosition(drop);", cs, "bw.Write(x);", cs),
                CombatPeerEdit("DropCollect.NetId", "SubType == 3",
                    "if (!dropIdentityLifetime.TryGetDropNetId(instanceId, drop, out string netId) ||", cs,
                    "bw.Write(netId ?? \"\");", cs, "RemoveTrackedDrop(netId, closest);", cs),

                // ---- 28: a partial drop collect, any peer (d-wgo7b) ---------
                CombatFraming("PartialDropCollect.Attempt", "SubType == 28",
                    "internal void SendDropPartialCollectEvent(", claims, "writer.Write(attempt);", claims),
                CombatFraming("PartialDropCollect.ItemId", "SubType == 28",
                    "internal void SendDropPartialCollectEvent(", claims, "writer.Write(itemId ?? \"\");", claims),
                CombatFraming("PartialDropCollect.Taken", "SubType == 28",
                    "internal void SendDropPartialCollectEvent(", claims, "writer.Write(taken);", claims),
                CombatFraming("PartialDropCollect.Remaining", "SubType == 28",
                    "internal void SendDropPartialCollectEvent(", claims, "writer.Write(remaining);", claims),
                CombatFraming("PartialDropCollect.Position", "SubType == 28",
                    "internal void SendDropPartialCollectEvent(", claims, "writer.Write(x); writer.Write(y); writer.Write(z);", claims),
                CombatPeerEdit("PartialDropCollect.NetId", "SubType == 28",
                    "internal void SendDropPartialCollectEvent(", claims, "writer.Write(netId ?? \"\");", claims,
                    "ReducePartialDrop(drop, taken);", claims),

                // ---- 6: a hit reaction, any peer; presentation only ---------
                CombatFraming("WgoHitReaction.WgoUniqueId", "SubType == 6",
                    "sync.SendWgoHitReactionEvent(wgo.unique_id, damage_direction);", patches, "bw.Write(wgoUniqueId);", cs),
                CombatSession("WgoHitReaction.DamageDirection", "SubType == 6",
                    "sync.SendWgoHitReactionEvent(wgo.unique_id, damage_direction);", patches, "bw.Write(damageDirection);", cs,
                    "wgo.components.character.OnWasDamaged(appliedDirection);", cs),

                // ---- 7: a death claim, any peer -----------------------------
                CombatPeerEdit("WgoDeathAnimation.WgoUniqueId", "SubType == 7",
                    "sync.SendWgoDeathAnimationEvent(__instance.unique_id, __instance.obj_id,", patches,
                    "writer.Write(uniqueId);", death, "wgo.is_dead = true;", cs),
                CombatFraming("WgoDeathAnimation.ObjId", "SubType == 7",
                    "sync.SendWgoDeathAnimationEvent(__instance.unique_id, __instance.obj_id,", patches,
                    "writer.Write(objId ?? string.Empty);", death),
                CombatFraming("WgoDeathAnimation.BindingFlag", "SubType == 7",
                    "GraveyardKeeperCoop.Multiplayer.CombatSync.DeathBindingOf(__instance)", patches,
                    "writer.Write(UnboundFlag);", death),
                CombatSession("WgoDeathAnimation.Attempt", "SubType == 7",
                    "GraveyardKeeperCoop.Multiplayer.CombatSync.DeathBindingOf(__instance)", patches,
                    "writer.Write(binding.Attempt);", death,
                    "grants.TrySettleRemote(sender, uniqueId, objId, binding.Bound,", objectDeathCoordinator),
                CombatSession("WgoDeathAnimation.Revision", "SubType == 7",
                    "GraveyardKeeperCoop.Multiplayer.CombatSync.DeathBindingOf(__instance)", patches,
                    "writer.Write(binding.Revision);", death,
                    "grants.TrySettleRemote(sender, uniqueId, objId, binding.Bound,", objectDeathCoordinator),

                // ---- 8: a drop moved, any peer ------------------------------
                CombatFraming("DropPosition.ItemId", "SubType == 8", dropPositionCapture, dropPosition, "bw.Write(itemId);", cs),
                CombatFraming("DropPosition.Value", "SubType == 8", dropPositionCapture, dropPosition, "bw.Write(value);", cs),
                CombatPeerEdit("DropPosition.Position", "SubType == 8", dropPositionCapture, dropPosition, "bw.Write(pos.x);", cs,
                    "drop.transform.position = pos;", cs),
                CombatFraming("DropPosition.NetId", "SubType == 8", dropPositionCapture, dropPosition, "bw.Write(netId ?? \"\");", cs),

                // ---- 9, 10: session pin shared by the two session-bound frames
                CombatFraming("SessionPin.LobbyId", pin, "writer.Write(mobSession.LobbyId);", mob,
                    "lobby = reader.ReadUInt64();", mob),
                CombatFraming("SessionPin.Epoch", pin, "writer.Write(mobSession.Epoch);", mob,
                    "epoch = reader.ReadUInt64();", mob),

                // ---- 9: the host's mob target, host to clients --------------
                CombatFraming("MobTarget.WgoUniqueId", "SubType == 9", "writer.Write(mob.unique_id);", mob,
                    "uid = reader.ReadInt64();", mob),
                CombatFraming("MobTarget.ObjId", "SubType == 9", "writer.Write(mob.obj_id ?? string.Empty);", mob,
                    "TryReadString(reader, MaxMobTargetObjIdChars, out objId)", mob),
                CombatSession("MobTarget.SelectedSteamId", "SubType == 9", "writer.Write(target.SteamId);", mob,
                    "selected = reader.ReadUInt64();", mob,
                    "mobTargets[uid] = new MobTarget { Mob = mob, Player = player, Actor = actor,", mob),

                // ---- 10: a member's story spawner request, to the host ------
                CombatFraming("StorySpawner.Tag", "SubType == 10", "string tag = spawner.custom_tag;", spawn,
                    "writer.Write(tag);", spawn),
                CombatFraming("StorySpawner.SpawnerId", "SubType == 10", "string id = spawner.spawner_id;", spawn,
                    "writer.Write(id);", spawn),
                CombatFraming("StorySpawner.Position", "SubType == 10", "Vector3 position = spawner.transform.position;", spawn,
                    "writer.Write(position.x); writer.Write(position.y); writer.Write(position.z);", spawn),

                // ---- 11, 12, 13: the host-arbitrated drop claim --------------
                CombatFraming("DropClaim.Attempt", claim, "Attempt = ++nextDropClaimAttempt,", claims,
                    "writer.Write(attempt); writer.Write((ushort)ids.Count);", claims),
                CombatFraming("DropClaim.ClaimIds", claim, "claim.Ids.AddRange(ids);", claims,
                    "for (int i = 0; i < ids.Count; i++) writer.Write(ids[i]);", claims),
                CombatFraming("DropClaimRequest.ItemId", "SubType == 11",
                    "Item = drop.res, ItemId = drop.res.id, Value = drop.res.value,", claims,
                    "writer.Write(claim.ItemId); writer.Write(claim.Value);", claims),
                CombatFraming("DropClaimRequest.Value", "SubType == 11",
                    "Item = drop.res, ItemId = drop.res.id, Value = drop.res.value,", claims,
                    "writer.Write(claim.ItemId); writer.Write(claim.Value);", claims),
                CombatFraming("DropClaimRequest.Position", "SubType == 11",
                    "Vector3 pos = GetDropPosition(claim.Drop);", claims,
                    "writer.Write(pos.x); writer.Write(pos.y); writer.Write(pos.z);", claims),
                CombatFraming("DropClaimRequest.Count", "SubType == 11",
                    "Count = count, Capacity = capacity", claims,
                    "writer.Write(claim.Count); writer.Write(claim.Capacity);", claims),
                CombatSession("DropClaimResult.Granted", "SubType == 12",
                    "outcome == DropClaimOutcome.Granted || outcome == DropClaimOutcome.DuplicateOfOwnClaim,", claims,
                    "writer => writer.Write(granted ? (byte)1 : (byte)0), sequenceOperation);", claims,
                    "if (!TryApplyMemberAward(claim)) SendDropClaimDecline(claim.Attempt, claim.Ids, claim.Session);", claims),

                // ---- 14: a member's ordinary-object death request ----------
                CombatFraming("ObjectDeathRequest.Attempt", "SubType == 14",
                    "port.SendRequest(session, attempt, uniqueId, objId);", objectDeathCoordinator,
                    "writer.Write(attempt);", objectDeathCodec),
                CombatFraming("ObjectDeathRequest.WgoUniqueId", "SubType == 14",
                    "port.SendRequest(session, attempt, uniqueId, objId);", objectDeathCoordinator,
                    "writer.Write(uniqueId);", objectDeathCodec),
                CombatFraming("ObjectDeathRequest.ObjId", "SubType == 14",
                    "port.SendRequest(session, attempt, uniqueId, objId);", objectDeathCoordinator,
                    "writer.Write(objId);", objectDeathCodec),

                // ---- 15: the host's decision for that actor's current claim --
                CombatSession("ObjectDeathDecision.Attempt", "SubType == 15",
                    "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,", objectDeathCoordinator,
                    "writer.Write(attempt);", objectDeathCodec,
                    "ObjectDeathClaimResult result = claims.Decide(", objectDeathCoordinator),
                CombatSession("ObjectDeathDecision.WgoUniqueId", "SubType == 15",
                    "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,", objectDeathCoordinator,
                    "writer.Write(uniqueId);", objectDeathCodec,
                    "ObjectDeathClaimResult result = claims.Decide(", objectDeathCoordinator),
                CombatSession("ObjectDeathDecision.ObjId", "SubType == 15",
                    "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,", objectDeathCoordinator,
                    "writer.Write(objId);", objectDeathCodec,
                    "ObjectDeathClaimResult result = claims.Decide(", objectDeathCoordinator),
                CombatSession("ObjectDeathDecision.Outcome", "SubType == 15",
                    "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,", objectDeathCoordinator,
                    "writer.Write((byte)outcome);", objectDeathCodec,
                    "ObjectDeathClaimResult result = claims.Decide(", objectDeathCoordinator),
                CombatSession("ObjectDeathDecision.Winner", "SubType == 15",
                    "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,", objectDeathCoordinator,
                    "writer.Write(winner);", objectDeathCodec,
                    "ObjectDeathClaimResult result = claims.Decide(", objectDeathCoordinator),
                CombatSession("ObjectDeathDecision.Revision", "SubType == 15",
                    "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,", objectDeathCoordinator,
                    "writer.Write(revision);", objectDeathCodec,
                    "ObjectDeathClaimResult result = claims.Decide(", objectDeathCoordinator),

                // ---- 30, 31: shared-object work and the host's canonical HP --
                CombatFraming("SharedWorkDelta.Version", "SubType == 30",
                    "internal const byte DeltaVersion = 1;", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs",
                    "writer.Write(DeltaVersion);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatFraming("SharedWorkDelta.Incarnation", "SubType == 30",
                    "Incarnation = Incarnation,", "Multiplayer/Gameplay/SharedWorkSumPolicy.cs",
                    "writer.Write(frame.Incarnation);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatFraming("SharedWorkDelta.Sequence", "SubType == 30",
                    "Sequence = sequence,", "Multiplayer/Gameplay/SharedWorkSumPolicy.cs",
                    "writer.Write(frame.Sequence);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatFraming("SharedWorkDelta.TargetUniqueId", "SubType == 30",
                    "TargetUniqueId = Uid,", "Multiplayer/Gameplay/SharedWorkSumPolicy.cs",
                    "writer.Write(frame.TargetUniqueId);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatFraming("SharedWorkDelta.TargetObjId", "SubType == 30",
                    "TargetObjId = ObjId,", "Multiplayer/Gameplay/SharedWorkSumPolicy.cs",
                    "writer.Write(objId);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatOperation("SharedWorkDelta.Amount", "SubType == 30",
                    "Amount = amount,", "Multiplayer/Gameplay/SharedWorkSumPolicy.cs",
                    "writer.Write(frame.Amount);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs",
                    "sharedWorkSum.Apply(delta, senderID.m_SteamID,", "Multiplayer/Gameplay/CombatSync.SharedWork.cs"),

                CombatFraming("SharedWorkHp.Version", "SubType == 31",
                    "internal const byte HpVersion = 1;", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs",
                    "writer.Write(HpVersion);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatFraming("SharedWorkHp.Incarnation", "SubType == 31",
                    "Incarnation = epoch,", "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                    "writer.Write(frame.Incarnation);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatFraming("SharedWorkHp.TargetUniqueId", "SubType == 31",
                    "TargetUniqueId = uid,", "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                    "writer.Write(frame.TargetUniqueId);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatFraming("SharedWorkHp.TargetObjId", "SubType == 31",
                    "TargetObjId = objId,", "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                    "writer.Write(objId);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatHostCampaign("SharedWorkHp.Hp", "SubType == 31",
                    "Hp = hp,", "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                    "writer.Write(frame.Hp);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs",
                    "ApplyRemoteState(() => wgo.hp = written);", "Multiplayer/Gameplay/CombatSync.SharedWork.cs"),
                CombatFraming("SharedWorkHp.Contributors.Count", "SubType == 31",
                    "Contributors = sharedWorkSum.ContributorsOf(uid),", "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                    "writer.Write((byte)count);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
                CombatSession("SharedWorkHp.Contributors.SteamId", "SubType == 31",
                    "Contributors = sharedWorkSum.ContributorsOf(uid),", "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                    "writer.Write(frame.Contributors[i].SteamId);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs",
                    "uint confirmed = SharedWorkOverlay.ConfirmedSequenceFor(frame.Contributors, LocalSteamId());",
                    "Multiplayer/Gameplay/CombatSync.SharedWork.cs"),
                CombatSession("SharedWorkHp.Contributors.LastSequence", "SubType == 31",
                    "Contributors = sharedWorkSum.ContributorsOf(uid),", "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                    "writer.Write(frame.Contributors[i].LastSequence);", "Multiplayer/Gameplay/SharedWorkFrameCodec.cs",
                    "ledger.Confirm(confirmed);", "Multiplayer/Gameplay/CombatSync.SharedWork.cs"),

                // ---- 32, 33: host-arbitrated timed removal work ------------
                CombatFraming("DismantleDelta.Version", "SubType == 32",
                    "internal const byte DeltaVersion = 1;", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                    "writer.Write(DeltaVersion);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
                CombatFraming("DismantleDelta.Uid", "SubType == 32",
                    "Uid = wgo.unique_id,", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(frame.Uid);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
                CombatFraming("DismantleDelta.Incarnation", "SubType == 32",
                    "Incarnation = incarnation,", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(frame.Incarnation);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
                CombatFraming("DismantleDelta.WorkSequence", "SubType == 32",
                    "WorkSequence = workSequence,", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(frame.WorkSequence);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
                CombatOperation("DismantleDelta.Amount", "SubType == 32",
                    "Amount = amount,", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(frame.Amount);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                    "sync.TryAdmitDismantleDelta(frame.Uid, frame.Incarnation, senderID.m_SteamID,",
                    "Multiplayer/Gameplay/CombatSync.Dismantle.cs"),

                CombatFraming("DismantleState.Version", "SubType == 33",
                    "internal const byte StateVersion = 1;", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                    "writer.Write(StateVersion);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
                CombatFraming("DismantleState.Uid", "SubType == 33",
                    "Uid = target.unique_id,", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(frame.Uid);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
                CombatFraming("DismantleState.Incarnation", "SubType == 33",
                    "Incarnation = incarnation,", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(frame.Incarnation);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
                CombatHostCampaign("DismantleState.State", "SubType == 33",
                    "State = state,", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(frame.State);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                    "if (frame.State == RemovalWorkFrameCodec.StateCancelled)", "Multiplayer/Gameplay/CombatSync.Dismantle.cs"),
                CombatHostCampaign("DismantleState.Progress", "SubType == 33",
                    "Progress = target.progress,", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(frame.Progress);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                    "mirror.HostProgress = frame.Progress;", "Multiplayer/Gameplay/CombatSync.Dismantle.cs"),
                CombatFraming("DismantleState.Contributors.Count", "SubType == 33",
                    "Contributors = sync.DismantleContributors(target.unique_id),", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write((byte)frame.Contributors.Count);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
                CombatSession("DismantleState.Contributors.SteamId", "SubType == 33",
                    "Contributors = sync.DismantleContributors(target.unique_id),", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(contributor.SteamId);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                    "if (contributor.SteamId == self) acknowledged = contributor.LastSequence;",
                    "Multiplayer/Gameplay/CombatSync.Dismantle.cs"),
                CombatSession("DismantleState.Contributors.LastSequence", "SubType == 33",
                    "Contributors = sync.DismantleContributors(target.unique_id),", "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                    "writer.Write(contributor.LastSequence);", "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                    "mirror.Unconfirmed.RemoveAll(entry => entry.Key <= acknowledged);",
                    "Multiplayer/Gameplay/CombatSync.Dismantle.cs"));
        }

        private static StateFieldRule CombatFraming(string name, string condition, string capture, string captureFile,
            string codec, string codecFile) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.CombatSyncWireField, name,
                capture, codec, string.Empty, captureFile, codecFile, string.Empty, condition);

        private static StateFieldRule CombatPeerEdit(string name, string condition, string capture, string captureFile,
            string codec, string codecFile, string install, string installFile) =>
            Rule(name, StateOwnershipKind.Campaign, StateFieldLane.AdmittedPeerWorldEdit, true,
                StateFieldDisposition.InstallAdmittedPeerWorldEdit, StateFieldAnchor.CombatSyncWireField, name,
                capture, codec, install, captureFile, codecFile, installFile, condition);

        private static StateFieldRule CombatSession(string name, string condition, string capture, string captureFile,
            string codec, string codecFile, string install, string installFile) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime, true,
                StateFieldDisposition.InstallSenderSession, StateFieldAnchor.CombatSyncWireField, name,
                capture, codec, install, captureFile, codecFile, installFile, condition);

        private static StateFieldRule CombatItemJson(string name, string condition, string capture, string captureFile,
            string codec, string codecFile) =>
            Rule(name, StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.RecurseIntoChildren, StateFieldAnchor.CombatSyncWireField, name,
                capture, codec, string.Empty, captureFile, codecFile, string.Empty, condition);

        private static StateFieldRule CombatOperation(string name, string condition, string capture, string captureFile,
            string codec, string codecFile, string consumer, string consumerFile) =>
            Rule(name, StateOwnershipKind.Campaign, StateFieldLane.AdmittedCombatOperation, true,
                StateFieldDisposition.ConsumeAsAdmittedCombatOperation, StateFieldAnchor.CombatSyncWireField, name,
                capture, codec, consumer, captureFile, codecFile, consumerFile, condition);

        private static StateFieldRule CombatHostCampaign(string name, string condition, string capture, string captureFile,
            string codec, string codecFile, string install, string installFile) =>
            Rule(name, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, StateFieldAnchor.CombatSyncWireField, name,
                capture, codec, install, captureFile, codecFile, installFile, condition);
    }
}
