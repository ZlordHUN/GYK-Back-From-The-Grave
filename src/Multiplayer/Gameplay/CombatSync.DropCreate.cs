using System;
using System.Collections.Generic;
using System.IO;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        // Kept in a narrow partial so this production handler can be exercised
        // directly by the source-linked drop identity runtime tests.

        // Bounds for the drop create strings. The net id bound is the limit
        // IsValidDropNetId applies, and the JSON bound is MaxDropItemJsonLength
        // in CombatSync.cs. The receive-boundary source contracts pin both pairs
        // equal.
        private const int MaxDropCreateNetIdChars = 32;
        private const int MaxDropCreateItemJsonChars = 262144;

        // Reads the drop create fields after the sequence. The net id is always
        // written and may be empty; the item JSON is always written and never
        // empty, because the sender refuses to send without it. A frame that
        // stops early, names a string past its bound, has an empty JSON or has
        // bytes left over returns false before anything is recorded or changed.
        private static bool TryReadDropCreateFrame(
            BinaryReader reader, out string itemId, out int value, out float x, out float y,
            out float z, out string zoneId, out string netId, out string itemJson)
        {
            itemId = null;
            value = 0;
            x = 0f;
            y = 0f;
            z = 0f;
            zoneId = null;
            netId = null;
            itemJson = null;
            try
            {
                reader.ReadUInt32();
                itemId = BoundedBinaryReads.ReadString(reader);
                value = reader.ReadInt32();
                x = reader.ReadSingle();
                y = reader.ReadSingle();
                z = reader.ReadSingle();
                zoneId = BoundedBinaryReads.ReadString(reader);
                if (!BoundedBinaryReads.TryReadString(reader, MaxDropCreateNetIdChars, out netId) ||
                    !BoundedBinaryReads.TryReadString(reader, MaxDropCreateItemJsonChars, out itemJson) ||
                    string.IsNullOrEmpty(itemJson))
                    return false;
                return reader.BaseStream.Position == reader.BaseStream.Length;
            }
            catch (IOException)
            {
                return false;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        // The host's claim book learns here, once, of each new world drop a member created, so it can reserve one that
        // belongs to somebody (a traded item that did not fit its receiver; see CombatSync.DropClaims.cs). Implemented
        // where the claim book is compiled; nothing runs where it is not.
        partial void OnWorldDropRegistered(ulong creator, string netId, string itemId, int value);

        private void HandleDropCreate(BinaryReader reader, CSteamID senderID)
        {
            // The whole frame is read and checked before CheckSequence records
            // its sequence, so a malformed frame changes nothing. CheckSequence
            // then reads the sequence again from the same position.
            if (!reader.BaseStream.CanSeek) return;
            long start = reader.BaseStream.Position;
            bool wellFormed = TryReadDropCreateFrame(reader, out string itemId, out int value,
                out float x, out float y, out float z, out string zoneId, out string netId,
                out string itemJson);
            reader.BaseStream.Position = start;
            if (!wellFormed || !CheckSequence(reader, senderID)) return;

            // A transport callback can outlive the component instance that
            // received it. Pin that exact enabled owner and operation context
            // before reading retained identity maps or calling game code.
            if (!IsSyncEnabled || !ReferenceEquals(CombatSync.Instance, this) ||
                !EnsureDropIdentityLifetimeCurrent()) return;
            DropIdentityLifetimeState<DropResGameObject> lifetime = dropIdentityLifetime;
            object lease = dropIdentityLease;
            if (lifetime == null || lease == null ||
                !TryCaptureDropIdentityScope(out DropIdentityLifetimeScope operationScope) ||
                !lifetime.IsCurrentScope(operationScope) ||
                !IsDropIdentityOperationCurrent(lifetime, lease, operationScope))
                return;

            // The membership this frame was admitted under: the claim book's
            // token for the sender's account. Its release replaces the token
            // (a departure, or a departure and readmission of the same
            // account), so work this frame defers past a callback registers
            // nothing for a later membership of that account.
            object senderAdmission = GetDropClaimRequesterLifetime(senderID.m_SteamID);
            if (senderAdmission == null) return;

            // This frame's work is current only in the operation it was
            // admitted in and for the membership that sent it.
            bool FrameCurrent() =>
                IsCapturedDropIdentityOperationCurrent(lifetime, lease, operationScope) &&
                IsDropClaimRequesterLifetimeCurrent(senderID.m_SteamID, senderAdmission);

            // Provenance is captured only for the current authenticated host.
            // The drop event itself retains existing peer behavior; the proof
            // only permits later baseline omission of this exact registration.
            AuthenticatedHostDropCreateProof hostProof =
                TryCaptureAuthenticatedHostDropCreateProof(senderID);
            if (!FrameCurrent()) return;

            if (!WgoFieldUpdatePolicy.IsFiniteValue(x) ||
                !WgoFieldUpdatePolicy.IsFiniteValue(y) ||
                !WgoFieldUpdatePolicy.IsFiniteValue(z))
                return;
            if (string.IsNullOrEmpty(itemId)) return;
            bool hasNetId = !string.IsNullOrEmpty(netId);
            if (hasNetId && (!IsValidDropNetId(netId) ||
                removedDropNetIds.Contains(netId) ||
                (dropIdentityLifetime?.HasSeenNetId(netId) == true &&
                 !dropsByNetId.ContainsKey(netId))))
                return;

            // Who produced the drop, and may it enter this world: its id must
            // name the sender as its producer, and an id this game already
            // knows is never created over. A refusal changes nothing and logs.
            DropCreateVerdict admission = DropCreateAdmission.Decide(
                hasNetId,
                netId,
                senderID.m_SteamID,
                hostProof != null,
                hasNetId && dropsByNetId.ContainsKey(netId));
            if (!DropCreateAdmission.Applies(admission))
            {
                LogDropCreateRefusal(senderID, admission, itemId, netId);
                return;
            }

            if (!TryDeserializeDropItem(
                    itemJson,
                    itemId,
                    value,
                    out Item item))
            {
                return;
            }
            if (!FrameCurrent()) return;
            if (item.is_tech_point)
            {
                // Technology-point drops are personal action rewards. Current
                // senders never broadcast them; reject legacy or malformed
                // packets instead of changing this player's balance.
                CoopMod.Logger.LogDebug(
                    $"{LogPrefix} Ignored remote personal technology-point drop: " +
                    $"item='{itemId}', value={value}, sender={senderID}");
                return;
            }
            // The native call is predicted from this machine's own state before
            // it is made (NativeDropTransformPolicy): an ordinary item lands as
            // announced, a dark-curse organ lands as its replacement when this
            // player has the flag, and a drop the call would destroy, run a
            // script on, split into several drops or swap for a worker is
            // refused here (a worker-bound drop until worker custody exists).
            // The game's item_replace field is never null, so only its values
            // decide anything.
            if (!DropItemClaimPolicy.TryAdmitForWorld(
                    item, out string landedId, out string worldRefusal))
            {
                LogDropItemClaimRefusal(senderID, itemId, worldRefusal);
                return;
            }
            // The producer named by the net id must hand on the item it
            // announced: the worker identities of the decoded native tree must
            // equal the worker identities of the received document before
            // anything is spawned. The claim read is callback-free; a mismatch
            // mutates nothing and leaves the sender's own drop where it is.
            if (!DropItemClaimPolicy.TryMatch(itemJson, item, out string claimRefusal))
            {
                LogDropItemClaimRefusal(senderID, itemId, claimRefusal);
                return;
            }
            if (!FrameCurrent()) return;

            var pos = new Vector3(x, y, z);
            if (dropsByNetId.TryGetValue(netId, out DropResGameObject tracked))
            {
                // Only the authenticated host's repeat gets here; the admission
                // above refused everyone else's. A known drop keeps the item
                // and the zone it has: the repeat only confirms that the host
                // knows the drop, which is what its baseline omission needs.
                // A known but unusable binding is stale. Never replace its
                // native target or redirect it through approximate matching.
                if (!IsUsableDrop(tracked)) return;
                if (!FrameCurrent()) return;
                if (!TryRegisterDropOnLifetime(
                        netId, tracked, lifetime, lease, operationScope) ||
                    !FrameCurrent())
                    return;
                if (hostProof != null)
                {
                    RecordAuthenticatedHostDropCreate(hostProof, netId, tracked);
                }
                return;
            }

            // A new explicit identity is materialized under that exact
            // identity. There is no approximate position matching on a create:
            // a frame without a network id was refused above.
            if (!FrameCurrent()) return;

            if (!DropItemClaimPolicy.TryCaptureDropTopology(item,
                    out DropItemClaimPolicy.DropTopologySnapshot admittedTopology,
                    out string topologyRefusal))
            {
                LogDropItemClaimRefusal(senderID, itemId, topologyRefusal);
                return;
            }
            // What the native call must leave in the world. An unchanged landing
            // is verified against the whole announced tree; a replaced landing
            // is the one childless node the game builds from the replacement id
            // and the value, with no worker.
            bool landsReplaced = !string.Equals(landedId, item.id, StringComparison.Ordinal);
            DropItemClaimPolicy.DropTopologySnapshot expectedLanding = landsReplaced
                ? DropItemClaimPolicy.ReplacementLanding(landedId, item.value)
                : admittedTopology;

            UnityEngine.Transform capturedWorldRoot =
                operationScope.WorldRoot as UnityEngine.Transform;
            if (capturedWorldRoot == null)
                return;

            IsApplyingRemoteDrop = true;
            try
            {
                // Recheck Unity's overloaded null semantics at the last point
                // before the native call. Never substitute a newly-read root.
                if (!FrameCurrent() ||
                    capturedWorldRoot == null)
                    return;
                // force_stacked_drop makes the native call create one drop of
                // the whole value (the policy refused a value above the stack
                // size), so the returned drop is the one the net id names. Without
                // it a stack of two to five units of a size-one item would be
                // spawned unit by unit and the call would return nothing.
                // IgnoreDirection is the game's own way to put a drop at one
                // exact point (it restores a saved drop with it): the copy is
                // neither scattered off that point nor kicked. A None landing
                // would scatter and slide the replica, and its movement sweep
                // would then announce that landing as a move of the drop.
                DropResGameObject created = DropResGameObject.Drop(
                    pos, item, capturedWorldRoot, Direction.IgnoreDirection,
                    force_stacked_drop: true);
                if (created != null)
                {
                    if (!FrameCurrent()) return;
                    // The native call may still have copied or substituted the
                    // item. Never register a result whose id, count or worker
                    // claim differs from what the prediction said it would leave:
                    // the net id would otherwise name an item the sender never
                    // produced. A mismatched native drop is left in the world
                    // unregistered (destroying it is not proven safe against
                    // world/zone side effects); it can never be collected under
                    // this id.
                    if (!DropItemClaimPolicy.IsCreatedDropVerified(
                            expectedLanding, created.res, out string createdRefusal))
                    {
                        LogDropItemClaimRefusal(senderID, itemId, createdRefusal);
                        return;
                    }
                    // The replica lies exactly where the frame put it before its
                    // registration records that point as the baseline the
                    // movement sweep compares from. The native call is asked to
                    // keep the point above; this also covers a copy something
                    // moved inside that call, before its baseline is taken.
                    var replicaTransform = created.transform;
                    if (!FrameCurrent() || replicaTransform == null) return;
                    replicaTransform.position = pos;
                    if (!FrameCurrent()) return;
                    if (landsReplaced)
                        NoteReplacedDropLanding(senderID, itemId, landedId);
                    created.zone_id = zoneId ?? string.Empty;
                    bool registered = string.IsNullOrEmpty(netId) ||
                        TryRegisterDropOnLifetime(
                            netId, created, lifetime, lease, operationScope);
                    if (registered && hostProof != null &&
                        FrameCurrent())
                        RecordAuthenticatedHostDropCreate(hostProof, netId, created);
                    // The drop is registered under its net id: the host decides here, before any claim on it is
                    // judged, whether it is reserved. The landed item is what lies on the ground. A drop this machine's
                    // flag turned into another item (a dark-curse organ becoming its twin) is not reported: its creator
                    // names the announced item in a claim, which this machine's copy would never match, so a reservation
                    // would keep it from everybody (the creator included) until the creator left.
                    if (registered && hasNetId && hostProof == null &&
                        string.Equals(created.res.id, itemId, StringComparison.Ordinal) &&
                        FrameCurrent())
                        OnWorldDropRegistered(
                            senderID.m_SteamID, netId, created.res.id, created.res.value);
                }
            }
            finally
            {
                IsApplyingRemoteDrop = false;
            }
        }

        // A refused create logs at most this many lines while sync is on, so a
        // peer sending them cannot turn the refusals into a log flood.
        private const int MaxRefusedDropCreateWarnings = 16;
        private const int MaxRefusedDropItemClaimWarnings = 16;
        // A repeated create of a known drop is ordinary, but it is still a
        // peer-controlled stream: bound its quiet line like every other refusal.
        private const int MaxKnownDropCreateLogs = 16;
        // A drop that lands as its replacement (the dark-curse organs, for a
        // player with the flag) is ordinary, but its count and lines are bounded
        // like every other peer-driven stream.
        private const int MaxReplacedDropLandingLogs = 16;
        private int refusedDropCreateWarnings;
        private int refusedDropItemClaimWarnings;
        private int knownDropCreateLogs;
        private int replacedDropLandingLogs;
        private int replacedDropLandings;

        // Peer-supplied item JSON is a pre-claim path: bound its refusals like
        // the admission refusals so a malformed stream cannot flood the log.
        private const int MaxDropItemStateWarnings = 16;
        private static int dropItemStateWarnings;

        private static void LogDropItemStateRefusal(string reason)
        {
            if (dropItemStateWarnings >= MaxDropItemStateWarnings) return;
            dropItemStateWarnings++;
            CoopMod.Logger.LogWarning("[CombatSync] " + reason);
        }

        private void ResetDropCreateAdmissionWarnings()
        {
            refusedDropCreateWarnings = 0;
            refusedDropItemClaimWarnings = 0;
            knownDropCreateLogs = 0;
            replacedDropLandingLogs = 0;
            replacedDropLandings = 0;
            dropItemStateWarnings = 0;
        }

        /// <summary>How many remote drops landed as their replacement since sync was last enabled.</summary>
        internal int ReplacedDropLandingCount => replacedDropLandings;

        // The native call replaced the announced item the one way the game
        // does, and the result matched that prediction. The drop lands as its
        // replacement under the sender's net id: counted, and logged within a
        // bounded budget with fixed ids only.
        private void NoteReplacedDropLanding(
            CSteamID sender, string announcedId, string landedId)
        {
            replacedDropLandings++;
            if (replacedDropLandingLogs >= MaxReplacedDropLandingLogs) return;
            replacedDropLandingLogs++;
            CoopMod.Logger.LogDebug(
                $"{LogPrefix} A drop from {sender} landed as its native replacement " +
                $"(announced='{announcedId}', landed='{landedId}')");
        }

        // A claim mismatch is logged with a bounded budget and a fixed refusal
        // reason, so a peer cannot turn it into a log flood or choose the line
        // the receiver writes.
        private void LogDropItemClaimRefusal(
            CSteamID sender, string itemId, string reason)
        {
            if (refusedDropItemClaimWarnings >= MaxRefusedDropItemClaimWarnings)
                return;
            refusedDropItemClaimWarnings++;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Refused DropCreate from {sender}: {reason} " +
                $"(item='{itemId}')");
        }

        private void LogDropCreateRefusal(
            CSteamID sender, DropCreateVerdict verdict, string itemId, string netId)
        {
            // The producer repeating the create of its own drop is ordinary: a
            // claim retry announces a save-loaded drop again once its first
            // announcement is old. Only the producer can get here (a frame
            // that names anyone else's id is refused as foreign first), so it
            // is not counted against the warning budget.
            if (verdict == DropCreateVerdict.RefuseKnownDrop)
            {
                if (knownDropCreateLogs >= MaxKnownDropCreateLogs) return;
                knownDropCreateLogs++;
                CoopMod.Logger.LogDebug(
                    $"{LogPrefix} Ignored a repeated DropCreate from {sender}: " +
                    "the drop id already names a drop here and a create never replaces one " +
                    $"(net_id='{netId}', item='{itemId}')");
                return;
            }
            if (refusedDropCreateWarnings >= MaxRefusedDropCreateWarnings)
                return;
            refusedDropCreateWarnings++;
            string reason = verdict == DropCreateVerdict.RefuseNoId
                ? "the frame names no canonical drop id, so no producer"
                : verdict == DropCreateVerdict.RefuseForeignId
                    ? "the drop id names another producer than the sender"
                    : "no admission";
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Refused DropCreate from {sender}: {reason} " +
                $"(net_id='{netId}', item='{itemId}')");
        }
    }

    /// <summary>What a receiver does with one drop-create frame (combat sub-type 2).</summary>
    internal enum DropCreateVerdict : byte
    {
        /// <summary>
        /// Refused whole: nothing is deserialized, spawned, registered or replaced.
        /// The zero value, so an unset verdict can never read as permission.
        /// </summary>
        Refuse = 0,

        /// <summary>A new drop under an id the sender produced: it is spawned and registered.</summary>
        Admit = 1,

        /// <summary>
        /// The authenticated host repeats the create of a drop this game already
        /// knows. Its content is not touched; the repeat only records that the
        /// host knows the drop.
        /// </summary>
        AdmitHostRepeat = 2,

        /// <summary>No canonical network id: the drop names no producer.</summary>
        RefuseNoId = 3,

        /// <summary>The id's owner is not the sender: the sender cannot produce that id.</summary>
        RefuseForeignId = 4,

        /// <summary>The id already names a drop here and the sender is not the host.</summary>
        RefuseKnownDrop = 5
    }

    /// <summary>
    /// Who may create a ground drop here with a create frame (combat sub-type 2).
    /// Net ids are <c>owner:serial</c> and every sender mints them only in its
    /// own name, so the id attributes the drop to the machine that produced it:
    /// a frame whose id names someone else, or no one, has no producer and is
    /// refused. A create never replaces a drop the receiver already knows, from
    /// a member or by a position match, which closes the overwrite of another
    /// player's drop by a frame that reuses its id.
    /// </summary>
    internal static class DropCreateAdmission
    {
        internal static DropCreateVerdict Decide(
            bool hasNetId,
            string netId,
            ulong senderSteamId,
            bool senderIsAuthenticatedHost,
            bool alreadyKnown)
        {
            if (!hasNetId || senderSteamId == 0UL ||
                !TryGetNetIdOwner(netId, out ulong owner))
                return DropCreateVerdict.RefuseNoId;
            if (owner != senderSteamId)
                return DropCreateVerdict.RefuseForeignId;
            if (alreadyKnown)
                return senderIsAuthenticatedHost
                    ? DropCreateVerdict.AdmitHostRepeat
                    : DropCreateVerdict.RefuseKnownDrop;
            return DropCreateVerdict.Admit;
        }

        /// <summary>
        /// True when the id is canonical and its owner is the sender: the one
        /// producer an id names. The floor create route applies it before it
        /// registers a drop, as the world create does through <see cref="Decide"/>.
        /// </summary>
        internal static bool NamesSender(string netId, ulong senderSteamId) =>
            senderSteamId != 0UL && TryGetNetIdOwner(netId, out ulong owner) &&
            owner == senderSteamId;

        /// <summary>A verdict that lets the frame go on to its item and its drop.</summary>
        internal static bool Applies(DropCreateVerdict verdict) =>
            verdict == DropCreateVerdict.Admit || verdict == DropCreateVerdict.AdmitHostRepeat;

        // The producer a canonical net id names: the account in front of the colon.
        internal static bool TryGetNetIdOwner(string netId, out ulong owner)
        {
            owner = 0UL;
            if (!CombatSync.IsValidDropNetId(netId))
                return false;
            return ulong.TryParse(
                netId.Substring(0, netId.IndexOf(':')),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out owner) && owner != 0UL;
        }
    }

    /// <summary>
    /// Producer/worker evidence for one drop-create item.
    /// <para>
    /// <see cref="TryAdmitForWorld"/> admits an item only when the native sink
    /// will keep it: <see cref="NativeDropTransformPolicy"/> predicts the native
    /// call on this machine (an unchanged landing, or the one replacement the
    /// game makes) and refuses what the call would destroy, run a script on,
    /// split into several drops or swap for a worker. A worker-bound drop stays
    /// refused until worker custody exists.
    /// </para>
    /// <para>
    /// <see cref="TryMatch"/> compares <b>worker identities only</b> between the
    /// received document and the decoded tree. It does not compare generation
    /// metadata values and does not compare the full claim counters: the
    /// document claim walk classifies roll fields and unclassified atoms that
    /// the native claim reader does not populate, so full-claim equality would
    /// refuse legitimate drops. Content beyond the worker set is not bound here;
    /// this is not worker custody, a campaign-head binding or a producer
    /// receipt.
    /// </para>
    /// <para>
    /// <see cref="IsCreatedDropVerified"/> gates registration of the native
    /// result on the id, count and worker set the prediction said the call would
    /// leave. It cannot roll back a native substitution (the spawn already
    /// happened), so the known substitution forms are refused before the call
    /// and the one admitted replacement is predicted and verified.
    /// </para>
    /// </summary>
    internal static class DropItemClaimPolicy
    {
        /// <summary>
        /// Immutable bounded view of the announced item's fields which the native
        /// Drop wrapper may alter in place. Its children preserve list order and
        /// null slots; a null list and an empty list have the same topology.
        /// </summary>
        internal sealed class DropTopologySnapshot
        {
            internal readonly string Id;
            internal readonly int Value;
            internal readonly long WorkerUniqueId;
            private readonly DropTopologySnapshot[] Inventory;
            private readonly DropTopologySnapshot[] SecondaryInventory;

            internal DropTopologySnapshot(string id, int value, long workerUniqueId,
                DropTopologySnapshot[] inventory,
                DropTopologySnapshot[] secondaryInventory)
            {
                Id = id;
                Value = value;
                WorkerUniqueId = workerUniqueId;
                Inventory = inventory;
                SecondaryInventory = secondaryInventory;
            }

            internal int InventoryCount => Inventory?.Length ?? 0;
            internal int SecondaryInventoryCount => SecondaryInventory?.Length ?? 0;
            internal DropTopologySnapshot InventoryAt(int index) => Inventory[index];
            internal DropTopologySnapshot SecondaryInventoryAt(int index) =>
                SecondaryInventory[index];
        }

        /// <summary>
        /// Admission for the native drop sink. The item is admitted when the
        /// native call (<c>Drop</c> with <c>force_stacked_drop</c>) will create
        /// exactly one drop of it; <paramref name="landedId"/> is the id that
        /// drop will carry (the item's own id, or its replacement when this
        /// machine's player has the replacement flag). A worker-bound item, and
        /// an item the native call would destroy, run a script on or split, is
        /// refused before <c>Drop</c> with a fixed reason.
        /// </summary>
        internal static bool TryAdmitForWorld(
            Item item, out string landedId, out string refusal)
        {
            return NativeDropTransformPolicy.TryPredictPlainDrop(
                item, out landedId, out refusal);
        }

        /// <summary>
        /// Admission for a native drop made WITHOUT <c>force_stacked_drop</c> and
        /// verified against the announced item unchanged (the relayed floor drop,
        /// <c>TryCreateFloorDropLocally</c>). That call returns a drop only for a
        /// single unit, and it neither predicts nor verifies a replacement, so a
        /// stack and an item this machine's player would have replaced are
        /// refused here, with a fixed reason. Remove this overload when that
        /// caller moves to the overload above.
        /// </summary>
        internal static bool TryAdmitForWorld(Item item, out string refusal)
        {
            if (!TryAdmitForWorld(item, out string landedId, out refusal)) return false;
            if (!string.Equals(landedId, item.id, StringComparison.Ordinal))
            {
                refusal = "a replaced landing cannot be verified by this drop path";
                return false;
            }
            if (item.value > 1)
            {
                refusal = "a stack cannot be verified as one drop by this drop path";
                return false;
            }
            return true;
        }

        /// <summary>
        /// What the native call leaves in the world when it replaces the
        /// announced item: one node of the replacement id and the announced
        /// value, with no worker and no nested items (the game builds it with
        /// <c>new Item(replace_id, value)</c>).
        /// </summary>
        internal static DropTopologySnapshot ReplacementLanding(string landedId, int value) =>
            new DropTopologySnapshot(landedId, value, -1L,
                new DropTopologySnapshot[0], new DropTopologySnapshot[0]);

        /// <summary>
        /// Registration gate for the native result. Requires the same id and
        /// count, the same worker identity set and the same nested item
        /// topology as the announced item. Expressions and parameter bags are
        /// not compared; the admitted item's production expressions are not
        /// evaluated by this receiver.
        /// </summary>
        internal static bool IsCreatedDropVerified(
            Item admitted, Item created, out string refusal)
        {
            if (!TryCaptureDropTopology(admitted, out DropTopologySnapshot snapshot,
                    out refusal)) return false;
            return IsCreatedDropVerified(snapshot, created, out refusal);
        }

        internal static bool TryCaptureDropTopology(Item admitted,
            out DropTopologySnapshot snapshot, out string refusal)
        {
            snapshot = null;
            refusal = "the announced drop item's nested topology could not be captured safely";
            int nodes = 0;
            return TryCaptureDropTopology(admitted, 0, ref nodes,
                out snapshot, out refusal);
        }

        private static bool TryCaptureDropTopology(Item item, int depth,
            ref int nodes, out DropTopologySnapshot snapshot, out string refusal)
        {
            snapshot = null;
            refusal = "the announced drop item's nested topology exceeds its safe bounds";
            if (item == null)
            {
                refusal = string.Empty;
                return true;
            }
            if (depth > MaxVerifiedDropTopologyDepth ||
                ++nodes > MaxVerifiedDropTopologyNodes)
                return false;

            try
            {
                if (!TryCaptureDropChildren(item.inventory, depth, ref nodes,
                        out DropTopologySnapshot[] inventory, out refusal) ||
                    !TryCaptureDropChildren(item.secondary_inventory, depth, ref nodes,
                        out DropTopologySnapshot[] secondaryInventory, out refusal))
                    return false;
                snapshot = new DropTopologySnapshot(item.id, item.value,
                    item.worker_unique_id, inventory, secondaryInventory);
                refusal = string.Empty;
                return true;
            }
            catch (Exception)
            {
                refusal = "the announced drop item's nested topology could not be read safely";
                return false;
            }
        }

        private static bool TryCaptureDropChildren(List<Item> children, int parentDepth,
            ref int nodes, out DropTopologySnapshot[] snapshots, out string refusal)
        {
            snapshots = null;
            refusal = "the announced drop item's nested topology exceeds its safe bounds";
            int count = children?.Count ?? 0;
            if (count > MaxVerifiedDropTopologyChildren) return false;
            if (count == 0)
            {
                snapshots = new DropTopologySnapshot[0];
                refusal = string.Empty;
                return true;
            }

            var captured = new DropTopologySnapshot[count];
            for (int i = 0; i < count; i++)
            {
                if (!TryCaptureDropTopology(children[i], parentDepth + 1,
                        ref nodes, out captured[i], out refusal))
                    return false;
            }
            snapshots = captured;
            refusal = string.Empty;
            return true;
        }

        internal static bool IsCreatedDropVerified(
            DropTopologySnapshot admitted, Item created, out string refusal)
        {
            refusal = "the native drop result could not be verified";
            if (admitted == null || created == null) return false;
            if (!string.Equals(admitted.Id, created.id, StringComparison.Ordinal) ||
                admitted.Value != created.value)
            {
                refusal = "the native drop result differs from the announced item";
                return false;
            }

            try
            {
                if (!NativeItemStateBoundary.TryClaim(created,
                        out ItemProducerClaim createdClaim, out string _))
                {
                    refusal = "the native drop result's worker claim could not be read";
                    return false;
                }
                long[] createdIds = createdClaim.WorkerIds ?? new long[0];
                long[] admittedIds = CollectSnapshotWorkerIds(admitted);
                if (admittedIds == null || admittedIds.Length != createdIds.Length)
                {
                    refusal = "the native drop result's worker set differs from the announced item";
                    return false;
                }
                for (int i = 0; i < admittedIds.Length; i++)
                {
                    if (admittedIds[i] != createdIds[i])
                    {
                        refusal = "the native drop result's worker set differs from the announced item";
                        return false;
                    }
                }
            }
            catch (Exception)
            {
                refusal = "the native drop result's worker claim could not be read safely";
                return false;
            }

            int verifiedNodes = 0;
            if (!SameDropTopology(admitted, created, 0, ref verifiedNodes, out refusal))
                return false;
            refusal = string.Empty;
            return true;
        }

        // The native Drop call can preserve the root id/count/worker set while
        // copying, reordering or dropping nested children. Registration must
        // see the exact nested topology the sender announced, otherwise the
        // net id would name a tree the sender never produced. Bound the walk
        // and fail closed; null and empty child lists are the same tree.
        private const int MaxVerifiedDropTopologyNodes = 8192;
        private const int MaxVerifiedDropTopologyDepth = 4;
        private const int MaxVerifiedDropTopologyChildren = 1024;

        private static bool SameDropTopology(
            DropTopologySnapshot admitted,
            Item created,
            int depth,
            ref int nodes,
            out string refusal)
        {
            refusal = "the native drop result's nested item topology differs from the announced item";
            if (admitted == null || created == null)
                return admitted == null && created == null;
            if (depth > MaxVerifiedDropTopologyDepth ||
                ++nodes > MaxVerifiedDropTopologyNodes)
                return false;
            if (!string.Equals(admitted.Id, created.id, StringComparison.Ordinal) ||
                admitted.Value != created.value ||
                admitted.WorkerUniqueId != created.worker_unique_id)
                return false;

            int admittedPrimary = admitted.InventoryCount;
            int createdPrimary = created.inventory?.Count ?? 0;
            if (admittedPrimary > MaxVerifiedDropTopologyChildren ||
                createdPrimary > MaxVerifiedDropTopologyChildren ||
                admittedPrimary != createdPrimary) return false;
            for (int i = 0; i < admittedPrimary; i++)
            {
                DropTopologySnapshot admittedChild = admitted.InventoryAt(i);
                Item createdChild = created.inventory[i];
                if (!SameDropTopology(admittedChild, createdChild,
                        depth + 1, ref nodes, out refusal))
                    return false;
            }

            int admittedSecondary = admitted.SecondaryInventoryCount;
            int createdSecondary = created.secondary_inventory?.Count ?? 0;
            if (admittedSecondary > MaxVerifiedDropTopologyChildren ||
                createdSecondary > MaxVerifiedDropTopologyChildren ||
                admittedSecondary != createdSecondary) return false;
            for (int i = 0; i < admittedSecondary; i++)
            {
                DropTopologySnapshot admittedChild = admitted.SecondaryInventoryAt(i);
                Item createdChild = created.secondary_inventory[i];
                if (!SameDropTopology(admittedChild, createdChild,
                        depth + 1, ref nodes, out refusal))
                    return false;
            }

            refusal = string.Empty;
            return true;
        }

        private static long[] CollectSnapshotWorkerIds(DropTopologySnapshot snapshot)
        {
            var ids = new List<long>();
            var pending = new Stack<DropTopologySnapshot>();
            pending.Push(snapshot);
            while (pending.Count != 0)
            {
                DropTopologySnapshot current = pending.Pop();
                if (current == null) continue;
                if (current.WorkerUniqueId > 0L) ids.Add(current.WorkerUniqueId);
                for (int i = current.InventoryCount - 1; i >= 0; i--)
                    pending.Push(current.InventoryAt(i));
                for (int i = current.SecondaryInventoryCount - 1; i >= 0; i--)
                    pending.Push(current.SecondaryInventoryAt(i));
            }
            ids.Sort();
            int unique = 0;
            for (int i = 0; i < ids.Count; i++)
                if (i == 0 || ids[i] != ids[i - 1]) ids[unique++] = ids[i];
            if (unique != ids.Count) ids.RemoveRange(unique, ids.Count - unique);
            return ids.ToArray();
        }

        internal static bool TryMatch(string itemJson, Item item, out string refusal)
        {
            refusal = "the drop item's producer claim could not be read";
            if (item == null) return false;

            try
            {
                if (!BoundedItemJson.TryValidate(itemJson,
                        ItemOwnershipContext.CampaignWorldState,
                        out ItemProducerClaim encoded, out string _))
                {
                    refusal = "the drop item's received claim could not be read";
                    return false;
                }
                if (!ItemProducerCustodyPolicy.TryValidateClaim(
                        in encoded, out ItemProducerFailure encodedFailure))
                {
                    refusal = "the drop item's received claim is not admissible: " +
                        ItemProducerCustodyPolicy.Describe(encodedFailure);
                    return false;
                }
                if (!NativeItemStateBoundary.TryClaim(item,
                        out ItemProducerClaim native, out string _))
                {
                    refusal = "the drop item's native claim could not be read";
                    return false;
                }
                if (!ItemProducerCustodyPolicy.TryValidateClaim(
                        in native, out ItemProducerFailure nativeFailure))
                {
                    refusal = "the drop item's native claim is not admissible: " +
                        ItemProducerCustodyPolicy.Describe(nativeFailure);
                    return false;
                }

                long[] encodedIds = encoded.WorkerIds ?? new long[0];
                long[] nativeIds = native.WorkerIds ?? new long[0];
                if (encodedIds.Length != nativeIds.Length)
                {
                    refusal =
                        "the decoded drop item's worker set differs from its document";
                    return false;
                }
                for (int i = 0; i < encodedIds.Length; i++)
                {
                    if (encodedIds[i] != nativeIds[i])
                    {
                        refusal =
                            "the decoded drop item's worker set differs from its document";
                        return false;
                    }
                }
                refusal = string.Empty;
                return true;
            }
            catch (Exception)
            {
                refusal = "the drop item's producer claim could not be read safely";
                return false;
            }
        }
    }
}
