using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;
using InventorySnapshot = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.Snapshot;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;
using InventoryDropEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.DropEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum InventoryBaselineApplyResult
    {
        Deferred,
        Applied,
        Stale
    }

    public partial class InventorySync
    {
        private sealed class ReceiverBaselineLifetime
        {
            internal InventorySync Sync;
            internal OnlineCoopManager Online;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal ActorOperationSessionBinding Session;
            internal object Lifecycle;
            internal object SubscriptionCycle;
            internal MainGame Game;
            internal GameSave Save;
            internal object WorldRoot;
            internal WGORegistry WgoRegistry;
            internal WorldGameObject LocalActor;
            internal WorldGameObject RegisteredLocalActor;
            internal DropsList DropList;
            internal List<DropResGameObject> DropObjects;
            internal ulong CharacterSessionGeneration;

            internal bool IsCurrent(InventorySync owner)
            {
                // Session validation is kept between two callback-free root
                // passes; the terminal pass is also exposed for readiness
                // publication after all callback-capable queries have finished.
                return IsPassiveCurrent(owner) && Transport.IsStateReceiverSessionBound(Session) &&
                    IsPassiveCurrent(owner);
            }

            internal bool IsPassiveCurrent(InventorySync owner) =>
                    owner != null && Session != null && Online != null && Transport != null &&
                    Lobby != null && Game != null && Save != null && WgoRegistry != null &&
                    LocalActor != null && RegisteredLocalActor != null && DropList != null &&
                    DropObjects != null && ReferenceEquals(owner, Sync) &&
                    ReferenceEquals(InventorySync.Instance, Sync) && owner.isSyncEnabled &&
                    owner.isActiveAndEnabled &&
                    ReferenceEquals(owner.inventorySyncLifecycleIncarnation, Lifecycle) &&
                    ReferenceEquals(owner.receiverSubscriptionCycle, SubscriptionCycle) &&
                    ReferenceEquals(owner.receiverSubscriptionTransport, Transport) &&
                    ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                    Online.IsOnlineCoopEnabled &&
                    Online.IsHost == (Session.Role == ActorOperationSessionRole.Host) &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                    ReferenceEquals(MainGame.me, Game) &&
                    ReferenceEquals(Game?.save, Save) &&
                    ReferenceEquals(Game?.world_root, WorldRoot) &&
                    ReferenceEquals(WGORegistry.Instance, WgoRegistry) &&
                    ReferenceEquals(Game?.player, LocalActor) &&
                    ReferenceEquals(Online.LocalPlayerComponent?.wgo, RegisteredLocalActor) &&
                    ReferenceEquals(DropsList.me, DropList) &&
                    ReferenceEquals(DropList?.drops, DropObjects) &&
                    SteamIdCharacterResolver.SessionGeneration == CharacterSessionGeneration;

            internal bool SameNativeSessionRoots(InventorySync owner,
                LocalOperationAuthority authority, DropsList dropList,
                List<DropResGameObject> dropObjects)
            {
                return IsCurrent(owner) &&
                    ReferenceEquals(Online, authority?.Online) &&
                    ReferenceEquals(Transport, authority?.Transport) &&
                    ReferenceEquals(Lobby, authority?.Lobby) &&
                    ReferenceEquals(Session, authority?.Session) &&
                    ReferenceEquals(Lifecycle, authority?.SyncLifecycleIncarnation) &&
                    ReferenceEquals(SubscriptionCycle, authority?.SubscriptionCycle) &&
                    ReferenceEquals(Game, authority?.Game) &&
                    ReferenceEquals(Save, authority?.Save) &&
                    ReferenceEquals(WorldRoot, authority?.WorldRoot) &&
                    ReferenceEquals(WgoRegistry, WGORegistry.Instance) &&
                    ReferenceEquals(LocalActor, authority?.LocalPlayer) &&
                    ReferenceEquals(RegisteredLocalActor, authority?.RegisteredLocalPlayer) &&
                    ReferenceEquals(DropList, dropList) &&
                    ReferenceEquals(DropObjects, dropObjects) &&
                    CharacterSessionGeneration == authority.CharacterSessionGeneration;
            }
        }

        private ReceiverBaselineLifetime receiverBaselineLifetime;
        private bool capturingReceiverBaseline;
        private bool applyingReceiverBaseline;
        private HostAcceptedDropCustody hostAcceptedDropCustody;

        private sealed class HostAcceptedDropCustody
        {
            internal ReceiverBaselineLifetime Lifetime;
            internal CombatSync Combat;
            internal ReliableTransport Reliable;
            internal object HostPeerLifetime;
            internal Dictionary<string, AcceptedDropRegistration> Registrations;
        }

        private sealed class AcceptedDropRegistration
        {
            internal DropResGameObject Target;
            internal object RegistrationToken;
        }

        private sealed class InventoryBaselineCensus
        {
            internal SnapshotCaptureProof Proof;
            internal Dictionary<string, WorldGameObject> WgoTargets;
            internal Dictionary<string, DropResGameObject> DropTargets;
            internal Dictionary<string, object> DropRegistrationTokens;
            internal List<InventoryDropEntry> Drops;
            internal SnapshotCaptureProof CurrentProof;
            internal InventoryBaselineNativeContentPins NativeContentPins;
            // Containers active here that the host's offer leaves out; they
            // keep what this game loaded (counted for the log only).
            internal int NotOfferedHere;
        }

        private sealed class InventoryBaselineNativeContentPins
        {
            private const int MaxObjects = 32768;
            private const int MaxDepth = 16;
            private const int MaxValues = 65536;
            private const int MaxListEntries = 8192;
            private static readonly string[] ItemFieldNames =
            {
                "chance_group", "common_chance", "drop_zone_id", "equipped_as",
                "id", "inventory", "is_unique", "linked_id", "max_value",
                "min_value", "multiquality_items", "secondary_inventory",
                "self_chance", "sub_name", "value", "_params", "worker_unique_id"
            };
            private static readonly string[] GameResFieldNames =
            {
                "_res_type", "_res_v", "_hp", "_progress", "_money", "_durability"
            };
            private static readonly string[] ExpressionFieldNames =
            {
                "_expression", "_simplified", "_simpified_float", "default_value"
            };
            private static readonly BindingFlags InstanceFieldFlags =
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            private sealed class ObjectPin
            {
                internal object Target;
                internal Type Type;
                internal NativeObjectKind Kind;
                internal FieldInfo[] Fields;
                internal ValuePin[] FieldValues;
                internal ValuePin[] ListValues;

                internal bool IsCurrent()
                {
                    if (Target == null || Target.GetType() != Type) return false;
                    if (Kind == NativeObjectKind.ItemList)
                    {
                        List<Item> list = (List<Item>)Target;
                        if (list.Count != ListValues.Length)
                            return false;
                        for (int i = 0; i < ListValues.Length; i++)
                            if (!ListValues[i].IsCurrent(list[i])) return false;
                        return true;
                    }
                    if (Kind == NativeObjectKind.StringList)
                    {
                        List<string> list = (List<string>)Target;
                        if (list.Count != ListValues.Length) return false;
                        for (int i = 0; i < ListValues.Length; i++)
                            if (!ListValues[i].IsCurrent(list[i])) return false;
                        return true;
                    }
                    if (Kind == NativeObjectKind.FloatList)
                    {
                        List<float> list = (List<float>)Target;
                        if (list.Count != ListValues.Length) return false;
                        for (int i = 0; i < ListValues.Length; i++)
                            if (!ListValues[i].IsCurrent(list[i])) return false;
                        return true;
                    }
                    if (Fields == null || FieldValues == null ||
                        Fields.Length != FieldValues.Length)
                        return false;
                    for (int i = 0; i < Fields.Length; i++)
                        if (!FieldValues[i].IsCurrent(Fields[i].GetValue(Target)))
                            return false;
                    return true;
                }
            }

            private sealed class ValuePin
            {
                internal Type Type;
                internal bool IsNull;
                internal bool IsReference;
                internal bool IsScalar;
                internal object Expected;

                internal bool IsCurrent(object value)
                {
                    if (IsNull) return value == null;
                    if (value == null || value.GetType() != Type) return false;
                    if (IsReference) return ReferenceEquals(Expected, value);
                    if (IsScalar) return SameScalar(Expected, value, Type);
                    return false;
                }
            }

            private enum NativeObjectKind
            {
                Item,
                GameRes,
                SmartExpression,
                ItemList,
                StringList,
                FloatList
            }

            private readonly List<ObjectPin> objects = new List<ObjectPin>();
            private readonly Dictionary<object, ObjectPin> byReference =
                new Dictionary<object, ObjectPin>(NativeObjectReferenceComparer.Instance);
            private readonly HashSet<object> activePath =
                new HashSet<object>(NativeObjectReferenceComparer.Instance);
            private int capturedValues;

            private InventoryBaselineNativeContentPins() { }

            internal static bool TryCapture(
                InventoryBaselineCensus census,
                SnapshotReceiveLease lease,
                out InventoryBaselineNativeContentPins pins)
            {
                pins = null;
                if (census?.WgoTargets == null || lease?.DropObjects == null ||
                    !ReferenceEquals(DropsList.me, lease.DropList) ||
                    !ReferenceEquals(lease.DropList?.drops, lease.DropObjects))
                    return false;

                var captured = new InventoryBaselineNativeContentPins();
                try
                {
                    foreach (WorldGameObject wgo in census.WgoTargets.Values)
                    {
                        if (wgo?.data == null || !captured.CaptureReference(wgo.data, 0))
                            return false;
                    }
                    for (int i = 0; i < lease.DropObjects.Count; i++)
                    {
                        DropResGameObject drop = lease.DropObjects[i];
                        if (drop != null && drop.res != null &&
                            !captured.CaptureReference(drop.res, 0))
                            return false;
                    }
                }
                catch (Exception)
                {
                    return false;
                }
                if (!captured.IsCurrent()) return false;
                pins = captured;
                return true;
            }

            internal static bool TryCaptureHostSnapshot(
                SnapshotCaptureProof proof,
                List<WorldGameObject> selectedWgoTargets,
                out InventoryBaselineNativeContentPins pins)
            {
                pins = null;
                if (proof == null || selectedWgoTargets == null ||
                    !proof.DropListCaptured || proof.DropRows == null ||
                    !IsSnapshotCaptureProofPassiveCurrent(proof) ||
                    !ReferenceEquals(DropsList.me, proof.DropList) ||
                    !ReferenceEquals(proof.DropList?.drops, proof.DropObjects))
                    return false;

                var captured = new InventoryBaselineNativeContentPins();
                try
                {
                    for (int i = 0; i < selectedWgoTargets.Count; i++)
                    {
                        WorldGameObject target = selectedWgoTargets[i];
                        if (target == null ||
                            !proof.WgoTargetByReference.TryGetValue(
                                target, out SnapshotWgoCapturePin targetPin) ||
                            !ReferenceEquals(target.data, targetPin?.Data) ||
                            target.data == null ||
                            !captured.CaptureReference(target.data, 0))
                            return false;
                    }

                    if (proof.DropObjects != null)
                    {
                        if (proof.DropObjects.Count != proof.DropRows.Length)
                            return false;
                        for (int i = 0; i < proof.DropObjects.Count; i++)
                        {
                            DropResGameObject drop = proof.DropObjects[i];
                            SnapshotDropCapturePin dropPin = proof.DropRows[i];
                            if (!ReferenceEquals(drop, dropPin?.Target))
                                return false;
                            if (drop?.res != null &&
                                !captured.CaptureReference(drop.res, 0))
                                return false;
                        }
                    }
                }
                catch (Exception)
                {
                    return false;
                }

                if (!captured.IsCurrent() ||
                    !IsSnapshotCaptureProofPassiveCurrent(proof))
                    return false;
                pins = captured;
                return true;
            }

            internal bool IsCurrent()
            {
                for (int i = 0; i < objects.Count; i++)
                    if (!objects[i].IsCurrent()) return false;
                return true;
            }

            private bool CaptureReference(object target, int depth)
            {
                if (target == null) return true;
                if (activePath.Contains(target)) return false;
                if (byReference.ContainsKey(target)) return true;
                if (depth > MaxDepth || objects.Count >= MaxObjects) return false;

                if (!TryClassifyNativeObject(target.GetType(),
                        out NativeObjectKind kind, out FieldInfo[] fields))
                    return false;
                var pin = new ObjectPin
                {
                    Target = target,
                    Type = target.GetType(),
                    Kind = kind,
                    Fields = fields
                };
                byReference.Add(target, pin);
                objects.Add(pin);
                activePath.Add(target);
                try
                {
                    if (kind == NativeObjectKind.ItemList ||
                        kind == NativeObjectKind.StringList ||
                        kind == NativeObjectKind.FloatList)
                    {
                        int count = GetNativeListCount(target, kind);
                        if (count < 0 || count > MaxListEntries ||
                            !ConsumeValues(count)) return false;
                        pin.ListValues = new ValuePin[count];
                        for (int i = 0; i < count; i++)
                        {
                            object value = GetNativeListValue(target, kind, i);
                            if (!TryCaptureValue(value, depth + 1,
                                    out ValuePin member)) return false;
                            pin.ListValues[i] = member;
                        }
                        return true;
                    }

                    pin.FieldValues = new ValuePin[fields.Length];
                    for (int i = 0; i < fields.Length; i++)
                    {
                        if (!ConsumeValues(1)) return false;
                        object value = fields[i].GetValue(target);
                        if (!TryCaptureValue(value, depth + 1,
                                out ValuePin member)) return false;
                        pin.FieldValues[i] = member;
                    }
                    return true;
                }
                finally
                {
                    activePath.Remove(target);
                }
            }

            private bool TryCaptureValue(object value, int depth, out ValuePin pin)
            {
                pin = null;
                if (value == null)
                {
                    pin = new ValuePin { IsNull = true };
                    return true;
                }

                Type type = value.GetType();
                if (IsScalar(type))
                {
                    pin = new ValuePin
                    {
                        Type = type,
                        Expected = value,
                        IsScalar = true
                    };
                    return true;
                }

                if (!type.IsValueType)
                {
                    pin = new ValuePin { Type = type, Expected = value, IsReference = true };
                    return CaptureReference(value, depth);
                }

                return false;
            }

            private bool ConsumeValues(int count)
            {
                if (count < 0 || capturedValues > MaxValues - count) return false;
                capturedValues += count;
                return true;
            }

            private static bool TryClassifyNativeObject(
                Type type,
                out NativeObjectKind kind,
                out FieldInfo[] fields)
            {
                kind = default(NativeObjectKind);
                fields = null;
                if (type == typeof(Item))
                {
                    kind = NativeObjectKind.Item;
                    return TryGetExactFields(type, ItemFieldNames, out fields) &&
                        HasExactFieldType(fields, "inventory", typeof(List<Item>)) &&
                        HasExactFieldType(fields, "secondary_inventory", typeof(List<Item>)) &&
                        HasExactFieldType(fields, "multiquality_items", typeof(List<string>)) &&
                        HasExactFieldType(fields, "_params", typeof(GameRes));
                }
                if (type == typeof(GameRes))
                {
                    kind = NativeObjectKind.GameRes;
                    return TryGetExactFields(type, GameResFieldNames, out fields) &&
                        HasExactFieldType(fields, "_res_type", typeof(List<string>)) &&
                        HasExactFieldType(fields, "_res_v", typeof(List<float>));
                }
                if (type == typeof(SmartExpression))
                {
                    kind = NativeObjectKind.SmartExpression;
                    return TryGetExactFields(type, ExpressionFieldNames, out fields);
                }
                if (type == typeof(List<Item>)) kind = NativeObjectKind.ItemList;
                else if (type == typeof(List<string>)) kind = NativeObjectKind.StringList;
                else if (type == typeof(List<float>)) kind = NativeObjectKind.FloatList;
                else return false;
                return true;
            }

            private static bool TryGetExactFields(
                Type type,
                string[] names,
                out FieldInfo[] fields)
            {
                fields = new FieldInfo[names.Length];
                for (int i = 0; i < names.Length; i++)
                {
                    FieldInfo field = type.GetField(names[i], InstanceFieldFlags);
                    if (field == null || field.IsStatic) return false;
                    fields[i] = field;
                }
                return true;
            }

            private static bool HasExactFieldType(
                FieldInfo[] fields,
                string name,
                Type expected)
            {
                if (fields == null) return false;
                for (int i = 0; i < fields.Length; i++)
                    if (string.Equals(fields[i].Name, name, StringComparison.Ordinal))
                        return fields[i].FieldType == expected;
                return false;
            }

            private static int GetNativeListCount(object target, NativeObjectKind kind)
            {
                if (kind == NativeObjectKind.ItemList)
                    return ((List<Item>)target).Count;
                if (kind == NativeObjectKind.StringList)
                    return ((List<string>)target).Count;
                if (kind == NativeObjectKind.FloatList)
                    return ((List<float>)target).Count;
                return -1;
            }

            private static object GetNativeListValue(
                object target,
                NativeObjectKind kind,
                int index)
            {
                if (kind == NativeObjectKind.ItemList)
                    return ((List<Item>)target)[index];
                if (kind == NativeObjectKind.StringList)
                    return ((List<string>)target)[index];
                if (kind == NativeObjectKind.FloatList)
                    return ((List<float>)target)[index];
                return null;
            }

            private static bool IsScalar(Type type) =>
                type == typeof(string) || type.IsPrimitive || type.IsEnum ||
                type == typeof(decimal) || type == typeof(DateTime) ||
                type == typeof(TimeSpan) || type == typeof(Guid);

            private static bool SameScalar(object left, object right, Type type)
            {
                if (type == typeof(string))
                    return string.Equals((string)left, (string)right,
                        StringComparison.Ordinal);
                if (type == typeof(float))
                    return BitConverter.ToInt32(BitConverter.GetBytes((float)left), 0) ==
                        BitConverter.ToInt32(BitConverter.GetBytes((float)right), 0);
                if (type == typeof(double))
                    return BitConverter.ToInt64(BitConverter.GetBytes((double)left), 0) ==
                        BitConverter.ToInt64(BitConverter.GetBytes((double)right), 0);
                return left.Equals(right);
            }


            private sealed class NativeObjectReferenceComparer : IEqualityComparer<object>
            {
                internal static readonly NativeObjectReferenceComparer Instance =
                    new NativeObjectReferenceComparer();
                public new bool Equals(object left, object right) =>
                    ReferenceEquals(left, right);
                public int GetHashCode(object value) =>
                    RuntimeHelpers.GetHashCode(value);
            }
        }

        /// <summary>
        /// Historical applied-offer evidence for this exact receiver/native
        /// session lifetime. Inventory contents are deliberately not hashed:
        /// ordinary gameplay evolution does not revoke a completed baseline.
        /// </summary>
        internal object ReceiverBaselineLifetimeToken
        {
            get
            {
                ReceiverBaselineLifetime lifetime = receiverBaselineLifetime;
                if (lifetime != null && !lifetime.IsCurrent(this))
                    receiverBaselineLifetime = null;
                return receiverBaselineLifetime;
            }
        }

        /// <summary>
        /// Callback-free terminal proof used after readiness/native queries.
        /// The opaque lifetime must still be the exact published receiver token.
        /// </summary>
        internal bool IsReceiverBaselineLifetimePassivelyCurrent(object token)
        {
            var lifetime = token as ReceiverBaselineLifetime;
            return lifetime != null && ReferenceEquals(receiverBaselineLifetime, lifetime) &&
                lifetime.IsPassiveCurrent(this) &&
                ReferenceEquals(receiverBaselineLifetime, lifetime);
        }

        /// <summary>
        /// Captures the current host's full eligible WGO and drop projection.
        /// This shares the ordinary uint sequence without consuming periodic
        /// dirty state, de-duplication fingerprints, or send tickets.
        /// </summary>
        internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)
        {
            payload = null;
            if (isStillReady == null || capturingReceiverBaseline || !isSyncEnabled ||
                !IsStateReceiverReady || !MainGame.game_started ||
                SyncBehaviour.GlobalRemoteApplyActive || !InventorySnapshotV2Codec.EnsureFieldCoverage())
                return false;

            capturingReceiverBaseline = true;
            try
            {
                if (!TryCaptureLocalOperationAuthority(
                        LocalOperationAuthorityKind.InventorySnapshot,
                    out LocalOperationAuthority authority) ||
                    authority.Session?.Role != ActorOperationSessionRole.Host ||
                    authority.Session.LocalActorSteamId != authority.Session.HostSteamId ||
                    !IsLocalOperationAuthorityCurrent(authority) || !isStillReady())
                    return false;

                if (!TryAdoptOutgoingSnapshotSequence(authority.Session) ||
                    !IsLocalOperationAuthorityPassiveCurrent(authority) ||
                    !isStillReady())
                    return false;
                uint sequenceBeforeCapture = nextSequence;

                SnapshotUpdateTick tick = CaptureSnapshotUpdateContext();
                if (!tick.HasSession || !ReferenceEquals(tick.Session, authority.Session) ||
                    !IsSnapshotUpdateTickCurrent(tick, requireLatest: false) || !isStillReady())
                    return false;

                var captureProof = new SnapshotCaptureProof();
                InventoryBaselineNativeContentPins nativeContentPins = null;
                Func<bool> isCaptureCurrent = () =>
                    InventorySnapshotV2Codec.EnsureFieldCoverage() &&
                    IsSnapshotUpdateTickCurrent(tick, requireLatest: false) &&
                    IsLocalOperationAuthorityPassiveCurrent(authority) &&
                    (nativeContentPins == null || nativeContentPins.IsCurrent()) &&
                    IsSnapshotCaptureProofCurrentForPhase(captureProof);

                InventorySnapshot snapshot = CaptureSnapshot(
                    fullSnapshot: true,
                    isCurrent: isCaptureCurrent,
                    extraDirtyWgoKeys: null,
                    captureProof: captureProof,
                    includeWgo: wgo => IsReceiverBaselineEligibleWgo(wgo, isCaptureCurrent),
                    beforeSerialize: (proof, selectedWgoTargets) =>
                    {
                        if (!InventoryBaselineNativeContentPins.TryCaptureHostSnapshot(
                                proof, selectedWgoTargets, out nativeContentPins))
                            throw new InvalidOperationException(
                                "Native content could not be pinned before baseline serialization.");
                    });
                if (snapshot == null || !snapshot.IsFull || snapshot.HasToolbar || !snapshot.HasDrops ||
                    snapshot.OriginSteamId != authority.Session.HostSteamId ||
                    nextSequence != sequenceBeforeCapture ||
                    !isCaptureCurrent() || !IsLocalOperationAuthorityCurrent(authority) ||
                    !isStillReady() || nativeContentPins == null ||
                    !nativeContentPins.IsCurrent())
                    return false;

                if (sequenceBeforeCapture == uint.MaxValue)
                    return false;
                uint sequence = sequenceBeforeCapture + 1U;
                snapshot.Sequence = sequence;
                if (!InventorySnapshotV2Codec.TryEncode(snapshot, out byte[] frozen) ||
                    frozen == null || frozen.Length > InventorySnapshotV2Codec.MaxFrameBytes ||
                    !isCaptureCurrent() || !IsLocalOperationAuthorityCurrent(authority) ||
                    !isStillReady() || nativeContentPins == null ||
                    !nativeContentPins.IsCurrent() ||
                    nextSequence != sequenceBeforeCapture ||
                    !IsSnapshotCaptureProofCurrentForPhase(captureProof))
                    return false;

            var lifetime = CreateReceiverBaselineLifetime(
                    authority, captureProof.DropList, captureProof.DropObjects,
                    captureProof.Registry);
                if (!lifetime.IsCurrent(this) || !isStillReady() ||
                    !IsLocalOperationAuthorityPassiveCurrent(authority) ||
                    !IsSnapshotUpdateTickCurrent(tick, requireLatest: false) ||
                    !IsSnapshotCaptureProofCurrentForPhase(captureProof) ||
                    nativeContentPins == null || !nativeContentPins.IsCurrent() ||
                    nextSequence != sequenceBeforeCapture)
                    return false;

                // No callbacks separate shared cursor reservation, lifetime
                // retention and returning the immutable body to the coordinator.
                if (!TryCommitOutgoingSnapshotSequence(
                        authority.Session, sequenceBeforeCapture, sequence))
                    return false;
                receiverBaselineLifetime = lifetime;
                payload = frozen;
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Inventory receiver baseline capture deferred: " + ex.Message);
                return false;
            }
            finally
            {
                capturingReceiverBaseline = false;
            }
        }

        private ReceiverBaselineLifetime CreateReceiverBaselineLifetime(
            LocalOperationAuthority authority,
            DropsList dropList,
            List<DropResGameObject> dropObjects,
            WGORegistry registry)
        {
            ReceiverBaselineLifetime prior = ReceiverBaselineLifetimeToken as ReceiverBaselineLifetime;
            if (prior != null && prior.SameNativeSessionRoots(this, authority, dropList, dropObjects))
                return prior;
            return new ReceiverBaselineLifetime
            {
                Sync = this,
                Online = authority.Online,
                Transport = authority.Transport,
                Lobby = authority.Lobby,
                Session = authority.Session,
                Lifecycle = authority.SyncLifecycleIncarnation,
                SubscriptionCycle = authority.SubscriptionCycle,
                Game = authority.Game,
                Save = authority.Save,
                WorldRoot = authority.WorldRoot,
                WgoRegistry = registry,
                LocalActor = authority.LocalPlayer,
                RegisteredLocalActor = authority.RegisteredLocalPlayer,
                DropList = dropList,
                DropObjects = dropObjects,
                CharacterSessionGeneration = authority.CharacterSessionGeneration
            };
        }

        private ReceiverBaselineLifetime CreateReceiverBaselineLifetime(
            SnapshotReceiveLease lease,
            WGORegistry registry)
        {
            ReceiverBaselineLifetime prior = ReceiverBaselineLifetimeToken as ReceiverBaselineLifetime;
            if (prior != null && prior.IsCurrent(this) &&
                ReferenceEquals(prior.Session, lease.Session) &&
                ReferenceEquals(prior.DropList, lease.DropList) &&
                ReferenceEquals(prior.DropObjects, lease.DropObjects))
                return prior;
            return new ReceiverBaselineLifetime
            {
                Sync = this,
                Online = lease.Online,
                Transport = lease.Transport,
                Lobby = lease.Lobby,
                Session = lease.Session,
                Lifecycle = inventorySyncLifecycleIncarnation,
                SubscriptionCycle = lease.SubscriptionCycle,
                Game = (MainGame)lease.Game,
                Save = lease.Save,
                WorldRoot = lease.WorldRoot,
                WgoRegistry = registry,
                LocalActor = lease.LocalActor,
                RegisteredLocalActor = lease.RegisteredLocalActor,
                DropList = lease.DropList,
                DropObjects = lease.DropObjects,
                CharacterSessionGeneration = lease.CharacterSessionGeneration
            };
        }

        private ReceiverBaselineLifetime CreateReceiverBaselineLifetime(
            SnapshotReceiveLease lease) =>
            CreateReceiverBaselineLifetime(lease, WGORegistry.Instance);

        private bool TryPrepareHostAcceptedDropCustody(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            out HostAcceptedDropCustody prepared)
        {
            prepared = null;
            if (snapshot == null || lease == null || lease.LocalIsHost ||
                snapshot.OriginSteamId != lease.Session.HostSteamId ||
                !snapshot.HasDrops)
                return snapshot != null && lease != null;

            var lifetime = CreateReceiverBaselineLifetime(lease, WGORegistry.Instance);
            CombatSync combat = CombatSync.Instance;
            ReliableTransport reliable = lease.Transport?.Reliable;
            object hostPeerLifetime = reliable?.CaptureZoneNavQueueLifetime(
                new CSteamID(lease.Session.HostSteamId));
            if (!lifetime.IsCurrent(this) || combat == null || reliable == null ||
                hostPeerLifetime == null ||
                !ReferenceEquals(lease.Transport.Reliable, reliable) ||
                !reliable.IsZoneNavQueueLifetimeCurrent(
                    new CSteamID(lease.Session.HostSteamId), hostPeerLifetime))
                return false;
            var registrations = new Dictionary<string, AcceptedDropRegistration>(
                StringComparer.Ordinal);
            for (int i = 0; i < snapshot.Drops.Count; i++)
            {
                InventoryDropEntry entry = snapshot.Drops[i];
                if (entry == null || !CombatSync.IsValidDropNetId(entry.NetId) ||
                    registrations.ContainsKey(entry.NetId) ||
                    !combat.TryGetSnapshotDropRegistration(
                        entry.NetId,
                        out DropResGameObject target,
                        out object registrationToken) ||
                    target == null || registrationToken == null ||
                    !ContainsDropReference(lease.DropObjects, target))
                    return false;
                registrations.Add(entry.NetId, new AcceptedDropRegistration
                {
                    Target = target,
                    RegistrationToken = registrationToken
                });
            }
            if (!lifetime.IsCurrent(this) || !ReferenceEquals(CombatSync.Instance, combat) ||
                !ReferenceEquals(lease.Transport.Reliable, reliable) ||
                !reliable.IsZoneNavQueueLifetimeCurrent(
                    new CSteamID(lease.Session.HostSteamId), hostPeerLifetime))
                return false;
            prepared = new HostAcceptedDropCustody
            {
                Lifetime = lifetime,
                Combat = combat,
                Reliable = reliable,
                HostPeerLifetime = hostPeerLifetime,
                Registrations = registrations
            };
            return true;
        }

        private bool HasCurrentHostAcceptedDropCustody(
            string netId,
            DropResGameObject target,
            CombatSync combat,
            SnapshotReceiveLease lease)
        {
            HostAcceptedDropCustody custody = hostAcceptedDropCustody;
            if (custody == null) return false;
            if (custody.Lifetime == null || !custody.Lifetime.IsCurrent(this) ||
                lease == null || !ReferenceEquals(custody.Lifetime.Session, lease.Session) ||
                !ReferenceEquals(custody.Lifetime.DropList, lease.DropList) ||
                !ReferenceEquals(custody.Lifetime.DropObjects, lease.DropObjects) ||
                !ReferenceEquals(custody.Combat, combat) ||
                !ReferenceEquals(CombatSync.Instance, combat) ||
                !ReferenceEquals(lease.Transport?.Reliable, custody.Reliable) ||
                custody.Reliable == null ||
                !custody.Reliable.IsZoneNavQueueLifetimeCurrent(
                    new CSteamID(lease.Session.HostSteamId), custody.HostPeerLifetime))
            {
                hostAcceptedDropCustody = null;
                return false;
            }
            return custody.Registrations != null &&
                custody.Registrations.TryGetValue(netId,
                    out AcceptedDropRegistration accepted) &&
                ReferenceEquals(accepted?.Target, target) &&
                accepted.RegistrationToken != null &&
                ReferenceEquals(
                    accepted.RegistrationToken,
                    combat.GetSnapshotDropRegistrationToken(target, netId));
        }

        private bool CanRemoveOmittedBaselineDrop(
            SnapshotDropCapturePin pin,
            SnapshotReceiveLease lease)
        {
            if (pin == null || pin.Target == null || !pin.NetIdCaptured ||
                !CombatSync.IsValidDropNetId(pin.NetId) || lease?.Session == null)
                return false;
            CombatSync combat = CombatSync.Instance;
            if (combat == null ||
                !combat.TryGetSnapshotDropRegistration(
                    pin.NetId,
                    out DropResGameObject currentTarget,
                    out object registrationToken) ||
                !ReferenceEquals(currentTarget, pin.Target) ||
                registrationToken == null ||
                !ContainsDropReference(lease.DropObjects, pin.Target))
                return false;
            return HasCurrentHostAcceptedDropCustody(
                       pin.NetId, pin.Target, combat, lease) ||
                   combat.HasSnapshotDropHostCreateCustody(
                       pin.NetId,
                       pin.Target,
                       lease.Session,
                       lease.Save,
                       lease.WorldRoot,
                       lease.DropList,
                       lease.DropObjects);
        }

        private static bool ContainsDropReference(
            List<DropResGameObject> drops,
            DropResGameObject expected)
        {
            if (drops == null || expected == null) return false;
            for (int i = 0; i < drops.Count; i++)
                if (ReferenceEquals(drops[i], expected)) return true;
            return false;
        }

        internal InventoryBaselineApplyResult TryApplyReceiverBaseline(
            CSteamID sender,
            StateBaselineMessage offer,
            Func<bool> isStillReady)
        {
            if (offer == null || !offer.IsSnapshot ||
                offer.SnapshotKind != StateBaselineKind.InventorySnapshot ||
                isStillReady == null || applyingReceiverBaseline || capturingReceiverBaseline)
                return InventoryBaselineApplyResult.Deferred;
            byte[] payload = offer.CopyPayload();
            if (payload == null || !PayloadEquals(payload, offer.CopyPayload()))
                return InventoryBaselineApplyResult.Deferred;

            applyingReceiverBaseline = true;
            try
            {
                return ReceiveInventorySnapshot(sender, payload, offer, isStillReady);
            }
            finally
            {
                applyingReceiverBaseline = false;
            }
        }

        internal bool IsReceiverBaselineOfferCurrent(StateBaselineMessage offer)
        {
            if (offer == null || !offer.IsSnapshot ||
                offer.SnapshotKind != StateBaselineKind.InventorySnapshot ||
                offer.Sequence == 0 || offer.Sequence > uint.MaxValue ||
                offer.Sequence > nextSequence ||
                ReceiverBaselineLifetimeToken == null)
                return false;
            return TryCaptureLocalOperationAuthority(
                       LocalOperationAuthorityKind.InventorySnapshot,
                       out LocalOperationAuthority authority) &&
                   authority.Session?.Role == ActorOperationSessionRole.Host &&
                   authority.Session.HostSteamId == offer.Request.HostSteamId &&
                   authority.Session.LobbyId == offer.Request.LobbyId &&
                   authority.Session.Epoch == offer.Request.SessionEpoch &&
                   authority.Session.LocalActorSteamId == authority.Session.HostSteamId &&
                   IsLocalOperationAuthorityPassiveCurrent(authority) &&
                   ReceiverBaselineLifetimeToken != null;
        }

        /// <summary>
        /// Validates a frozen targeted offer without callback-capable authority
        /// queries, for the final proof immediately before reliable publication.
        /// </summary>
        internal bool IsReceiverBaselineOfferPassivelyCurrent(
            StateBaselineMessage offer, object lifetimeToken)
        {
            var lifetime = lifetimeToken as ReceiverBaselineLifetime;
            if (lifetime == null || !ReferenceEquals(receiverBaselineLifetime, lifetime) ||
                !lifetime.IsPassiveCurrent(this) || offer == null ||
                !offer.IsSnapshot || offer.SnapshotKind != StateBaselineKind.InventorySnapshot ||
                offer.Sequence == 0UL || offer.Sequence > uint.MaxValue ||
                offer.Sequence > nextSequence || !offer.EnsureEnvelopeCoverage() ||
                !InventorySnapshotV2Codec.TryDecodeFullHostBaseline(
                    offer.CopyPayload(), offer.Request.HostSteamId,
                    out InventorySnapshot snapshot))
                return false;

            ActorOperationSessionBinding session = lifetime.Session;
            return session != null && session.Role == ActorOperationSessionRole.Host &&
                session.LocalActorSteamId == session.HostSteamId &&
                offer.Request.MatchesSession(session) &&
                offer.Request.ActorSteamId != session.LocalActorSteamId &&
                snapshot.OriginSteamId == session.HostSteamId &&
                snapshot.Sequence == (uint)offer.Sequence &&
                ReferenceEquals(receiverBaselineLifetime, lifetime) &&
                lifetime.IsPassiveCurrent(this);
        }

        /// <summary>
        /// Validates an already installed host offer at the client's terminal
        /// receipt boundary. The exact receive lifetime and offer are checked
        /// without re-running native or session authorization callbacks.
        /// </summary>
        internal bool IsReceiverBaselineAppliedOfferPassivelyCurrent(
            StateBaselineMessage offer, object lifetimeToken)
        {
            var lifetime = lifetimeToken as ReceiverBaselineLifetime;
            if (lifetime == null || !ReferenceEquals(receiverBaselineLifetime, lifetime) ||
                !lifetime.IsPassiveCurrent(this) || offer == null ||
                !offer.IsSnapshot || offer.SnapshotKind != StateBaselineKind.InventorySnapshot ||
                !offer.EnsureEnvelopeCoverage() ||
                !InventorySnapshotV2Codec.TryDecodeFullHostBaseline(
                    offer.CopyPayload(), offer.Request.HostSteamId,
                    out InventorySnapshot snapshot))
                return false;

            ActorOperationSessionBinding session = lifetime.Session;
            return session != null && session.Role == ActorOperationSessionRole.Client &&
                session.LocalActorSteamId == offer.Request.ActorSteamId &&
                offer.Request.MatchesSession(session) &&
                snapshot.OriginSteamId == session.HostSteamId &&
                snapshot.Sequence == offer.Sequence &&
                ReferenceEquals(receiverBaselineLifetime, lifetime) &&
                lifetime.IsPassiveCurrent(this);
        }

        private static bool PayloadEquals(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }

        private static bool IsReceiverBaselineEligibleWgo(
            WorldGameObject wgo,
            Func<bool> isCurrent = null)
        {
            if (!ShouldSyncWgo(wgo, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent) || IsLocalPlayerWgo(wgo) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                QuestSideEffectSync.IsHostOwnedStarterContainer(wgo) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                CraftSync.Instance?.ShouldPreserveAutopsyInventory(wgo) == true)
                return false;
            // P1-02: a container withheld from synchronization (an item in it
            // holds a secondary list the native item JSON cannot carry) is not
            // part of the baseline. The host leaves it out of its capture and
            // the joiner leaves it out of its census with the same test, on the
            // copy it loaded from the same save, so neither side offers or
            // expects it; the joiner's copy is neither replaced nor cleared.
            if (HasUnsupportedNestedSecondaryForCampaignWgo(wgo, isCurrent))
            {
                NoteWithheldNestedSecondary(
                    BuildWgoKey(false, wgo.unique_id, wgo.obj_id, wgo.custom_tag,
                        wgo.transform.position),
                    "container " + (wgo.obj_id ?? string.Empty));
                return false;
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        private bool TryCaptureInventoryBaselineCensus(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            Func<bool> isCurrent,
            out InventoryBaselineCensus census)
        {
            census = null;
            lastBaselineCensusRefusal = null;
            if (snapshot == null || lease == null || isCurrent == null || !isCurrent() ||
                !snapshot.IsFull || snapshot.HasToolbar || !snapshot.HasDrops ||
                !InventorySnapshotV2ReceiveFlow.TryValidateUniqueTargets(snapshot))
                return RefuseBaselineCensus("the offer is not a full host image, or the session changed");

            var proof = new SnapshotCaptureProof
            {
                CaptureStarted = true,
                LocalSteamId = lease.Session.LocalActorSteamId
            };
            List<WgoCheapFingerprint> capturedWgos;
            List<InventoryDropEntry> capturedDrops;
            try
            {
                capturedWgos = CaptureCheapWgoFingerprints(isCurrent, proof);
                capturedDrops = CaptureDrops(isCurrent, proof);
            }
            catch (Exception ex)
            {
                return RefuseBaselineCensus("reading this game's containers failed (" + ex.GetType().Name + ")");
            }
            if (!isCurrent() || !IsSnapshotCaptureProofCurrentForPhase(proof))
                return RefuseBaselineCensus("the world changed while its containers were read");

            var eligible = new Dictionary<string, WorldGameObject>(StringComparer.Ordinal);
            for (int i = 0; i < capturedWgos.Count; i++)
            {
                if (!isCurrent()) return RefuseBaselineCensus("the session changed");
                WgoCheapFingerprint captured = capturedWgos[i];
                if (!IsReceiverBaselineEligibleWgo(captured.Wgo, isCurrent))
                    continue;
                if (string.IsNullOrEmpty(captured.Key) || captured.Wgo == null ||
                    eligible.ContainsKey(captured.Key))
                    return RefuseBaselineCensus("two containers here share the key '" +
                        (captured.Key ?? string.Empty) + "'");
                eligible.Add(captured.Key, captured.Wgo);
            }

            var offeredKeys = new HashSet<string>(StringComparer.Ordinal);
            var targetRows = new Dictionary<string, WorldGameObject>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                if (!isCurrent()) return RefuseBaselineCensus("the session changed");
                InventoryWgoEntry entry = snapshot.WgoEntries[i];
                if (entry == null || entry.IsLocalPlayerInventory ||
                    !offeredKeys.Add(entry.Key))
                    return RefuseBaselineCensus("the offer has an empty, personal or repeated container row");
                // The scan above sees only objects in active chunks, and each
                // game keeps different chunks active (the host keeps them
                // around every player), so the two lists never matched when
                // the players stood apart (live 12-04: 22 offered, 10 here).
                // An offered container outside this game's active list must
                // still exist here, found by its exact native id.
                bool activeHere = eligible.TryGetValue(entry.Key, out WorldGameObject capturedTarget);
                if (!activeHere && entry.UniqueId <= 0L)
                    return RefuseBaselineCensus("offered container " + DescribeCensusRow(entry) +
                        " is not active here and has no exact id to find it by");
                WorldGameObject resolved = ResolveWgo(entry, isCurrent);
                if (resolved == null)
                    return RefuseBaselineCensus("offered container " + DescribeCensusRow(entry) +
                        " is not in this game's world");
                if ((activeHere && !ReferenceEquals(resolved, capturedTarget)) ||
                    !IsAuthorizedReceivedCampaignInventoryTarget(entry, resolved) ||
                    !IsReceiverBaselineEligibleWgo(resolved, isCurrent) ||
                    !isCurrent())
                    return RefuseBaselineCensus("offered container " + DescribeCensusRow(entry) +
                        " resolves to a different or no longer eligible object here");
                targetRows.Add(entry.Key, resolved);
            }
            // A container active here that the offer leaves out is outside it,
            // exactly as every container in a chunk the host had switched off:
            // nothing in the baseline writes or clears it.
            int notOfferedHere = 0;
            foreach (string key in eligible.Keys)
                if (!offeredKeys.Contains(key)) notOfferedHere++;

            var offeredDrops = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.Drops.Count; i++)
            {
                InventoryDropEntry entry = snapshot.Drops[i];
                if (entry == null || !CombatSync.IsValidDropNetId(entry.NetId) ||
                    !offeredDrops.Add(entry.NetId) ||
                    CombatSync.Instance?.IsCollectedDropNetId(entry.NetId) == true)
                    return RefuseBaselineCensus("offered floor drop '" + (entry?.NetId ?? string.Empty) +
                        "' is invalid, repeated or already picked up here");
            }

            var dropTargets = new Dictionary<string, DropResGameObject>(StringComparer.Ordinal);
            var dropRegistrationTokens = new Dictionary<string, object>(StringComparer.Ordinal);
            CombatSync combatSync = CombatSync.Instance;
            SnapshotDropCapturePin[] dropPins = proof.DropRows;
            if (dropPins == null) return RefuseBaselineCensus("this game's floor drops were not read");
            for (int i = 0; i < dropPins.Length; i++)
            {
                if (!isCurrent()) return RefuseBaselineCensus("the session changed");
                SnapshotDropCapturePin pin = dropPins[i];
                if (pin == null || pin.Target == null || pin.IsCollected ||
                    pin.Resource == null || pin.Resource.IsEmpty())
                    continue;
                // P1-02: a drop withheld from synchronization (see CaptureDrops)
                // is never offered and gets no id; the joiner keeps its own copy
                // untouched and does not count it.
                if (NativeItemStateBoundary.HasNestedSecondary(pin.Resource, false))
                    continue;
                if (!pin.NetIdCaptured || string.IsNullOrEmpty(pin.NetId) ||
                    dropTargets.ContainsKey(pin.NetId))
                    return RefuseBaselineCensus("a floor drop here (" + (pin.Resource?.id ?? string.Empty) +
                        ") has no id or a repeated one");
                if (offeredDrops.Contains(pin.NetId))
                {
                    if (ReferenceEquals(pin.Transform, null) || combatSync == null ||
                        !combatSync.TryGetSnapshotDropRegistration(
                            pin.NetId, out DropResGameObject registered,
                            out object registrationToken) ||
                        !ReferenceEquals(registered, pin.Target) ||
                        registrationToken == null)
                        return RefuseBaselineCensus("offered floor drop '" + pin.NetId +
                            "' is not registered to the same object here");
                    dropTargets.Add(pin.NetId, pin.Target);
                    dropRegistrationTokens.Add(pin.NetId, registrationToken);
                    continue;
                }
                // Full replacement may remove a known stale host drop or an
                // exact client-origin drop previously installed from the
                // authenticated host. A currently registered but unaccepted
                // client-local drop remains in custody and blocks clearing.
                if (!CanRemoveOmittedBaselineDrop(pin, lease))
                    return RefuseBaselineCensus("floor drop '" + pin.NetId + "' (" +
                        (pin.Resource?.id ?? string.Empty) +
                        ") is not in the offer and cannot be removed here");
            }

            proof.CaptureComplete = true;
            if (!IsSnapshotCaptureProofCurrentForPhase(proof))
                return RefuseBaselineCensus("the world changed while its containers were read");

            census = new InventoryBaselineCensus
            {
                Proof = proof,
                WgoTargets = targetRows,
                DropTargets = dropTargets,
                DropRegistrationTokens = dropRegistrationTokens,
                Drops = capturedDrops,
                CurrentProof = proof,
                NotOfferedHere = notOfferedHere
            };
            return isCurrent() && IsSnapshotCaptureProofCurrentForPhase(proof)
                ? true
                : RefuseBaselineCensus("the world changed while its containers were read");
        }

        // Why the last census refused, for the joining player's log. Read only
        // when a baseline is put off; never part of any decision.
        private string lastBaselineCensusRefusal;

        private bool RefuseBaselineCensus(string reason)
        {
            lastBaselineCensusRefusal = reason;
            return false;
        }

        private static string DescribeCensusRow(InventoryWgoEntry entry)
        {
            if (entry == null) return "<none>";
            return "'" + (entry.Key ?? string.Empty) + "' (" + (entry.ObjId ?? string.Empty) + ")";
        }

        private bool IsInventoryBaselineCensusStillCompatible(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            InventoryBaselineCensus prior,
            Func<bool> isStillReady)
        {
            if (prior == null || !IsSnapshotCaptureProofCurrentForPhase(prior.Proof) ||
                isStillReady == null || !isStillReady() ||
                !TryCaptureInventoryBaselineCensus(
                    snapshot, lease,
                    () => IsSnapshotReceiveLeasePassiveCurrent(lease),
                    out InventoryBaselineCensus current) ||
                !SameTargetReferences(prior.WgoTargets, current.WgoTargets) ||
                !SameDropReferences(prior.DropTargets, current.DropTargets) ||
                !SameRegistrationTokens(
                    prior.DropRegistrationTokens, current.DropRegistrationTokens))
                return false;
            return IsSnapshotReceiveLeasePassiveCurrent(lease);
        }

        private bool IsInventoryBaselineProjectionCurrent(
            InventorySnapshot snapshot,
            PreparedSnapshotItems prepared,
            SnapshotReceiveLease lease,
            InventoryBaselineCensus prior,
            Func<bool> isStillReady)
        {
            if (snapshot == null || prepared == null || prior == null ||
                isStillReady == null)
                return RefuseBaselinePostApply("the install left nothing to read back");
            if (!InventoryBaselineNativeContentPins.TryCapture(
                    prior, lease, out InventoryBaselineNativeContentPins contentPins))
                return RefuseBaselinePostApply("the installed containers could not be pinned for read-back");

            bool IsReadbackCurrent() =>
                IsSnapshotReceiveLeasePassiveCurrent(lease) && contentPins.IsCurrent();

            if (!IsReadbackCurrent() || !isStillReady() || !IsReadbackCurrent())
                return RefuseBaselinePostApply("the session or a pinned container changed before read-back");
            if (!TryCaptureInventoryBaselineCensus(
                    snapshot, lease,
                    IsReadbackCurrent,
                    out InventoryBaselineCensus actual))
                return RefuseBaselinePostApply("read-back census: " +
                    (lastBaselineCensusRefusal ?? "no reason was recorded"));
            if (!SameTargetReferences(prior.WgoTargets, actual.WgoTargets))
                return RefuseBaselinePostApply("the containers found after the install are not the ones found before it");
            if (!SameDropReferences(prior.DropTargets, actual.DropTargets))
                return RefuseBaselinePostApply("the drops found after the install are not the ones found before it (before " +
                    (prior.DropTargets?.Count ?? 0) + ", after " + (actual.DropTargets?.Count ?? 0) + ")");
            if (!SameRegistrationTokens(
                    prior.DropRegistrationTokens, actual.DropRegistrationTokens))
                return RefuseBaselinePostApply("a drop's name registration changed during the install");

            if (actual.DropTargets.Count != snapshot.Drops.Count)
                return RefuseBaselinePostApply("the host offered " + snapshot.Drops.Count +
                    " drop(s) but " + actual.DropTargets.Count + " lie here after the install");
            if (!AreExactBaselineDropsEqual(snapshot.Drops, actual.Drops))
                return RefuseBaselinePostApply(DescribeBaselineDropMismatch(snapshot.Drops, actual.Drops));

            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                InventoryWgoEntry entry = snapshot.WgoEntries[i];
                if (entry == null || !prepared.Wgo.TryGetValue(
                        entry, out PreparedWgoInventory installed))
                    return RefuseBaselinePostApply("container " + DescribeCensusRow(entry) + " was not prepared");
                if (!actual.WgoTargets.TryGetValue(entry.Key, out WorldGameObject target) ||
                    !ReferenceEquals(target, installed.Target) ||
                    !ReferenceEquals(target?.data, installed.Item))
                    return RefuseBaselinePostApply("container " + DescribeCensusRow(entry) +
                        " is not the object or item the install wrote");
                Item data = target.data;
                string itemJson = SerializeCampaignChestAwareWgoRoot(
                    target, data, false, IsReadbackCurrent);
                List<string> secondary = SerializeCampaignChestAwareWgoSecondary(
                    target, data?.secondary_inventory, false,
                    IsReadbackCurrent);
                if (!string.Equals(itemJson, entry.ItemJson, StringComparison.Ordinal))
                    return RefuseBaselinePostApply("container " + DescribeCensusRow(entry) +
                        " reads back differently: " + DescribeFirstDifference(entry.ItemJson, itemJson));
                if (secondary.Count != entry.SecondaryItemJsons.Count)
                    return RefuseBaselinePostApply("container " + DescribeCensusRow(entry) +
                        " has " + secondary.Count + " secondary row(s), the host offered " +
                        entry.SecondaryItemJsons.Count);
                if (!IsReadbackCurrent())
                    return RefuseBaselinePostApply("container " + DescribeCensusRow(entry) +
                        " changed while it was read back");
                for (int j = 0; j < secondary.Count; j++)
                    if (!string.Equals(secondary[j], entry.SecondaryItemJsons[j],
                            StringComparison.Ordinal))
                        return RefuseBaselinePostApply("container " + DescribeCensusRow(entry) +
                            " secondary row " + j + " reads back differently: " +
                            DescribeFirstDifference(entry.SecondaryItemJsons[j], secondary[j]));
            }

            prior.CurrentProof = actual.Proof;
            prior.NativeContentPins = contentPins;
            if (!IsReadbackCurrent())
                return RefuseBaselinePostApply("a pinned container changed after read-back");
            if (!IsSnapshotCaptureProofCurrentForPhase(actual.Proof))
                return RefuseBaselinePostApply("the world changed after read-back");
            return true;
        }

        // Why the last post-apply check of a host inventory baseline refused,
        // for the joining player's log. Read only when a baseline is put off;
        // never part of any decision. A null reason keeps the one already set.
        private string lastBaselinePostApplyRefusal;

        private bool RefuseBaselinePostApply(string reason)
        {
            if (reason != null || lastBaselinePostApplyRefusal == null)
                lastBaselinePostApplyRefusal = reason ?? "no reason was recorded";
            return false;
        }

        private static string DescribeBaselineDropMismatch(
            List<InventoryDropEntry> expected,
            List<InventoryDropEntry> actual)
        {
            if (expected == null || actual == null)
                return "a drop list is missing";
            if (expected.Count != actual.Count)
                return "the host offered " + expected.Count + " drop(s) but " + actual.Count + " read back";
            var actualByNetId = new Dictionary<string, InventoryDropEntry>(StringComparer.Ordinal);
            for (int i = 0; i < actual.Count; i++)
            {
                InventoryDropEntry row = actual[i];
                if (row == null || string.IsNullOrEmpty(row.NetId))
                    return "a drop here has no name after the install";
                if (actualByNetId.ContainsKey(row.NetId))
                    return "two drops here carry the name '" + row.NetId + "'";
                actualByNetId.Add(row.NetId, row);
            }
            for (int i = 0; i < expected.Count; i++)
            {
                InventoryDropEntry offered = expected[i];
                if (offered == null)
                    return "the host offered an empty drop row";
                if (!actualByNetId.TryGetValue(offered.NetId ?? string.Empty,
                        out InventoryDropEntry readback))
                    return "no drop here carries the host's name '" + (offered.NetId ?? string.Empty) +
                        "' (names here: " + string.Join(", ", new List<string>(actualByNetId.Keys).ToArray()) + ")";
                if (!string.Equals(offered.ItemJson, readback.ItemJson, StringComparison.Ordinal))
                    return "drop '" + offered.NetId + "' item reads back differently: " +
                        DescribeFirstDifference(offered.ItemJson, readback.ItemJson);
                if (!string.Equals(offered.ZoneId, readback.ZoneId, StringComparison.Ordinal))
                    return "drop '" + offered.NetId + "' zone is '" + (readback.ZoneId ?? string.Empty) +
                        "', the host offered '" + (offered.ZoneId ?? string.Empty) + "'";
                if (!SameFloatBits(offered.Position.X, readback.Position.X) ||
                    !SameFloatBits(offered.Position.Y, readback.Position.Y) ||
                    !SameFloatBits(offered.Position.Z, readback.Position.Z))
                    return "drop '" + offered.NetId + "' lies at (" +
                        readback.Position.X.ToString("R", CultureInfo.InvariantCulture) + ", " +
                        readback.Position.Y.ToString("R", CultureInfo.InvariantCulture) + ", " +
                        readback.Position.Z.ToString("R", CultureInfo.InvariantCulture) + "), the host offered (" +
                        offered.Position.X.ToString("R", CultureInfo.InvariantCulture) + ", " +
                        offered.Position.Y.ToString("R", CultureInfo.InvariantCulture) + ", " +
                        offered.Position.Z.ToString("R", CultureInfo.InvariantCulture) + ")";
            }
            return "the drops differ in a way this report does not name";
        }

        // Where two documents first differ, with a short window of each, for a log line.
        private static string DescribeFirstDifference(string offered, string here)
        {
            offered = offered ?? string.Empty;
            here = here ?? string.Empty;
            int length = Math.Min(offered.Length, here.Length);
            int at = 0;
            while (at < length && offered[at] == here[at]) at++;
            int from = Math.Max(0, at - 40);
            return "at " + at + " of " + offered.Length + "/" + here.Length +
                ", host '" + TextWindow(offered, from, 100) + "', here '" + TextWindow(here, from, 100) + "'";
        }

        private static string TextWindow(string text, int from, int count)
        {
            if (from >= text.Length) return string.Empty;
            return text.Substring(from, Math.Min(count, text.Length - from));
        }

        private static bool SameTargetReferences(
            Dictionary<string, WorldGameObject> left,
            Dictionary<string, WorldGameObject> right)
        {
            if (left == null || right == null || left.Count != right.Count)
                return false;
            foreach (KeyValuePair<string, WorldGameObject> pair in left)
                if (!right.TryGetValue(pair.Key, out WorldGameObject target) ||
                    !ReferenceEquals(pair.Value, target))
                    return false;
            return true;
        }

        private static bool SameDropReferences(
            Dictionary<string, DropResGameObject> left,
            Dictionary<string, DropResGameObject> right)
        {
            if (left == null || right == null || left.Count != right.Count)
                return false;
            foreach (KeyValuePair<string, DropResGameObject> pair in left)
                if (!right.TryGetValue(pair.Key, out DropResGameObject target) ||
                    !ReferenceEquals(pair.Value, target))
                    return false;
            return true;
        }

        private static bool SameRegistrationTokens(
            Dictionary<string, object> left,
            Dictionary<string, object> right)
        {
            if (left == null || right == null || left.Count != right.Count)
                return false;
            foreach (KeyValuePair<string, object> pair in left)
                if (!right.TryGetValue(pair.Key, out object token) ||
                    !ReferenceEquals(pair.Value, token))
                    return false;
            return true;
        }

        private static bool AreExactBaselineDropsEqual(
            List<InventoryDropEntry> expected,
            List<InventoryDropEntry> actual)
        {
            if (expected == null || actual == null || expected.Count != actual.Count)
                return false;
            var actualByNetId = new Dictionary<string, InventoryDropEntry>(StringComparer.Ordinal);
            for (int i = 0; i < actual.Count; i++)
            {
                InventoryDropEntry row = actual[i];
                if (row == null || string.IsNullOrEmpty(row.NetId) ||
                    actualByNetId.ContainsKey(row.NetId))
                    return false;
                actualByNetId.Add(row.NetId, row);
            }
            for (int i = 0; i < expected.Count; i++)
            {
                InventoryDropEntry offered = expected[i];
                if (offered == null ||
                    !actualByNetId.TryGetValue(offered.NetId ?? string.Empty,
                        out InventoryDropEntry readback) ||
                    !string.Equals(offered.ItemJson, readback.ItemJson,
                        StringComparison.Ordinal) ||
                    !string.Equals(offered.ZoneId, readback.ZoneId,
                        StringComparison.Ordinal) ||
                    !SameFloatBits(offered.Position.X, readback.Position.X) ||
                    !SameFloatBits(offered.Position.Y, readback.Position.Y) ||
                    !SameFloatBits(offered.Position.Z, readback.Position.Z))
                    return false;
            }
            return true;
        }

    }
}
