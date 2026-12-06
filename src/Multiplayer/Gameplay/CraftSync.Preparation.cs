using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum CraftBatchApplyOutcome
    {
        Deferred,
        Partial,
        Completed
    }

    public partial class CraftSync
    {
        private object craftSnapshotCycle = new object();
        private bool handlingCraftSnapshot;

        internal sealed class CraftSnapshotContext
        {
            internal CraftSync Receiver;
            internal object Cycle, Subscription;
            internal MainGame Main;
            internal GameSave Save;
            internal WorldGameObject Player;
            internal Item PlayerData;
            internal object Map, Logics;
            internal World World;
            internal Transform WorldRoot;
            internal OnlineCoopManager Online;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal CSteamID Sender, LobbyId, HostId;
            internal bool Host;
            internal ActorOperationSessionBinding Session;
            internal ulong WorldGenerationId;
            internal CraftSequenceState Sequences;
            internal CraftMessage Message;
            internal bool RequiresCraftSnapshotRecordCoverage;
            internal bool RequiresCraftEventRecordCoverage;
            private bool invalid;

            internal CraftSnapshotContext CopyPresentationScope() => new CraftSnapshotContext
            {
                Receiver = Receiver, Cycle = Cycle, Subscription = Subscription,
                Main = Main, Save = Save, Player = Player, PlayerData = PlayerData,
                Map = Map, Logics = Logics, World = World, WorldRoot = WorldRoot,
                Online = Online, Transport = Transport, Lobby = Lobby,
                Sender = Sender, LobbyId = LobbyId, HostId = HostId, Host = Host,
                Session = Session, WorldGenerationId = WorldGenerationId, Sequences = Sequences,
                RequiresCraftSnapshotRecordCoverage = RequiresCraftSnapshotRecordCoverage,
                RequiresCraftEventRecordCoverage = RequiresCraftEventRecordCoverage
            };

            internal bool IsCurrent()
            {
                if (RequiresCraftSnapshotRecordCoverage && !CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return false;
                if (RequiresCraftEventRecordCoverage &&
                    (!CraftMessageCodec.EnsureWireFieldCoverage() || !CraftEventCodec.EnsureWireFieldCoverage())) return false;
                return IsLifetimeCurrent();
            }

            internal bool IsLifetimeCurrent(bool requireReceiverReady = true)
            {
                if (invalid) return false;
                bool current = Receiver != null && ReferenceEquals(Instance, Receiver) &&
                    SyncBehaviour.IsCapturedWorldGenerationCurrent(Transport, WorldGenerationId) &&
                    ReferenceEquals(Receiver.craftSnapshotCycle, Cycle) &&
                    ReferenceEquals(Receiver.StateReceiverSubscriptionCycle, Subscription) &&
                    (!requireReceiverReady || Receiver.IsStateReceiverReady) && Main != null && MainGame.game_started &&
                    ReferenceEquals(MainGame.me, Main) && ReferenceEquals(Main.save, Save) && Save != null &&
                    Player != null && ReferenceEquals(Main.player, Player) && PlayerData != null && ReferenceEquals(Player.data, PlayerData) &&
                    Alive(Map) && ReferenceEquals(Save.map, Map) && Alive(Logics) && ReferenceEquals(Save.game_logics, Logics) &&
                    World != null && ReferenceEquals(Main.world, World) &&
                    WorldRoot != null && ReferenceEquals(Main.world_root, WorldRoot) &&
                    ReferenceEquals(OnlineCoopManager.Instance, Online) && Online != null &&
                    Online.IsOnlineCoopEnabled && Online.IsHost == Host &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) && Transport != null &&
                    ReferenceEquals(SteamLobbyManager.Instance, Lobby) && Lobby != null &&
                    Lobby.IsInLobby && Lobby.CurrentLobbyID == LobbyId && LobbyId != CSteamID.Nil &&
                    (Session == null || (Transport.IsStateReceiverSessionBound(Session) &&
                        ReferenceEquals(retainedCraftSequences, Sequences) &&
                        Sequences.Matches(Session, WorldGenerationId)));
                if (current && Session != null)
                    current = ReferenceEquals(Receiver.craftSequenceMirror, Sequences) &&
                        ReferenceEquals(Receiver.stationLeaseRevisions, Sequences.AuthorityIds.StationLeaseRevisions);
                if (!current) invalid = true;
                return current;
            }

            internal bool IsBaselineContextPassivelyCurrent() => IsLifetimeCurrent(requireReceiverReady: false);

            internal bool Authorize(Func<bool> passiveProof = null, bool outgoing = false)
            {
                if (!Check(passiveProof) || Session == null || Sequences == null ||
                    !Transport.TryGetStateReceiverSession(out var live) || !ReferenceEquals(live, Session) ||
                    !Check(passiveProof)) return false;
                if (!outgoing && Message != null &&
                    (!Transport.IsCraftMessageCurrent(Sender, Message) || !Check(passiveProof))) return false;
                if (!Check(passiveProof) || HostId == CSteamID.Nil || Lobby.GetLobbyOwner() != HostId || !Check(passiveProof)) return false;
                CSteamID local = SteamUser.GetSteamID();
                if (local == CSteamID.Nil || (Host ? local != HostId : local == HostId) || !Check(passiveProof)) return false;
                bool accepted = outgoing || (Host ? Online.IsRemotePlayer(Sender) : Sender == HostId);
                return accepted && Check(passiveProof) && Lobby.GetLobbyOwner() == HostId && Check(passiveProof);
            }

            private bool Check(Func<bool> proof) => IsCurrent() && (proof == null || proof()) && IsCurrent();

            private static bool Alive(object value) => !ReferenceEquals(value, null) &&
                (!(value is UnityEngine.Object native) || native != null);
        }

        // Passive decisions: unlike ShouldPreserveLocalCraftState, observing an
        // expired grace period here never edits the local ownership map.
        private sealed class CraftPolicy
        {
            internal bool HasOwner, HasExpiry, HasRevision, Local, HasGrace, HasCompletion, Preserve, TerminalHandoff, Unversioned;
            internal ulong Owner;
            internal float Expiry, Grace;
            internal uint Revision;
            internal string Completion;

            internal bool EqualsPolicy(CraftPolicy other)
            {
                return Unversioned == other.Unversioned && HasOwner == other.HasOwner && Owner == other.Owner && HasExpiry == other.HasExpiry &&
                    Expiry.Equals(other.Expiry) && HasRevision == other.HasRevision && Revision == other.Revision &&
                    Local == other.Local && HasGrace == other.HasGrace && Grace.Equals(other.Grace) &&
                    HasCompletion == other.HasCompletion && Completion == other.Completion && Preserve == other.Preserve &&
                    TerminalHandoff == other.TerminalHandoff;
            }
        }

        private CraftPolicy CaptureCraftPolicy(long id) => FillCraftPolicy(id, new CraftPolicy());

        // Sets every field, so a caller may pass one scratch instance for many stations.
        private CraftPolicy FillCraftPolicy(long id, CraftPolicy policy)
        {
            policy.HasOwner = remoteCraftAuthority.TryGetValue(id, out policy.Owner);
            policy.Unversioned = remoteUnversionedCraftAuthority.Contains(id);
            policy.HasExpiry = remoteCraftAuthorityExpiresAt.TryGetValue(id, out policy.Expiry);
            policy.HasRevision = stationLeaseRevisions.TryGetValue(id, out policy.Revision);
            policy.Local = locallyOwnedCrafts.Contains(id);
            policy.HasGrace = localAuthorityReleaseAt.TryGetValue(id, out policy.Grace);
            policy.HasCompletion = locallyCompletedOperations.TryGetValue(id, out policy.Completion);
            policy.TerminalHandoff = HasPendingTerminalCraftHandoff(id);
            policy.Preserve = policy.Local || (policy.HasGrace && Time.realtimeSinceStartup < policy.Grace);
            return policy;
        }

        private sealed class PreparedCraftEntry
        {
            internal CraftStateEntry Entry;
            internal WorldGameObject Target;
            internal CraftComponent Craft;
            internal CraftPolicy Policy;
            internal bool Apply, PreserveEligible;
            internal SerializableWGO.SerializableCraft Native;
            internal CraftNativeCapture Before, Applied;
            internal CraftNativePreservation Preservation;
        }

        private sealed class PreparedCraftBatch
        {
            internal CraftSnapshotContext Context;
            internal CraftSnapshotTargets Targets;
            internal CraftSequenceState SequenceState;
            internal CraftAcceptedStationTargets AcceptedStationTargets;
            internal bool PinAcceptedStationTargets;
            internal CraftSnapshotDefinitions Definitions;
            internal CraftDurabilityIsolation DurabilityIsolation;
            internal Func<bool> AdditionalProof;
            internal Func<WorldGameObject, bool> AdditionalTargetProof;
            internal Func<PreparedCraftEntry, bool> BeforeEntryApply;
            internal Func<PreparedCraftEntry, bool> AfterEntryApply;
            internal readonly List<PreparedCraftEntry> Entries = new List<PreparedCraftEntry>();
            private bool invalid;

            internal bool IsCurrent(bool fullTargets = false)
            {
                bool current = IsCommonCurrent(fullTargets);
                for (int i = 0; current && i < Entries.Count; i++)
                    current = IsTargetCurrent(Entries[i]);
                if (!current) invalid = true;
                return current;
            }

            internal bool IsCurrentFor(PreparedCraftEntry entry, bool fullTargets = false)
            {
                if (AdditionalTargetProof == null) return IsCurrent(fullTargets);
                bool current = IsCommonCurrent(fullTargets) && IsTargetCurrent(entry);
                if (!current) invalid = true;
                return current;
            }

            private bool IsCommonCurrent(bool fullTargets)
            {
                if (invalid || !CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return false;
                return Context.IsCurrent() &&
                    (!PinAcceptedStationTargets || (ReferenceEquals(Context.Sequences, SequenceState) &&
                        (SequenceState == null || ReferenceEquals(SequenceState.AcceptedStationTargets,
                            AcceptedStationTargets)))) &&
                    (AdditionalProof == null || AdditionalProof()) &&
                    (Definitions == null || Definitions.IsCurrent()) &&
                    (DurabilityIsolation == null || DurabilityIsolation.IsCurrent()) &&
                    (!fullTargets || Targets.IsCurrent());
            }

            private bool IsTargetCurrent(PreparedCraftEntry entry) => entry != null &&
                Targets.IsTargetCurrent(entry.Target) &&
                (AdditionalTargetProof == null || AdditionalTargetProof(entry.Target)) &&
                entry.Policy.EqualsPolicy(Context.Receiver.CaptureCraftPolicy(entry.Target.unique_id)) &&
                (entry.Preservation == null || entry.Preservation.IsCurrent()) &&
                (entry.Before == null || entry.Before.IsCurrent()) &&
                (entry.Applied == null || entry.Applied.IsCurrent());
        }

        private CraftSnapshotContext CaptureCraftContext(CSteamID sender)
        {
            var context = new CraftSnapshotContext
            {
                Receiver = this, Cycle = craftSnapshotCycle, Subscription = StateReceiverSubscriptionCycle,
                Main = MainGame.me, Save = MainGame.me?.save, Online = OnlineCoopManager.Instance,
                Transport = SteamP2PManager.Instance, Lobby = SteamLobbyManager.Instance,
                Sender = sender, Host = IsHost
            };
            context.Player = context.Main?.player;
            context.PlayerData = context.Player?.data;
            context.Map = context.Save?.map;
            context.Logics = context.Save?.game_logics;
            context.World = context.Main?.world;
            context.WorldRoot = context.Main?.world_root;
            // Pin the host-issued generation, including the zero value that means
            // no activated world. A change retires this context and its retained
            // craft sequence custody before the next mutation.
            context.WorldGenerationId = SyncBehaviour.CapturedWorldGenerationId(context.Transport);
            if (context.Lobby != null) context.LobbyId = context.Lobby.CurrentLobbyID;
            return context;
        }

        // Diagnostics of the last batch preparation: why it was refused, and the station rows a joiner set aside
        // because this game has not loaded them or never woke them.
        private string lastCraftBatchRefusal;
        private int lastCraftBatchNotLoaded, lastCraftBatchNotWoken;

        private bool TryPrepareCraftBatch(CSteamID sender, IList<CraftStateEntry> entries,
            CraftSnapshotContext context, out PreparedCraftBatch batch,
            CraftSnapshotTargets targetOverride = null, Func<bool> additionalProof = null,
            bool strictBaselineIdentity = false,
            Func<WorldGameObject, bool> additionalTargetProof = null,
            bool setAsideAbsentStations = false)
        {
            batch = null;
            lastCraftBatchRefusal = "a later preparation check failed";
            lastCraftBatchNotLoaded = 0;
            lastCraftBatchNotWoken = 0;
            bool Refuse(string why) { lastCraftBatchRefusal = why; return false; }
            if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot) || !Ownership.NativeCraftStateBoundary.EnsureCoverage())
                return Refuse("craft field coverage is unavailable");
            if (!context.IsCurrent()) return Refuse("the craft session is no longer current");
            if (!context.Authorize() || !context.IsCurrent()) return Refuse("the sender is not authorized for this session");
            var targets = targetOverride;
            if (targets == null && !CraftSnapshotTargets.TryCapture(out targets))
                return Refuse("this game's world objects could not be read");
            if (!context.IsCurrent() || !targets.IsCurrent() || (additionalProof != null && !additionalProof()))
                return Refuse("the session or world objects changed while being read");
            var prepared = new PreparedCraftBatch
            { Context = context, Targets = targets, AdditionalProof = additionalProof,
                AdditionalTargetProof = additionalTargetProof, SequenceState = context.Sequences,
                AcceptedStationTargets = context.Sequences?.AcceptedStationTargets,
                PinAcceptedStationTargets = !strictBaselineIdentity };
            var seen = new HashSet<WorldGameObject>();
            var crafts = new HashSet<CraftComponent>();
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                // A joiner's chunks differ from the host's: the host keeps chunks on around every player, so its
                // state names stations this game has not loaded or never woke. Those rows wait for the host's next
                // periodic state (it re-sends every active station each interval); they no longer refuse the rest.
                if (setAsideAbsentStations && targets.IsStationAbsentHere(entry.UniqueId, out bool loadedHere))
                {
                    if (loadedHere) lastCraftBatchNotWoken++; else lastCraftBatchNotLoaded++;
                    continue;
                }
                WorldGameObject target;
                bool resolved = strictBaselineIdentity
                    ? targets.TryResolveBaseline(entry, ReadBaselineIncarnationEvidence, out target)
                    : targets.TryResolve(entry, context.Sequences?.AcceptedStationTargets,
                        ReadBaselineIncarnationEvidence, out target);
                if (!resolved) return Refuse("station " + entry.ObjId + " (uid=" + entry.UniqueId +
                    ") does not match this game's object: " + targets.DescribeResolveRefusal(entry,
                        strictBaselineIdentity ? null : context.Sequences?.AcceptedStationTargets,
                        ReadBaselineIncarnationEvidence));
                if (!seen.Add(target)) return Refuse("station uid=" + entry.UniqueId + " is named twice");
                var craft = targets.GetCraft(target);
                if (craft == null || !crafts.Add(craft)) return Refuse("station " + entry.ObjId + " (uid=" + entry.UniqueId + ") has no usable craft here");
                var policy = CaptureCraftPolicy(target.unique_id);
                bool apply = !policy.TerminalHandoff && !IsDynamicMobCraft(craft) &&
                    (!context.Host || (policy.HasOwner && policy.Owner == sender.m_SteamID)) &&
                    !(policy.HasCompletion && entry.IsCrafting && entry.CurrentCraftId == policy.Completion && entry.Progress >= 0.999f) &&
                    (policy.HasCompletion || !policy.Preserve);
                CraftNativeCapture before = null;
                if ((apply || additionalProof != null) && !CraftNativeCapture.TryCapture(target, craft, out before))
                    return Refuse("the craft state of " + entry.ObjId + " (uid=" + entry.UniqueId + ") could not be read here");
                var row = new PreparedCraftEntry
                { Entry = entry, Target = target, Craft = craft, Policy = policy, Apply = apply, Before = before };
                if (apply && CraftNativeProjection.CanPreserveSerializedState(before.CopyEntry(), entry))
                {
                    row.PreserveEligible = true;
                    // Definition lookup can call out. Pin hidden material/item
                    // identities now for every tentative sparse row, not after
                    // those callbacks have had a chance to replace its custody.
                    // A missing proof is resolved only once canonical eligibility
                    // is known, so safe legacy fallbacks retain their old bounds.
                    CraftNativePreservation.TryCapture(target, craft, out row.Preservation);
                }
                prepared.Entries.Add(row);
            }
            if (!prepared.IsCurrent(true)) return Refuse("the stations changed while being read");
            // All targets and policy decisions are pinned before any lazy native
            // definition lookups. No station serialization or Item construction.
            bool needsDefinitions = prepared.Entries.Exists(entry => entry.Apply && entry.Entry.Available);
            if (needsDefinitions)
            {
                if (!CraftSnapshotDefinitions.TryCapture(out var definitions)) return Refuse("craft definitions are not ready");
                prepared.Definitions = definitions;
            }
            foreach (var entry in prepared.Entries)
            {
                if (!entry.Apply) continue;
                if (!prepared.IsCurrentFor(entry) || (entry.Entry.Available &&
                    !prepared.Definitions.TryPrepare(entry.Entry, () => prepared.IsCurrentFor(entry))))
                    return Refuse("craft '" + entry.Entry.CurrentCraftId + "' on " + entry.Entry.ObjId + " is unknown here or its station changed");
                entry.Native = BuildSerializableCraft(entry.Entry);
                if (!Ownership.NativeCraftStateBoundary.TryValidate(entry.Native))
                    return Refuse("the state of " + entry.Entry.ObjId + " does not pass validation");
                // A routine sparse refresh is not a transfer of item custody.
                // When native serialized state matches apart from visible item
                // durability or the active craft's pending queue, retain rich
                // Items/materials rather than recreating them from IDs. Queue
                // replacements are detached; wear uses pinned native storage.
                var craft = prepared.Targets.GetCraft(entry.Target);
                if (entry.PreserveEligible)
                {
                    bool canonical = !entry.Entry.Available;
                    if (entry.Entry.Available)
                    {
                        if (!prepared.Definitions.TryGetPreparedCurrentCraft(entry.Entry.CurrentCraftId, out var definition))
                            return false;
                        canonical = craft != null && craft.is_crafting == entry.Entry.IsCrafting &&
                            ReferenceEquals(craft.current_craft, definition);
                    }
                    if (entry.Preservation != null && !entry.Preservation.IsCurrent()) return false;
                    if (canonical)
                    {
                        var preservation = entry.Preservation;
                        if (preservation == null && entry.Entry.Available) return false;
                        // Disabled native deserialization returns before touching
                        // items/queues. An unbounded hidden list may stay on that
                        // safe legacy path without widening v4 validation rules.
                        if (preservation != null && preservation.MatchesItemPresence(entry.Entry))
                        {
                            if (!preservation.TryPrepareQueue(entry.Entry) ||
                                !preservation.TryPrepareDurability(entry.Entry)) return false;
                        }
                        else
                        {
                            if (preservation != null && !preservation.IsCurrent()) return false;
                            entry.Preservation = null;
                        }
                    }
                    else entry.Preservation = null;
                }
                if (!prepared.IsCurrentFor(entry)) return false;
            }
            // A durability write must not indirectly mutate another resolved
            // row (including one skipped by ownership policy). Pin direct item
            // storage across this batch before accepting its sequence/effects.
            if (prepared.Entries.Exists(entry => entry.Preservation != null && entry.Preservation.HasDurabilityChanges))
            {
                if (!CraftDurabilityIsolation.TryCapture(
                    prepared.Entries.ConvertAll(entry => entry.Target).ToArray(),
                    prepared.Entries.ConvertAll(entry => prepared.Targets.GetCraft(entry.Target)).ToArray(),
                    prepared.Entries.ConvertAll(entry => entry.Preservation).ToArray(), out var isolation)) return false;
                prepared.DurabilityIsolation = isolation;
            }
            // Finish callback-capable authorization before the passive complete
            // proof. Sequence remains untouched on any preparation failure.
            if (!context.Authorize(() => prepared.IsCurrent(true)) || !prepared.IsCurrent(true))
                return Refuse("the session or stations changed before the state could be taken");
            lastCraftBatchRefusal = null;
            batch = prepared;
            return true;
        }

        private CraftBatchApplyOutcome ApplyPreparedCraftBatch(CSteamID sender, PreparedCraftBatch batch)
        {
            bool completedAny = false;
            for (int index = 0; index < batch.Entries.Count; index++)
            {
                var prepared = batch.Entries[index];
                if (!batch.Context.Authorize(() => batch.IsCurrentFor(prepared)) || !batch.IsCurrentFor(prepared))
                    return completedAny ? CraftBatchApplyOutcome.Partial : CraftBatchApplyOutcome.Deferred;
                if (!prepared.Apply) continue;
                // Phase B STORY-03 (B-Q3): a continuing player learns the operation of the job from its station state.
                RememberRemoteJobOperation(prepared.Entry);
                if (batch.BeforeEntryApply != null && !batch.BeforeEntryApply(prepared))
                    return completedAny ? CraftBatchApplyOutcome.Partial : CraftBatchApplyOutcome.Deferred;
                var wgo = prepared.Target;
                bool nativeTransition = batch.DurabilityIsolation != null && prepared.Preservation == null;
                // Native deserialization may intentionally replace this row's
                // Items. Other rows stay pinned, and the active row is still
                // checked for cross-row aliases at every authorization boundary.
                if (nativeTransition && !batch.DurabilityIsolation.BeginNativeApply(index))
                    return completedAny ? CraftBatchApplyOutcome.Partial : CraftBatchApplyOutcome.Deferred;
                // Only this row may now change. Pending rows keep their passive
                // preflight proof; completed rows retain their applied readback.
                // Only the native presentation is redundant. Packet sequence,
                // authority, recovery and lease bookkeeping still run normally.
                bool unchanged = TryReuseCraftPresentation(batch.Context, prepared, out var reused);
                var before = prepared.Before;
                prepared.Before = null;
                if (unchanged) prepared.Applied = before;
                else if (!ApplyEntry(wgo, prepared.Entry,
                    continueApply: () => batch.Context.Authorize(() => batch.IsCurrentFor(prepared)), preparedState: prepared.Native,
                    preparedBefore: before, retainProjection: applied => prepared.Applied = applied,
                    preservation: prepared.Preservation)) return CraftBatchApplyOutcome.Partial;
                if (nativeTransition && !batch.DurabilityIsolation.EndNativeApply(index)) return CraftBatchApplyOutcome.Partial;
                // ApplyEntry's only policy mutation is retiring the matching local
                // completion record after its final guard. Advance that row's
                // expected policy before checking or applying any later station.
                prepared.Policy = CaptureCraftPolicy(wgo.unique_id);
                if (!batch.IsCurrentFor(prepared)) return CraftBatchApplyOutcome.Partial;
                if (batch.Context.Host)
                {
                    remoteCraftAuthorityExpiresAt[wgo.unique_id] = Time.realtimeSinceStartup + StationLeaseSeconds;
                    if (!prepared.Entry.IsCrafting)
                    {
                        RememberReleasedRemoteLease(wgo.unique_id, sender.m_SteamID);
                        remoteCraftAuthority.Remove(wgo.unique_id);
                        remoteUnversionedCraftAuthority.Remove(wgo.unique_id);
                        remoteCraftAuthorityExpiresAt.Remove(wgo.unique_id);
                        IncrementLeaseRevision(wgo.unique_id);
                    }
                    MarkCraftDirtyIdFromHolder(wgo.unique_id);
                    prepared.Policy = CaptureCraftPolicy(wgo.unique_id);
                    ForceNextSend = true;
                }
                RememberCraftPresentation(batch.Context, prepared, reused);
                if (!unchanged) QueueCraftStationViews(wgo);
                if (batch.AfterEntryApply != null && !batch.AfterEntryApply(prepared)) return CraftBatchApplyOutcome.Partial;
                completedAny = true;
                if (!batch.IsCurrentFor(prepared)) return CraftBatchApplyOutcome.Partial;
            }
            if (!batch.IsCurrent()) return completedAny ? CraftBatchApplyOutcome.Partial : CraftBatchApplyOutcome.Deferred;
            // A batch the host took no row from (such as a snapshot of a
            // station its sender no longer holds) has nothing to echo back;
            // pausing this lane's sends for it would only hold back the host's
            // own changes.
            if (completedAny) ApplyEchoSuppress();
            return CraftBatchApplyOutcome.Completed;
        }

        private static SerializableWGO.SerializableCraft BuildSerializableCraft(CraftStateEntry entry)
        {
            if (!CraftSnapshot.HasExactRuntimeTypes(entry))
                throw new InvalidOperationException("Craft snapshot record coverage is unavailable.");
            return new SerializableWGO.SerializableCraft
            {
                available = entry.Available, is_crafting = entry.IsCrafting, cur_craft_id = entry.CurrentCraftId,
                cur_item_id = entry.CurItemId, cur_item_dur = entry.CurItemDur,
                dur_item_id = entry.DurItemId, dur_item_dur = entry.DurItemDur,
                multiquality_item_id = entry.MultiqualityItemId, multiquality_craft_result = BuildMultiqualityResult(entry),
                craft_amount = entry.CraftAmount, last_craft_id = entry.LastCraftId, last_craft_id_2 = entry.LastCraftId2,
                cur_last_craft_slot = entry.CurLastCraftSlot, is_gratitude_points_spent_for_craft = entry.IsGratitudeSpent,
                queue = BuildQueueList(entry.Queue), cur_craft_items_used = new List<Item>()
            };
        }
    }
}
