using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the CombatSync frame (opcode 29): the exact
    /// ninety-six rules, the kind of each (framing, peer world edit, sender
    /// session value, host-authored campaign value, host-validated operation
    /// argument or Item JSON container), the sub-types it is written for,
    /// and the route of every sub-type. The route is who may author the
    /// sub-type and so whether the host decides: "AnyPeer" sub-types are
    /// authored by any lobby member and applied by every receiver after its own
    /// per-field admission (observed, never host-validated), "HostToClient"
    /// sub-types are authored only by the host, "MemberToHost" sub-types are
    /// authored by a member and decided by the host, and "Refused" is accepted
    /// from no one. The table must equal <c>CombatReceivePolicy.RouteOf</c>;
    /// the manifest tests compare the two. The frame has no CLR record.
    /// </summary>
    internal static class CombatSyncWireVocabulary
    {
        internal const int SubTypeCount = 34;
        private const string CombatSyncFile = "Multiplayer/Gameplay/CombatSync.cs";

        private enum Kind { Framing, PeerEdit, Session, Container, HostCampaign, AdmittedOperation }

        private sealed class Spec
        {
            internal Spec(string name, Kind kind, params int[] subTypes)
            {
                Name = name;
                Kind = kind;
                SubTypes = subTypes;
            }

            internal string Name { get; }
            internal Kind Kind { get; }
            internal int[] SubTypes { get; }

            internal string Condition
            {
                get
                {
                    if (SubTypes.Length == 0) return "Always";
                    var parts = new string[SubTypes.Length];
                    for (int i = 0; i < parts.Length; i++) parts[i] = "SubType == " + SubTypes[i];
                    return string.Join(" || ", parts);
                }
            }
        }

        private sealed class SourceRole
        {
            internal SourceRole(string field, string capture, string captureFile,
                string codec, string codecFile, string install = "", string installFile = "")
            {
                Field = field;
                Capture = capture;
                CaptureFile = captureFile;
                Codec = codec;
                CodecFile = codecFile;
                Install = install;
                InstallFile = installFile;
            }

            internal string Field { get; }
            internal string Capture { get; }
            internal string CaptureFile { get; }
            internal string Codec { get; }
            internal string CodecFile { get; }
            internal string Install { get; }
            internal string InstallFile { get; }
        }

        private static readonly Spec[] Specs =
        {
            new Spec("Version", Kind.Framing),
            new Spec("SubType", Kind.Framing),
            new Spec("Sequence", Kind.Framing),
            new Spec("WgoFieldBatch.Count", Kind.Framing, 0, 4, 5),
            new Spec("WgoFieldBatch.WgoUniqueId", Kind.Framing, 0, 4, 5),
            new Spec("WgoHpChange.Hp", Kind.PeerEdit, 0),
            new Spec("WgoDurabilityChange.Durability", Kind.PeerEdit, 4),
            new Spec("WgoProgressChange.Progress", Kind.PeerEdit, 5),
            new Spec("WgoDeath.WgoUniqueId", Kind.Framing, 1),
            new Spec("WgoDeath.ObjId", Kind.Framing, 1),
            new Spec("DropCreate.ItemId", Kind.Framing, 2),
            new Spec("DropCreate.Value", Kind.Framing, 2),
            new Spec("DropCreate.Position", Kind.PeerEdit, 2),
            new Spec("DropCreate.ZoneId", Kind.PeerEdit, 2),
            new Spec("DropCreate.NetId", Kind.Framing, 2),
            new Spec("DropCreate.ItemJson", Kind.Container, 2),
            new Spec("DropCollect.ItemId", Kind.Framing, 3),
            new Spec("DropCollect.Value", Kind.Framing, 3),
            new Spec("DropCollect.Position", Kind.Framing, 3),
            new Spec("DropCollect.NetId", Kind.PeerEdit, 3),
            new Spec("PartialDropCollect.Attempt", Kind.Framing, 28),
            new Spec("PartialDropCollect.ItemId", Kind.Framing, 28),
            new Spec("PartialDropCollect.Taken", Kind.Framing, 28),
            new Spec("PartialDropCollect.Remaining", Kind.Framing, 28),
            new Spec("PartialDropCollect.Position", Kind.Framing, 28),
            new Spec("PartialDropCollect.NetId", Kind.PeerEdit, 28),
            new Spec("WgoHitReaction.WgoUniqueId", Kind.Framing, 6),
            new Spec("WgoHitReaction.DamageDirection", Kind.Session, 6),
            new Spec("WgoDeathAnimation.WgoUniqueId", Kind.PeerEdit, 7),
            new Spec("WgoDeathAnimation.ObjId", Kind.Framing, 7),
            new Spec("WgoDeathAnimation.BindingFlag", Kind.Framing, 7),
            new Spec("WgoDeathAnimation.Attempt", Kind.Session, 7),
            new Spec("WgoDeathAnimation.Revision", Kind.Session, 7),
            new Spec("DropPosition.ItemId", Kind.Framing, 8),
            new Spec("DropPosition.Value", Kind.Framing, 8),
            new Spec("DropPosition.Position", Kind.PeerEdit, 8),
            new Spec("DropPosition.NetId", Kind.Framing, 8),
            new Spec("SessionPin.LobbyId", Kind.Framing, 9, 10),
            new Spec("SessionPin.Epoch", Kind.Framing, 9, 10),
            new Spec("MobTarget.WgoUniqueId", Kind.Framing, 9),
            new Spec("MobTarget.ObjId", Kind.Framing, 9),
            new Spec("MobTarget.SelectedSteamId", Kind.Session, 9),
            new Spec("StorySpawner.Tag", Kind.Framing, 10),
            new Spec("StorySpawner.SpawnerId", Kind.Framing, 10),
            new Spec("StorySpawner.Position", Kind.Framing, 10),
            new Spec("DropClaim.Attempt", Kind.Framing, 11, 12, 13, 16),
            new Spec("DropClaim.ClaimIds", Kind.Framing, 11, 12, 13, 16),
            new Spec("DropClaimRequest.ItemId", Kind.Framing, 11),
            new Spec("DropClaimRequest.Value", Kind.Framing, 11),
            new Spec("DropClaimRequest.Position", Kind.Framing, 11),
            new Spec("DropClaimRequest.Count", Kind.Framing, 11),
            new Spec("DropClaimResult.Granted", Kind.Session, 12),
            new Spec("ObjectDeathRequest.Attempt", Kind.Framing, 14),
            new Spec("ObjectDeathRequest.WgoUniqueId", Kind.Framing, 14),
            new Spec("ObjectDeathRequest.ObjId", Kind.Framing, 14),
            new Spec("ObjectDeathDecision.Attempt", Kind.Session, 15),
            new Spec("ObjectDeathDecision.WgoUniqueId", Kind.Session, 15),
            new Spec("ObjectDeathDecision.ObjId", Kind.Session, 15),
            new Spec("ObjectDeathDecision.Outcome", Kind.Session, 15),
            new Spec("ObjectDeathDecision.Winner", Kind.Session, 15),
            new Spec("ObjectDeathDecision.Revision", Kind.Session, 15),
            new Spec("FloorDropCreate.Level", Kind.Framing, 27),
            new Spec("FloorDropCreate.ReservedTo", Kind.Framing, 27),
            new Spec("FloorDropCreate.ItemId", Kind.Framing, 27),
            new Spec("FloorDropCreate.Value", Kind.Framing, 27),
            new Spec("FloorDropCreate.Position", Kind.PeerEdit, 27),
            new Spec("FloorDropCreate.ZoneId", Kind.PeerEdit, 27),
            new Spec("FloorDropCreate.NetId", Kind.Framing, 27),
            new Spec("FloorDropCreate.ItemJson", Kind.Framing, 27),
            new Spec("SharedWorkDelta.Version", Kind.Framing, 30),
            new Spec("SharedWorkDelta.Incarnation", Kind.Framing, 30),
            new Spec("SharedWorkDelta.Sequence", Kind.Framing, 30),
            new Spec("SharedWorkDelta.TargetUniqueId", Kind.Framing, 30),
            new Spec("SharedWorkDelta.TargetObjId", Kind.Framing, 30),
            new Spec("SharedWorkDelta.Amount", Kind.AdmittedOperation, 30),
            new Spec("SharedWorkHp.Version", Kind.Framing, 31),
            new Spec("SharedWorkHp.Incarnation", Kind.Framing, 31),
            new Spec("SharedWorkHp.TargetUniqueId", Kind.Framing, 31),
            new Spec("SharedWorkHp.TargetObjId", Kind.Framing, 31),
            new Spec("SharedWorkHp.Hp", Kind.HostCampaign, 31),
            new Spec("SharedWorkHp.Contributors.Count", Kind.Framing, 31),
            new Spec("SharedWorkHp.Contributors.SteamId", Kind.Session, 31),
            new Spec("SharedWorkHp.Contributors.LastSequence", Kind.Session, 31),
            new Spec("DismantleDelta.Version", Kind.Framing, 32),
            new Spec("DismantleDelta.Uid", Kind.Framing, 32),
            new Spec("DismantleDelta.Incarnation", Kind.Framing, 32),
            new Spec("DismantleDelta.WorkSequence", Kind.Framing, 32),
            new Spec("DismantleDelta.Amount", Kind.AdmittedOperation, 32),
            new Spec("DismantleState.Version", Kind.Framing, 33),
            new Spec("DismantleState.Uid", Kind.Framing, 33),
            new Spec("DismantleState.Incarnation", Kind.Framing, 33),
            new Spec("DismantleState.State", Kind.HostCampaign, 33),
            new Spec("DismantleState.Progress", Kind.HostCampaign, 33),
            new Spec("DismantleState.Contributors.Count", Kind.Framing, 33),
            new Spec("DismantleState.Contributors.SteamId", Kind.Session, 33),
            new Spec("DismantleState.Contributors.LastSequence", Kind.Session, 33)
        };

        // The new bounded frames use helper files and therefore cannot inherit
        // the CombatSync.cs source defaults. Pin each role and file separately
        // so a future manifest row cannot borrow another object's capture,
        // codec, or pending-claim sink.
        private static readonly SourceRole[] PinnedSourceRoles =
        {
            new SourceRole("ObjectDeathRequest.Attempt", "port.SendRequest(session, attempt, uniqueId, objId);",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "writer.Write(attempt);",
                "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs"),
            new SourceRole("ObjectDeathRequest.WgoUniqueId", "port.SendRequest(session, attempt, uniqueId, objId);",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "writer.Write(uniqueId);",
                "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs"),
            new SourceRole("ObjectDeathRequest.ObjId", "port.SendRequest(session, attempt, uniqueId, objId);",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "writer.Write(objId);",
                "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs"),
            new SourceRole("ObjectDeathDecision.Attempt", "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "writer.Write(attempt);",
                "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs", "ObjectDeathClaimResult result = claims.Decide(",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs"),
            new SourceRole("ObjectDeathDecision.WgoUniqueId", "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "writer.Write(uniqueId);",
                "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs", "ObjectDeathClaimResult result = claims.Decide(",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs"),
            new SourceRole("ObjectDeathDecision.ObjId", "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "writer.Write(objId);",
                "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs", "ObjectDeathClaimResult result = claims.Decide(",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs"),
            new SourceRole("ObjectDeathDecision.Outcome", "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "writer.Write((byte)outcome);",
                "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs", "ObjectDeathClaimResult result = claims.Decide(",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs"),
            new SourceRole("ObjectDeathDecision.Winner", "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "writer.Write(winner);",
                "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs", "ObjectDeathClaimResult result = claims.Decide(",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs"),
            new SourceRole("ObjectDeathDecision.Revision", "port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session,",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "writer.Write(revision);",
                "Multiplayer/Gameplay/ObjectDeathClaimCodec.cs", "ObjectDeathClaimResult result = claims.Decide(",
                "Multiplayer/Gameplay/ObjectDeathCoordinator.cs"),
            new SourceRole("SharedWorkDelta.Version", "internal const byte DeltaVersion = 1;",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "writer.Write(DeltaVersion);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkDelta.Incarnation", "Incarnation = Incarnation,",
                "Multiplayer/Gameplay/SharedWorkSumPolicy.cs", "writer.Write(frame.Incarnation);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkDelta.Sequence", "Sequence = sequence,",
                "Multiplayer/Gameplay/SharedWorkSumPolicy.cs", "writer.Write(frame.Sequence);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkDelta.TargetUniqueId", "TargetUniqueId = Uid,",
                "Multiplayer/Gameplay/SharedWorkSumPolicy.cs", "writer.Write(frame.TargetUniqueId);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkDelta.TargetObjId", "TargetObjId = ObjId,",
                "Multiplayer/Gameplay/SharedWorkSumPolicy.cs", "writer.Write(objId);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkDelta.Amount", "Amount = amount,",
                "Multiplayer/Gameplay/SharedWorkSumPolicy.cs", "writer.Write(frame.Amount);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "sharedWorkSum.Apply(delta, senderID.m_SteamID,",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs"),
            new SourceRole("SharedWorkHp.Version", "internal const byte HpVersion = 1;",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "writer.Write(HpVersion);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkHp.Incarnation", "Incarnation = epoch,",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "writer.Write(frame.Incarnation);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkHp.TargetUniqueId", "TargetUniqueId = uid,",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "writer.Write(frame.TargetUniqueId);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkHp.TargetObjId", "TargetObjId = objId,",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "writer.Write(objId);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkHp.Hp", "Hp = hp,",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "writer.Write(frame.Hp);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "ApplyRemoteState(() => wgo.hp = written);",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs"),
            new SourceRole("SharedWorkHp.Contributors.Count", "Contributors = sharedWorkSum.ContributorsOf(uid),",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "writer.Write((byte)count);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs"),
            new SourceRole("SharedWorkHp.Contributors.SteamId", "Contributors = sharedWorkSum.ContributorsOf(uid),",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "writer.Write(frame.Contributors[i].SteamId);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "uint confirmed = SharedWorkOverlay.ConfirmedSequenceFor(frame.Contributors, LocalSteamId());",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs"),
            new SourceRole("SharedWorkHp.Contributors.LastSequence", "Contributors = sharedWorkSum.ContributorsOf(uid),",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "writer.Write(frame.Contributors[i].LastSequence);",
                "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "ledger.Confirm(confirmed);",
                "Multiplayer/Gameplay/CombatSync.SharedWork.cs"),
            new SourceRole("DismantleDelta.Version", "internal const byte DeltaVersion = 1;",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs", "writer.Write(DeltaVersion);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
            new SourceRole("DismantleDelta.Uid", "Uid = wgo.unique_id,",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(frame.Uid);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
            new SourceRole("DismantleDelta.Incarnation", "Incarnation = incarnation,",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(frame.Incarnation);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
            new SourceRole("DismantleDelta.WorkSequence", "WorkSequence = workSequence,",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(frame.WorkSequence);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
            new SourceRole("DismantleDelta.Amount", "Amount = amount,",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(frame.Amount);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                "sync.TryAdmitDismantleDelta(frame.Uid, frame.Incarnation, senderID.m_SteamID,",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs"),
            new SourceRole("DismantleState.Version", "internal const byte StateVersion = 1;",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs", "writer.Write(StateVersion);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
            new SourceRole("DismantleState.Uid", "Uid = target.unique_id,",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(frame.Uid);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
            new SourceRole("DismantleState.Incarnation", "Incarnation = incarnation,",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(frame.Incarnation);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
            new SourceRole("DismantleState.State", "State = state,",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(frame.State);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                "if (frame.State == RemovalWorkFrameCodec.StateCancelled)", "Multiplayer/Gameplay/CombatSync.Dismantle.cs"),
            new SourceRole("DismantleState.Progress", "Progress = target.progress,",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(frame.Progress);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs", "mirror.HostProgress = frame.Progress;",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs"),
            new SourceRole("DismantleState.Contributors.Count", "Contributors = sync.DismantleContributors(target.unique_id),",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write((byte)frame.Contributors.Count);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs"),
            new SourceRole("DismantleState.Contributors.SteamId", "Contributors = sync.DismantleContributors(target.unique_id),",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(contributor.SteamId);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                "if (contributor.SteamId == self) acknowledged = contributor.LastSequence;",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs"),
            new SourceRole("DismantleState.Contributors.LastSequence", "Contributors = sync.DismantleContributors(target.unique_id),",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "writer.Write(contributor.LastSequence);",
                "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs",
                "mirror.Unconfirmed.RemoveAll(entry => entry.Key <= acknowledged);",
                "Multiplayer/Gameplay/CombatSync.Dismantle.cs")
        };

        // Sub-type 0..33, as CombatReceivePolicy.RouteOf names each.
        private static readonly string[] Routes =
        {
            "AnyPeer",      // 0 WgoHpChange
            "Refused",      // 1 WgoDeath: nothing sends it
            "AnyPeer",      // 2 DropCreate
            "AnyPeer",      // 3 DropCollect
            "AnyPeer",      // 4 WgoDurabilityChange
            "AnyPeer",      // 5 WgoProgressChange
            "AnyPeer",      // 6 WgoHitReaction
            "AnyPeer",      // 7 WgoDeathAnimation
            "AnyPeer",      // 8 DropPosition
            "HostToClient", // 9 MobTarget
            "MemberToHost", // 10 StorySpawner
            "MemberToHost", // 11 DropClaimRequest
            "HostToClient", // 12 DropClaimResult
            "MemberToHost", // 13 DropClaimCancel
            "MemberToHost", // 14 ObjectDeathRequest
            "HostToClient", // 15 ObjectDeathDecision
            "MemberToHost", // 16 DropClaimDecline (WP-14)
            "MemberToHost", // 17 HitIntent (shared-mob melee claim, decisions 79-81)
            "HostToClient", // 18 CanonicalHp (host verdict and canonical HP)
            "MemberToHost", // 19 DropOutcomeQuery (member asks the host for one claim's outcome, d-drop3)
            "HostToClient", // 20 DropOutcomeAnswer (host answers from its records, d-drop3)
            "MemberToHost", // 21 FloorHitIntent (occupant's claim on a mirror, to the host, d-floor2b5)
            "HostToClient", // 22 FloorHitRelay (host relays the claim to the floor's holder, d-floor2b5)
            "MemberToHost", // 23 FloorHitVerdict (holder's verdict, to the host, d-floor2b5)
            "HostToClient", // 24 FloorHitAnswer (host returns the verdict to the sender only, d-floor2b5)
            "MemberToHost", // 25 FloorEnemyHitClaim (holder's claim on an enemy's hit on an occupant, to the host, d-floor2b6)
            "HostToClient", // 26 FloorEnemyHitRelay (host relays the hit to the occupant it names, d-floor2b6)
            "AnyPeer",      // 27 FloorDropCreate (holder to host, host to the floor's occupants; the handler checks the sender, DX)
            "AnyPeer",      // 28 PartialDropCollect (the winner broadcasts; the host checks its grant, a replica checks its count, d-wgo7b)
            "MemberToHost", // 29 FloorDropReplayRequest (occupant asks the host to replay the floor drops it lacks, d-floor3)
            "MemberToHost", // 30 SharedWorkDelta (a member's work on a shared ordinary object, to the host, part a of d-hp1)
            "HostToClient", // 31 SharedWorkHp (the host's HP and contributors for a shared ordinary object, to peers, part a of d-hp1)
            "MemberToHost", // 32 DismantleDelta (a member's timed-removal work, to the host, decision 107)
            "HostToClient"  // 33 DismantleState (host-authored timed-removal state and progress, decision 107)
        };

        internal static bool IsPayload(string payload) => string.Equals(
            payload?.Trim(), StateFieldManifest.CombatSyncFramePayloadId, StringComparison.OrdinalIgnoreCase);

        internal static bool IsField(string name) => Find(name) != null;

        internal static bool IsPeerEditField(string payload, string name, StateFieldAnchor anchor)
        {
            Spec spec = Find(name);
            return IsPayload(payload) && spec != null && spec.Kind == Kind.PeerEdit &&
                anchor == StateFieldAnchor.CombatSyncWireField;
        }

        internal static bool IsAdmittedOperationField(string payload, string name) =>
            IsPayload(payload) && Find(name)?.Kind == Kind.AdmittedOperation;

        /// <summary>The route of one sub-type; every value past the table is refused.</summary>
        internal static string RouteOf(int subType) =>
            subType >= 0 && subType < Routes.Length ? Routes[subType] : "Refused";

        /// <summary>
        /// What decides the sub-type's effect: "observed" (any peer authors it and
        /// no host decision exists), "host-authored", "host-validated" (a member
        /// asks and the host decides) or "refused".
        /// </summary>
        internal static string ValidationOf(int subType)
        {
            switch (RouteOf(subType))
            {
                case "AnyPeer": return "observed";
                case "HostToClient": return "host-authored";
                case "MemberToHost": return "host-validated";
                default: return "refused";
            }
        }

        internal static string[] GetFieldNames()
        {
            var names = new string[Specs.Length];
            for (int i = 0; i < names.Length; i++) names[i] = Specs[i].Name;
            return names;
        }

        /// <summary>The sub-types a rule is written for; empty for the three frame-header rules.</summary>
        internal static int[] GetSubTypes(string field) => (int[])(Find(field)?.SubTypes ?? new int[0]).Clone();

        internal static bool IsPeerEdit(string field) => Find(field)?.Kind == Kind.PeerEdit;

        private static Spec Find(string name)
        {
            for (int i = 0; i < Specs.Length; i++)
                if (string.Equals(Specs[i].Name, name, StringComparison.Ordinal)) return Specs[i];
            return null;
        }

        private static SourceRole FindSourceRole(string name)
        {
            for (int i = 0; i < PinnedSourceRoles.Length; i++)
                if (string.Equals(PinnedSourceRoles[i].Field, name, StringComparison.Ordinal))
                    return PinnedSourceRoles[i];
            return null;
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in rules ?? new StateFieldRule[0])
            {
                Spec spec = r == null ? null : Find(r.FieldName);
                if (spec == null || !seen.Add(r.FieldName))
                { result.Add(Failure(r?.FieldName, "unknown or repeated combat frame field")); continue; }
                StateOwnershipKind owner;
                StateFieldLane lane;
                StateFieldDisposition disposition;
                switch (spec.Kind)
                {
                    case Kind.PeerEdit:
                        owner = StateOwnershipKind.Campaign; lane = StateFieldLane.AdmittedPeerWorldEdit;
                        disposition = StateFieldDisposition.InstallAdmittedPeerWorldEdit; break;
                    case Kind.Session:
                        owner = StateOwnershipKind.SessionRuntime; lane = StateFieldLane.SenderSessionRuntime;
                        disposition = StateFieldDisposition.InstallSenderSession; break;
                    case Kind.HostCampaign:
                        owner = StateOwnershipKind.Campaign; lane = StateFieldLane.SharedCampaign;
                        disposition = StateFieldDisposition.InstallAuthoritative; break;
                    case Kind.AdmittedOperation:
                        owner = StateOwnershipKind.Campaign; lane = StateFieldLane.AdmittedCombatOperation;
                        disposition = StateFieldDisposition.ConsumeAsAdmittedCombatOperation; break;
                    case Kind.Container:
                        owner = StateOwnershipKind.ContextualSplit; lane = StateFieldLane.SharedCampaign;
                        disposition = StateFieldDisposition.RecurseIntoChildren; break;
                    default:
                        owner = StateOwnershipKind.SessionRuntime; lane = StateFieldLane.Envelope;
                        disposition = StateFieldDisposition.ConsumeAsFraming; break;
                }
                bool installs = spec.Kind == Kind.PeerEdit || spec.Kind == Kind.Session || spec.Kind == Kind.HostCampaign;
                bool consumes = spec.Kind == Kind.AdmittedOperation;
                SourceRole role = FindSourceRole(r.FieldName);
                if (r.Ownership != owner || r.Lane != lane || r.Disposition != disposition || !r.Serialized ||
                    r.AnchorKind != StateFieldAnchor.CombatSyncWireField || r.AnchorName != r.FieldName ||
                    r.SerializationCondition != spec.Condition ||
                    string.IsNullOrEmpty(r.CaptureToken) || string.IsNullOrEmpty(r.CodecToken) ||
                    string.IsNullOrEmpty(r.CaptureFile) || string.IsNullOrEmpty(r.CodecFile) ||
                    (installs || consumes) != (!string.IsNullOrEmpty(r.InstallToken) && !string.IsNullOrEmpty(r.InstallFile)) ||
                    (!(installs || consumes) && (!string.IsNullOrEmpty(r.InstallToken) || !string.IsNullOrEmpty(r.InstallFile))))
                    result.Add(Failure(r.FieldName, "combat frame owner, lane, condition or source role drift"));
                if (role != null &&
                    (!string.Equals(r.CaptureToken, role.Capture, StringComparison.Ordinal) ||
                     !string.Equals(r.CaptureFile, role.CaptureFile, StringComparison.Ordinal) ||
                     !string.Equals(r.CodecToken, role.Codec, StringComparison.Ordinal) ||
                     !string.Equals(r.CodecFile, role.CodecFile, StringComparison.Ordinal) ||
                     !string.Equals(r.InstallToken, role.Install, StringComparison.Ordinal) ||
                     !string.Equals(r.InstallFile, role.InstallFile, StringComparison.Ordinal)))
                    result.Add(Failure(r.FieldName, "pinned combat role token or source file drift"));
                if (spec.Kind == Kind.PeerEdit)
                    for (int i = 0; i < spec.SubTypes.Length; i++)
                        if (RouteOf(spec.SubTypes[i]) != "AnyPeer")
                            result.Add(Failure(r.FieldName, "a peer world edit is written only for an any-peer sub-type"));
                if (spec.Kind == Kind.HostCampaign)
                    for (int i = 0; i < spec.SubTypes.Length; i++)
                        if (RouteOf(spec.SubTypes[i]) != "HostToClient")
                            result.Add(Failure(r.FieldName, "a host-authored value is written only for a host-to-client sub-type"));
                if (spec.Kind == Kind.AdmittedOperation)
                    for (int i = 0; i < spec.SubTypes.Length; i++)
                        if (RouteOf(spec.SubTypes[i]) != "MemberToHost")
                            result.Add(Failure(r.FieldName, "a host-validated combat operation is written only for a member-to-host sub-type"));
            }
            foreach (Spec spec in Specs)
                if (!seen.Contains(spec.Name))
                    result.Add(Failure(spec.Name, "the pinned combat frame requires this field"));
            return result.ToArray();
        }

        private static readonly string[][] Pins =
        {
            // ---- Who may author each sub-type: the route is read before any body byte.
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "CombatReceivePolicy.Route route = CombatReceivePolicy.RouteOf(subType);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "if (!CombatReceivePolicy.Admits(route, IsHost, senderIsHost))" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "SteamP2PManager.IsExactCurrentLobbyOwner(senderID)" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleWgoHpChange(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleWgoDeath(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleDropCreate(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleDropCollect(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleWgoDurabilityChange(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleWgoProgressChange(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleWgoHitReaction(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleWgoDeathAnimation(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleDropPosition(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleMobTarget(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleStorySpawner(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleDropClaimRequest(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleDropClaimResult(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleDropClaimCancel(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "HandleDropClaimDecline(reader, senderID);" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "case SubObjectDeathRequest:" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "case SubObjectDeathDecision:" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceived(", "RunWithSyncSequenceOperation(() => OnCombatSyncReceivedCore(senderID, payload));" },
            new[] { "Multiplayer/Gameplay/CombatReceivePolicy.cs", "internal static Route RouteOf(", "default: // 1, the death event nothing sends, and every unknown value" },
            new[] { "Multiplayer/Gameplay/CombatReceivePolicy.cs", "internal static Route RouteOf(", "return Route.HostToClient;" },
            new[] { "Multiplayer/Gameplay/CombatReceivePolicy.cs", "internal static Route RouteOf(", "return Route.MemberToHost;" },
            new[] { "Multiplayer/Gameplay/CombatReceivePolicy.cs", "internal static Route RouteOf(", "return Route.AnyPeer;" },

            // ---- Any-peer field updates: normalized, shape-checked and bounded; no host decision.
            new[] { CombatSyncFile, "private void HandleWgoHpChange(", "WgoFieldUpdatePolicy.TryReadBatchCount(reader, out int count)" },
            new[] { CombatSyncFile, "private void HandleWgoHpChange(", "WgoFieldUpdatePolicy.TryNormalizeHp(newHp, out float appliedHp)" },
            new[] { CombatSyncFile, "private void HandleWgoHpChange(", "WgoFieldUpdatePolicy.AllowsFieldApplication(" },
            new[] { CombatSyncFile, "private void HandleWgoHpChange(", "!WgoFieldUpdatePolicy.AllowsHpWithinMax(appliedHp, GetWgoMaxHp(wgo))" },
            new[] { CombatSyncFile, "private void HandleWgoHpChange(", "if (appliedHp <= 0f && !MayWriteRemoteZeroHp(wgo))" },
            new[] { CombatSyncFile, "private void HandleWgoDurabilityChange(", "WgoFieldUpdatePolicy.TryNormalizeDurability(" },
            new[] { CombatSyncFile, "private void HandleWgoDurabilityChange(", "WgoFieldUpdatePolicy.AllowsFieldApplication(" },
            new[] { CombatSyncFile, "private void HandleWgoProgressChange(", "WgoFieldUpdatePolicy.TryNormalizeProgress(" },
            new[] { CombatSyncFile, "private void HandleWgoProgressChange(", "WgoFieldUpdatePolicy.AllowsFieldApplication(" },
            new[] { CombatSyncFile, "private void HandleWgoHitReaction(", "WgoEffectAdmissionPolicy.TryNormalizeDamageDirection(" },
            new[] { CombatSyncFile, "private void HandleWgoHitReaction(", "wgo.components.character.OnWasDamaged(appliedDirection);" },

            // ---- A death claim: the sender is the claimant; the receiver settles ties and records the death.
            new[] { CombatSyncFile, "private void HandleWgoDeathAnimation(", "CombatDeathFrameCodec.TryRead(reader, out long uid, out string objId," },
            new[] { CombatSyncFile, "private void HandleWgoDeathAnimation(", "DeathClaimPolicy.ResolveIncoming(" },
            new[] { CombatSyncFile, "private void HandleWgoDeathAnimation(", "wgo.is_dead = true;" },
            new[] { CombatSyncFile, "private void HandleWgoDeathAnimation(", "NoteRemoteDeath(wgo);" },
            new[] { "Patches/Online/Gameplay/CombatSyncPatches.cs", "internal static bool DoPreZeroHPActivity_Prefix(", "sync.TryBeginLocalDeathClaim(__instance)" },
            new[] { "Patches/Online/Gameplay/CombatSyncPatches.cs", "internal static bool DoPreZeroHPActivity_Prefix(", "RemoteDeathDropPolicy.MayRunPreZeroActivity(" },
            new[] { "Patches/Online/Gameplay/CombatSyncPatches.cs", "internal static bool RewardForWork_Prefix(", "RemoteDeathDropPolicy.MayAwardWork(" },
            new[] { "Patches/Online/Gameplay/CombatSyncPatches.cs", "internal static bool AddToParams_GameRes_RemoteDeath_Prefix(", "RemoteDeathDropPolicy.MayApplyPlayerReward(" },
            new[] { "Patches/Online/Gameplay/CombatSyncPatches.cs", "internal static bool DropItems_RemoteDeath_Prefix(", "RemoteDeathDropPolicy.MayDrop(" },

            // ---- Drops: the Item JSON is bounded and campaign-scoped; a technology point never travels.
            new[] { CombatSyncFile, "internal void NotifyLocalDropCreated(", "if (drop.res.is_tech_point) return;" },
            new[] { CombatSyncFile, "internal void NotifyLocalDropCreated(", "NativeItemStateBoundary.TrySerialize(drop.res," },
            new[] { CombatSyncFile, "internal void SendDropCreateEvent(", "itemJson.Length > MaxDropItemJsonLength" },
            new[] { CombatSyncFile, "private static bool TryDeserializeDropItem(", "ItemOwnershipContext.CampaignWorldState," },
            new[] { CombatSyncFile, "private static bool TryDeserializeDropItem(", "item.value != expectedValue" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropCreate.cs", "private void HandleDropCreate(", "TryDeserializeDropItem(" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropCreate.cs", "private void HandleDropCreate(", "if (item.is_tech_point)" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropCreate.cs", "private void HandleDropCreate(", "DropResGameObject created = DropResGameObject.Drop(" },
            new[] { CombatSyncFile, "private void HandleDropCollect(", "RemoveTrackedDrop(netId, closest);" },
            new[] { CombatSyncFile, "private void HandleDropCollect(", "EnsureSharedProgressionDrop(itemId, value, senderID);" },
            new[] { CombatSyncFile, "private static void EnsureSharedProgressionDrop(", "SharedProgressionRewardReceiptPolicy.Decide(" },
            new[] { CombatSyncFile, "private static void EnsureSharedProgressionDrop(", "personal.SetParam(SharedCemeteryShovelReceiptId, 1f);" },
            new[] { CombatSyncFile, "private void HandleDropPosition(", "drop.transform.position = pos;" },

            // ---- Host-authored: the mob target is accepted only from the session host.
            new[] { "Multiplayer/Gameplay/CombatSync.MobTargets.cs", "private void HandleMobTarget(", "MobTargetPolicy.AcceptsEnvelope(sender.m_SteamID, mobSession.HostSteamId," },
            new[] { "Multiplayer/Gameplay/CombatSync.MobTargets.cs", "private void HandleMobTarget(", "mobTargets[uid] = new MobTarget { Mob = mob, Player = player, Actor = actor," },

            // ---- Host-validated requests: the host resolves its own object and decides.
            new[] { "Multiplayer/Gameplay/CombatSync.Spawners.cs", "private void HandleStorySpawner(", "CutsceneSyncPatches.IsRemoteNpcVisualAuthority(sender)" },
            new[] { "Multiplayer/Gameplay/CombatSync.Spawners.cs", "private void HandleStorySpawner(", "!IsTutorialSpawner(spawner)" },
            new[] { "Multiplayer/Gameplay/CombatSync.Spawners.cs", "private void HandleStorySpawner(", "spawner.ActivateSpawner();" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private void HandleDropClaimRequest(", "!EnsureDropIdentityLifetimeCurrent() || !IsHost || !CheckSequence(reader, senderID)" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private void HandleDropClaimRequest(", "TryResolveClaimedHostDrop(ids, itemId, value, out drop)" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private void HandleDropClaimRequest(", "TryQueueHostDropClaim(senderID.m_SteamID, attempt," },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private void HandleDropClaimResult(", "!SteamP2PManager.IsExactCurrentLobbyOwner(senderID)" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private void HandleDropClaimResult(", "if (!TryApplyMemberAward(claim)) SendDropClaimDecline(claim.Attempt, claim.Ids, claim.Session);" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private void HandleDropClaimCancel(", "hostDropClaims.CancelUnawarded(senderID.m_SteamID, attempt," },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private void HandleDropClaimDecline(", "book.TryDeclineGrant(senderID.m_SteamID, attempt, canonical, session);" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private void SendDropClaimDecline(", "ClaimFrame(SubDropClaimDecline, attempt, ids, null, sequenceOperation);" },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private bool TryLocalDropClaim(", "TryQueueHostDropClaim(LocalSteamId(), claim.Attempt," },
            new[] { "Multiplayer/Gameplay/CombatSync.DropClaims.cs", "private bool TryLocalDropClaim(", "SendDropClaimRequest(transport, claim);" },

            // ---- Host-settled object deaths: current actor, session and target -----------------
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private void HandleObjectDeathRequest(", "if (!IsHost || !CheckSequence(reader, senderID))" },
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private void HandleObjectDeathRequest(", "ObjectDeathClaimCodec.TryReadRequest(reader," },
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private void HandleObjectDeathDecision(", "!SteamP2PManager.IsExactCurrentLobbyOwner(senderID)" },
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private void HandleObjectDeathDecision(", "ObjectDeathClaimCodec.TryReadDecision(reader," },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "internal void OnRequest(", "if (!port.IsHost || sender == 0UL || sender == port.LocalSteamId || attempt == 0UL)" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "internal void OnRequest(", "port.IsActorPresent(sender)" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "internal void OnRequest(", "(target = port.ResolveTarget(uniqueId, objId)) != null" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "internal ObjectDeathClaimResult OnDecision(", "pending.Actor != port.LocalSteamId" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "internal ObjectDeathClaimResult OnDecision(", "!port.IsTargetCurrent(pending.Identity)" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "internal ObjectDeathClaimResult OnDecision(", "ObjectDeathClaimResult result = claims.Decide(" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "private bool Answer(", "if (!IsAnswerCurrent(actor, actorLifetime, session, target))" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "private bool Answer(", "() => IsAnswerCurrent(actor, actorLifetime, session, target)" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "private bool IsAnswerCurrent(", "!port.IsActorPresent(actor)" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "private bool IsAnswerCurrent(", "target != null && !port.IsTargetCurrent(target)" },
            new[] { "Multiplayer/Gameplay/ObjectDeathCoordinator.cs", "private bool IsAnswerCurrent(", "return IsLifetimeCurrent(actor, actorLifetime);" },
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private bool IsObjectDeathSessionCurrent(", "!ReferenceEquals(current, expected)" },
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private bool IsObjectDeathSessionCurrent(", "expected.LocalActorSteamId == localSteamId" },
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private static ObjectDeathTarget CaptureObjectDeathTarget(", "!objects.Contains(wgo)" },
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private static ObjectDeathTarget CaptureObjectDeathTarget(", "StateLifetime = coordinator?.CaptureTargetLifetime(wgo.unique_id, wgo.obj_id)," },
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private static bool IsObjectDeathTargetCurrent(", "sync.ObjectDeaths.IsTargetLifetimeCurrent(" },
            new[] { "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs", "private void ApplyObjectDeathLoss(", "!IsObjectDeathSessionCurrent(expectedSession)" },

            // ---- Shared work and timed removal use distinct host-validated and host-authored routes.
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "case SubSharedWorkDelta:" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "case SubSharedWorkHp:" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "case SubDismantleDelta:" },
            new[] { CombatSyncFile, "private void OnCombatSyncReceivedCore(", "case SubDismantleState:" },
            new[] { "Multiplayer/Gameplay/CombatReceivePolicy.cs", "internal static Route RouteOf(", "case 30: // shared work delta" },
            new[] { "Multiplayer/Gameplay/CombatReceivePolicy.cs", "internal static Route RouteOf(", "case 31: // shared work HP and contributors (host to peers, part a of d-hp1)" },
            new[] { "Multiplayer/Gameplay/CombatReceivePolicy.cs", "internal static Route RouteOf(", "case 32: // removal work delta (member to host, decision 107)" },
            new[] { "Multiplayer/Gameplay/CombatReceivePolicy.cs", "internal static Route RouteOf(", "case 33: // removal state and progress (host to peers, decision 107)" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkDelta(", "if (!IsHost || !CheckSequence(reader, senderID))" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkDelta(", "if (!TryGetSharedSessionEpoch(out ulong epoch))" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkDelta(", "SharedWorkFrameCodec.TryDecodeDelta(body, out SharedWorkDeltaFrame delta)" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkDelta(", "sharedWorkSum.Apply(delta, senderID.m_SteamID," },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkDelta(", "IsLobbyPresent(senderID.m_SteamID)" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkHp(", "!SteamP2PManager.IsExactCurrentLobbyOwner(senderID)" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkHp(", "if (!TryGetSharedSessionEpoch(out ulong epoch))" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkHp(", "frame.Incarnation != epoch" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkHp(", "!string.Equals(wgo.obj_id, frame.TargetObjId, StringComparison.Ordinal)" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkHp(", "!IsSharedWorkObject(wgo)" },
            new[] { "Multiplayer/Gameplay/CombatSync.SharedWork.cs", "internal void HandleSharedWorkHp(", "ApplyRemoteState(() => wgo.hp = written);" },
            new[] { "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "internal void HandleDismantleDelta(", "if (!IsHost || !CheckSequence(reader, senderID))" },
            new[] { "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "internal void HandleDismantleDelta(", "sync.TryAdmitDismantleDelta(frame.Uid, frame.Incarnation, senderID.m_SteamID," },
            new[] { "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "internal void HandleDismantleDelta(", "IsLobbyPresent(senderID.m_SteamID)" },
            new[] { "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "internal void HandleDismantleDelta(", "frame.WorkSequence, frame.Amount, out WorldGameObject target)" },
            new[] { "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "internal void HandleDismantleDelta(", "ApplyRemoteState(() => { target.progress += amount; });" },
            new[] { "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "internal void HandleDismantleState(", "if (IsHost || !CheckSequence(reader, senderID)) return;" },
            new[] { "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "internal void HandleDismantleState(", "!SteamP2PManager.IsExactCurrentLobbyOwner(senderID)" },
            new[] { "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "internal void HandleDismantleState(", "held != frame.Incarnation" },
            new[] { "Multiplayer/Gameplay/CombatSync.Dismantle.cs", "internal void HandleDismantleState(", "ApplyRemoteState(() =>" },
            new[] { "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "internal static bool TryEncodeDelta(", "if (frame.Incarnation == 0UL || frame.Sequence == 0U || frame.TargetUniqueId <= 0L" },
            new[] { "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "internal static bool TryDecodeDelta(", "if (stream.Position != stream.Length || decoded.TargetObjId == null)" },
            new[] { "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "internal static bool TryEncodeHp(", "!AreContributorsValid(frame.Contributors)" },
            new[] { "Multiplayer/Gameplay/SharedWorkFrameCodec.cs", "internal static bool TryDecodeHp(", "if (stream.Position != stream.Length || decoded.TargetObjId == null)" },
            new[] { "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs", "internal static bool TryEncodeDelta(", "frame.WorkSequence == 0U" },
            new[] { "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs", "internal static bool TryDecodeDelta(", "if (bytes == null || bytes.Length != DeltaBytes)" },
            new[] { "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs", "internal static bool TryEncodeState(", "frame.Contributors == null || frame.Contributors.Count > MaximumContributors" },
            new[] { "Multiplayer/Gameplay/RemovalWorkFrameCodec.cs", "internal static bool TryDecodeState(", "bytes.Length != StateHeaderBytes + ContributorBytes * count" }
        };

        // The legacy any-peer death-animation claim also feeds the host-settled
        // object-death coordinator. Keep target admission ahead of both tie
        // resolution and coordinator mutation, while still resolving a live
        // claimant tie before the dead-presentation early return.
        private static readonly string[][] OrderedPins =
        {
            new[] { CombatSyncFile, "private void HandleWgoDeathAnimation(",
                "if (!AdmitIncomingDeathClaim(", "DeathClaimPolicy.ResolveIncoming(" },
            new[] { CombatSyncFile, "private void HandleWgoDeathAnimation(",
                "DeathClaimPolicy.ResolveIncoming(", "if (!WgoEffectAdmissionPolicy.AllowsEffectApplication(" },
            new[] { CombatSyncFile, "private void HandleWgoDeathAnimation(",
                "if (!AdmitIncomingDeathClaim(", "ObjectDeaths.OnDeathFrame(" }
        };

        // Expression-bodied transport members carry no braces for a method-local pin, so each
        // is pinned by one line. The lines are written without the generic-sender call shape
        // and without "new MsgWriter(", which the inline-frame source scan counts as a writer.
        private static readonly string[][] TransportLines =
        {
            new[] { "public bool SendCombatSyncToHost(byte[] payload, Func<bool> isStillCurrent)" },
            new[] { "public bool SendCombatSyncToPeer(CSteamID peer, byte[] payload)" },
            new[] { "public bool BroadcastCombatSync(byte[] payload, Func<bool> isStillCurrent," },
            new[] { "=> HandleSyncPayload(senderID, ref reader, OnCombatSyncReceived);" },
            new[] { "MsgWriter(Op.CombatSync, (payload?.Length ?? 0) + 8)" }
        };

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read)
        {
            var result = new List<StateFieldDiagnostic>();
            var cache = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string[] pin in Pins)
            {
                if (!cache.TryGetValue(pin[0], out string source)) cache[pin[0]] = source = read?.Invoke(pin[0]) ?? "";
                if (!ControlFieldSourcePin.ContainsInMethod(source, pin[1], pin[2]))
                    result.Add(Failure(pin[1], "missing method-local guard " + pin[2]));
            }
            foreach (string[] pin in OrderedPins)
            {
                if (!cache.TryGetValue(pin[0], out string source)) cache[pin[0]] = source = read?.Invoke(pin[0]) ?? "";
                string method = LaneSourcePins.MethodText(source, pin[1]);
                string body = LaneSourcePins.Strip(method);
                int first = body.IndexOf(LaneSourcePins.Strip(pin[2]), StringComparison.Ordinal);
                int second = body.IndexOf(LaneSourcePins.Strip(pin[3]), StringComparison.Ordinal);
                if (method == null || first < 0 || second < 0 || first >= second)
                    result.Add(Failure(pin[1], "method-local combat guards are out of order: " + pin[2] + " must precede " + pin[3]));
            }
            string transport = read?.Invoke("Network/Steam/SteamP2PManager.cs") ?? "";
            foreach (string[] line in TransportLines)
                if (transport.IndexOf(line[0], StringComparison.Ordinal) < 0)
                    result.Add(Failure("transport", "missing combat transport line " + line[0]));
            return result.ToArray();
        }

        private static StateFieldDiagnostic Failure(string name, string message) => new StateFieldDiagnostic(
            StateFieldDiagnosticCode.WireVocabularyMismatch, StateFieldManifest.CombatSyncFramePayloadId, name ?? "", message);
    }
}
