using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Runtime half of a guest's dungeon entry. A guest asks the host for a floor,
    // and enters only after the host's answer to that request. The host decides
    // from its own canonical registry and occupancy, records the entry, and sends
    // the occupancy to members. A guest that draws a floor the host has no row for
    // sends that row as an adoption, and the holder of a floor sends its row again
    // when it saves on leaving. A holder sends its live floor state (kind 7), which the host relays.
    // Rules: DungeonEntryHandshake.cs and DungeonFloorLive.cs. Wire: opcode 135,
    // DungeonEntryCodec.cs (kinds 1-4 v1, kind 5 occupancy v4, kind 6 floor rows v2 and kind 7 live floor v3).
    internal sealed class DungeonEntrySync : IDungeonEntryHandler
    {
        internal static readonly DungeonEntrySync Instance = new DungeonEntrySync();

        private const double HostRetryIntervalSeconds = 1.0;
        private const double DeathLeaveRetryIntervalSeconds = 0.25;
        // The holder sends its live floor state this often (note CR, decision 97), and once more before it leaves.
        private const double LiveIntervalSeconds = 0.25;

        private readonly DungeonEntryApprovalTable approvals = new DungeonEntryApprovalTable();
        private readonly ApprovalRecords approvalRecords;
        private readonly DungeonFloorRowRecords floorRows = new DungeonFloorRowRecords();
        private DungeonEntryGuestState guest = new DungeonEntryGuestState();
        private uint lastAttempt;
        private bool occupancySent;
        private ulong occupancySentRevision;
        private double nextOccupancyAt;
        private ulong occupancyMirrorHost;
        private ulong occupancyMirrorEpoch;
        // The guest's request for a floor the host had no row for (claim seed -1), until it enters.
        private int freshClaimLevel;
        // The holder's leave, until its save reports the row. Set after the leave frame is sent.
        private int pendingRowLevel;
        private uint pendingRowAttempt;
        private ActorOperationSessionBinding pendingRowBinding;
        private bool pendingRowWaitsForDeathLeave, pendingRowSaveRequested;
        private PendingDeathLeave pendingDeathLeave;
        // The live floor state: the latest admitted per floor, this machine's own sequence, and its next send time.
        private readonly DungeonFloorLiveBook liveBook = new DungeonFloorLiveBook();
        private ulong liveSequence;
        private double nextLiveAt;
        // The host forgets the floor drops of floors nobody occupies at the occupancy retry pace.
        private double nextFloorDropForgetAt;

        // A guest may leave its local floor immediately, but transport admission can
        // refuse the one reliable leave frame. Keep exactly one bounded, session-bound
        // retry until transport accepts it or a newer host occupancy snapshot proves
        // this actor is already absent from the captured floor.
        private sealed class PendingDeathLeave
        {
            internal ActorOperationSessionBinding Binding;
            internal SteamP2PManager Transport;
            internal ulong ActorSteamId;
            internal int Level;
            internal uint Attempt;
            internal ulong HostOccupancyRevision;
            internal double RetryAt;
            internal bool ReadyToSend, Sending;
        }

        private DungeonEntrySync()
        {
            approvalRecords = new ApprovalRecords(this);
        }

        // Releases a departed guest's approval, so its floor is not held by a dead request.
        private sealed class ApprovalRecords : IPeerSessionRecords
        {
            private readonly DungeonEntrySync owner;

            internal ApprovalRecords(DungeonEntrySync owner)
            {
                this.owner = owner;
            }

            public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
            {
                PeerRecordReleaseReasons.Require(reason, nameof(reason));
                if (steamId == 0) return 0;
                int released = owner.approvals.Remove(steamId) ? 1 : 0;
                if (owner.floorRows.ForgetLeave(steamId)) released++;
                return released;
            }

            public int ReleaseAll(PeerRecordReleaseReason reason)
            {
                PeerRecordReleaseReasons.Require(reason, nameof(reason));
                int count = owner.approvals.Count;
                owner.approvals.Clear();
                owner.floorRows.Clear();
                return count;
            }

            public int ReleaseStale(Func<PeerSessionKey, bool> isCurrent, PeerRecordReleaseReason reason)
            {
                PeerRecordReleaseReasons.Require(reason, nameof(reason));
                if (isCurrent == null) throw new ArgumentNullException(nameof(isCurrent));
                return 0;
            }
        }

        internal DungeonEntryPhase GuestPhase => guest.Phase;

        public void SessionStarted()
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport != null)
            {
                transport.OnDungeonEntryReceived -= Receive;
                transport.OnDungeonEntryReceived += Receive;
            }
            // Session scope: the hub releases a departed peer's admission, floors and approval.
            PeerSessionReleaseHub.Shared.Register(DungeonOccupancyLedger.Shared);
            PeerSessionReleaseHub.Shared.Register(approvalRecords);
            if (TryGetBinding(out ActorOperationSessionBinding binding)) EnsureHostOccupancyMirror(binding);
        }

        public void SessionStopped()
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport != null) transport.OnDungeonEntryReceived -= Receive;
            if (occupancyMirrorHost != 0UL)
                DungeonOccupancyLedger.Shared.EndHostOccupancyMirror(occupancyMirrorHost, occupancyMirrorEpoch);
            ClearPendingDeathLeave();
            occupancyMirrorHost = 0UL;
            occupancyMirrorEpoch = 0UL;
            approvals.Clear();
            floorRows.Clear();
            guest = new DungeonEntryGuestState();
            freshClaimLevel = 0;
            ClearPendingRow();
            occupancySent = false;
            nextOccupancyAt = 0;
            liveBook.Clear();
            liveSequence = 0;
            nextLiveAt = 0;
            nextFloorDropForgetAt = 0;
        }

        // Once per frame, from DungeonSync. The host admits members, expires
        // approvals that were never entered and sends occupancy when it changed.
        // A guest gives up on an unanswered or stalled attempt.
        public void Tick()
        {
            DungeonMirrorSync.Tick(this, Time.deltaTime);
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            if (!TryGetBinding(out ActorOperationSessionBinding binding))
            {
                ClearPendingDeathLeave();
                return;
            }
            EnsureHostOccupancyMirror(binding);
            double now = Time.realtimeSinceStartup;
            if (!IsHostBinding(binding))
            {
                if (pendingDeathLeave != null)
                {
                    TryRetryDeathLeave(binding, now);
                    if (pendingDeathLeave != null)
                    {
                        CombatSync.Instance?.ForgetFloorMirrorsNotOccupied(binding.LocalActorSteamId);
                        return;
                    }
                }
                uint attempt = guest.Attempt;
                int level = guest.Level;
                if (guest.Tick(now))
                {
                    SendLiveIfHolder(binding, DungeonOccupancyLedger.Shared, level);
                    SendLeft(binding, SteamP2PManager.Instance, attempt, level, DungeonEntryLeaveReason.Abandoned);
                }
                else if (guest.Phase == DungeonEntryPhase.Entered)
                {
                    TickLive(binding, ledger, guest.Level, now);
                }
                // d-floor3: a floor this machine has left takes its materialized floor drop keys with it.
                CombatSync.Instance?.ForgetFloorMirrorsNotOccupied(binding.LocalActorSteamId);
                return;
            }

            AdmitMembers(binding, ledger);
            foreach (KeyValuePair<ulong, int> expired in approvals.Expire(now))
                ledger.Exit(new DungeonOccupancyLedger.Actor(expired.Key, binding.Epoch), expired.Value);
            if (!occupancySent || (ledger.Revision != occupancySentRevision && now >= nextOccupancyAt))
            {
                nextOccupancyAt = now + HostRetryIntervalSeconds;
                ulong revision = ledger.Revision;
                if (SendOccupancy(binding, ledger)) { occupancySent = true; occupancySentRevision = revision; }
            }
            if (DungeonFloorLiveSync.TryLoadedFloorLevel(out int hostLevel)) TickLive(binding, ledger, hostLevel, now);
            // P2D-S10: a floor nobody occupies keeps no floor drop memory (host only; a member's ledger is a mirror).
            if (now >= nextFloorDropForgetAt)
            {
                nextFloorDropForgetAt = now + HostRetryIntervalSeconds;
                CombatSync.Instance?.ForgetUnoccupiedFloorDrops(ledger);
            }
        }

        // IDungeonEntryHandler: the picker asks for a floor as a guest.
        public bool RequestEntry(int level)
        {
            if (!TryGetBinding(out ActorOperationSessionBinding binding) || IsHostBinding(binding)) return false;
            if (!CanBeginEntry(binding)) return false;
            EnsureHostOccupancyMirror(binding);
            if (!MainGame.game_started || MainGame.me == null || MainGame.me.save == null) return false;
            if (!DungeonRegistryState.TryCaptureFloorReference(MainGame.me.save, level, out DungeonFloorReference reference))
                return false;
            uint attempt = NextAttempt();
            if (!guest.Begin(attempt, level, Time.realtimeSinceStartup)) return false;
            DungeonEntryFrame frame;
            byte[] body;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!DungeonEntryFrame.TryCreateRequest(binding.LobbyId, binding.Epoch, binding.LocalActorSteamId,
                    attempt, reference, out frame) || !DungeonEntryCodec.TryEncode(frame, out body) ||
                transport == null || !transport.SendDungeonEntryToHost(body))
            {
                guest.Leave();
                return false;
            }
            // The host had no row for this floor when the claim was made. The row this guest draws is an adoption candidate.
            freshClaimLevel = reference.Seed == -1 ? level : 0;
            return true;
        }

        public void NoteEntered(int level, ulong steamId)
        {
            if (!TryGetBinding(out ActorOperationSessionBinding binding)) return;
            if (!CanBeginEntry(binding)) return;
            if (IsHostBinding(binding))
            {
                // The host's own placement is recorded as occupancy; approval is not needed.
                if (steamId != binding.LocalActorSteamId) return;
                DungeonOccupancyLedger.Shared.Admit(steamId, binding.Epoch);
                DungeonOccupancyLedger.Shared.Enter(new DungeonOccupancyLedger.Actor(steamId, binding.Epoch), level);
                return;
            }
            if (steamId != binding.LocalActorSteamId || level != guest.Level || !guest.Enter()) return;
            DungeonEntryFrame frame;
            byte[] body;
            if (DungeonEntryFrame.TryCreateEntered(binding.LobbyId, binding.Epoch, steamId, guest.Attempt, level,
                    out frame) && DungeonEntryCodec.TryEncode(frame, out body))
                SteamP2PManager.Instance?.SendDungeonEntryToHost(body);
            // A fresh draw is offered to the host once. The host's rule decides whether it is adopted,
            // and refuses it when the host stands on the floor or another row is already held.
            if (freshClaimLevel == level)
            {
                freshClaimLevel = 0;
                SendFloorRow(binding, guest.Attempt, level);
            }
        }

        // IDungeonEntryHandler: a save that succeeded sends the row once, after the leave frame.
        // Only a leave that set the pending row sends it, so each save sends at most one row.
        public void NoteSaved(int level)
        {
            if (pendingRowLevel == 0 || pendingRowLevel != level) return;
            if (!TryGetBinding(out ActorOperationSessionBinding binding) || IsHostBinding(binding) ||
                !ReferenceEquals(binding, pendingRowBinding))
            {
                ClearPendingRow();
                return;
            }
            if (pendingRowWaitsForDeathLeave)
            {
                if (pendingDeathLeave == null || !ReferenceEquals(pendingDeathLeave.Binding, binding) ||
                    pendingDeathLeave.Attempt != pendingRowAttempt || pendingDeathLeave.Level != level)
                {
                    ClearPendingRow();
                    return;
                }
                pendingRowSaveRequested = true;
                return;
            }
            SendPendingFloorRow(binding);
        }

        // IDungeonEntryHandler: a native save is about to run (the stairs, the save-and-exit flow and the
        // you-lost path all save through TextureDrawer.TrySaveDungeon). The guest's leave goes out first.
        // A leave already recorded by the picker is not sent twice.
        public void NoteSaving(int level)
        {
            if (!TryGetBinding(out ActorOperationSessionBinding binding))
            {
                ClearPendingDeathLeave();
                return;
            }
            if (IsHostBinding(binding)) return;
            if (level != guest.Level) return;
            NoteLeft(level, binding.LocalActorSteamId, DungeonEntryLeaveReason.Exit);
        }

        public void NoteLeft(int level, ulong steamId, DungeonEntryLeaveReason reason)
        {
            if (!TryGetBinding(out ActorOperationSessionBinding binding)) return;
            var actor = new DungeonOccupancyLedger.Actor(steamId, binding.Epoch);
            if (IsHostBinding(binding))
            {
                if (steamId != binding.LocalActorSteamId) return;
                SendLiveIfHolder(binding, DungeonOccupancyLedger.Shared, level);
                if (reason == DungeonEntryLeaveReason.Death) DungeonOccupancyLedger.Shared.Die(actor);
                else DungeonOccupancyLedger.Shared.Exit(actor, level);
                return;
            }
            if (steamId != binding.LocalActorSteamId || level != guest.Level) return;
            uint attempt = guest.Attempt;
            if (!guest.Leave()) return;
            if (reason == DungeonEntryLeaveReason.Death)
            {
                if (pendingDeathLeave != null) return;
                var pending = new PendingDeathLeave
                {
                    Binding = binding,
                    Transport = SteamP2PManager.Instance,
                    ActorSteamId = steamId,
                    Level = level,
                    Attempt = attempt,
                    HostOccupancyRevision = DungeonOccupancyLedger.Shared.CurrentHostOccupancyRevision(
                        binding.HostSteamId, binding.Epoch),
                    RetryAt = Time.realtimeSinceStartup
                };
                pendingDeathLeave = pending;
                pendingRowLevel = level;
                pendingRowAttempt = attempt;
                pendingRowBinding = binding;
                pendingRowWaitsForDeathLeave = true;
                pendingRowSaveRequested = false;
                SendLiveIfHolder(binding, DungeonOccupancyLedger.Shared, level);
                if (!PendingDeathLeaveIsCurrent(pending, out _))
                {
                    ClearPendingDeathLeave(pending);
                    return;
                }
                pending.ReadyToSend = true;
                TryRetryDeathLeave(binding, Time.realtimeSinceStartup);
                return;
            }
            SendLiveIfHolder(binding, DungeonOccupancyLedger.Shared, level);
            SendLeft(binding, SteamP2PManager.Instance, attempt, level, reason);
            // The row follows the leave. The save reports it (NoteSaved), so the host gets the leave first.
            pendingRowLevel = level;
            pendingRowAttempt = attempt;
            pendingRowBinding = binding;
            pendingRowWaitsForDeathLeave = false;
            pendingRowSaveRequested = false;
        }

        private bool CanBeginEntry(ActorOperationSessionBinding binding)
        {
            PendingDeathLeave pending = pendingDeathLeave;
            if (pending == null) return true;
            if (!PendingDeathLeaveIsCurrent(pending, out ActorOperationSessionBinding current) ||
                !ReferenceEquals(current, binding))
            {
                ClearPendingDeathLeave(pending);
                return true;
            }
            if (HostConfirmsDeathLeave(pending))
            {
                CompletePendingDeathLeave(pending, false);
                return true;
            }
            return false;
        }

        private void TryRetryDeathLeave(ActorOperationSessionBinding binding, double now)
        {
            PendingDeathLeave pending = pendingDeathLeave;
            if (pending == null) return;
            if (!PendingDeathLeaveIsCurrent(pending, out ActorOperationSessionBinding current) ||
                !ReferenceEquals(current, binding))
            {
                ClearPendingDeathLeave(pending);
                return;
            }
            if (HostConfirmsDeathLeave(pending))
            {
                CompletePendingDeathLeave(pending, false);
                return;
            }
            if (!pending.ReadyToSend || pending.Sending || now < pending.RetryAt) return;
            pending.RetryAt = now + DeathLeaveRetryIntervalSeconds;
            pending.Sending = true;
            bool admitted;
            try
            {
                admitted = SendLeft(pending.Binding, pending.Transport, pending.Attempt, pending.Level,
                    DungeonEntryLeaveReason.Death);
            }
            finally { pending.Sending = false; }
            if (!ReferenceEquals(pendingDeathLeave, pending)) return;
            if (!PendingDeathLeaveIsCurrent(pending, out current))
            {
                ClearPendingDeathLeave(pending);
                return;
            }
            if (admitted) CompletePendingDeathLeave(pending, true);
            else if (HostConfirmsDeathLeave(pending)) CompletePendingDeathLeave(pending, false);
        }

        private bool PendingDeathLeaveIsCurrent(PendingDeathLeave pending,
            out ActorOperationSessionBinding current)
        {
            current = null;
            if (pending == null || pending.Binding == null || pending.Transport == null ||
                pending.ActorSteamId == 0UL || pending.Attempt == 0u || pending.Level <= 0 ||
                pending.Binding.Role == ActorOperationSessionRole.Host ||
                pending.ActorSteamId != pending.Binding.LocalActorSteamId ||
                !ReferenceEquals(SteamP2PManager.Instance, pending.Transport) || !TryGetBinding(out current))
                return false;
            return ReferenceEquals(current, pending.Binding) && current.Role == ActorOperationSessionRole.Client &&
                current.LobbyId == pending.Binding.LobbyId && current.Epoch == pending.Binding.Epoch &&
                current.HostSteamId == pending.Binding.HostSteamId &&
                current.LocalActorSteamId == pending.ActorSteamId;
        }

        private static bool HostConfirmsDeathLeave(PendingDeathLeave pending)
        {
            if (pending == null) return false;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            ulong revision = ledger.CurrentHostOccupancyRevision(pending.Binding.HostSteamId, pending.Binding.Epoch);
            return ledger.HasCurrentHostOccupancySnapshot(pending.Binding.HostSteamId, pending.Binding.Epoch) &&
                revision > pending.HostOccupancyRevision && !ledger.IsOccupant(pending.ActorSteamId, pending.Level);
        }

        private void CompletePendingDeathLeave(PendingDeathLeave pending, bool transportAdmitted)
        {
            if (!ReferenceEquals(pendingDeathLeave, pending)) return;
            pendingDeathLeave = null;
            if (!PendingRowMatches(pending)) return;
            if (!transportAdmitted)
            {
                // The host's newer empty snapshot proves departure, but no leave frame
                // was admitted to authorize a later row update. Drop that row receipt.
                ClearPendingRow();
                return;
            }
            pendingRowWaitsForDeathLeave = false;
            if (pendingRowSaveRequested && TryGetBinding(out ActorOperationSessionBinding binding) &&
                ReferenceEquals(binding, pending.Binding))
                SendPendingFloorRow(binding);
        }

        private bool PendingRowMatches(PendingDeathLeave pending) => pending != null &&
            pendingRowLevel == pending.Level && pendingRowAttempt == pending.Attempt &&
            ReferenceEquals(pendingRowBinding, pending.Binding) && pendingRowWaitsForDeathLeave;

        private void SendPendingFloorRow(ActorOperationSessionBinding binding)
        {
            int level = pendingRowLevel;
            uint attempt = pendingRowAttempt;
            if (level <= 0 || attempt == 0u || !ReferenceEquals(binding, pendingRowBinding)) return;
            ClearPendingRow();
            SendFloorRow(binding, attempt, level);
        }

        private void ClearPendingRow()
        {
            pendingRowLevel = 0;
            pendingRowAttempt = 0;
            pendingRowBinding = null;
            pendingRowWaitsForDeathLeave = false;
            pendingRowSaveRequested = false;
        }

        private void ClearPendingDeathLeave(PendingDeathLeave expected = null)
        {
            PendingDeathLeave pending = pendingDeathLeave;
            if (pending == null || (expected != null && !ReferenceEquals(pending, expected))) return;
            pendingDeathLeave = null;
            if (PendingRowMatches(pending)) ClearPendingRow();
        }

        private void Receive(CSteamID sender, byte[] body)
        {
            if (!TryGetBinding(out ActorOperationSessionBinding binding) || body == null ||
                SteamP2PManager.Instance?.IsCurrentLobbyMember(sender) != true) return;
            if (DungeonEntryCodec.TryDecode(body, out DungeonEntryFrame frame) != DungeonEntryCodecFailure.None ||
                !frame.IsBoundTo(binding.LobbyId, binding.Epoch)) return;
            EnsureHostOccupancyMirror(binding);
            if (IsHostBinding(binding)) HostReceive(sender.m_SteamID, frame, binding);
            else GuestReceive(sender.m_SteamID, frame, binding);
        }

        private void HostReceive(ulong sender, DungeonEntryFrame frame, ActorOperationSessionBinding binding)
        {
            switch (frame.Kind)
            {
                case DungeonEntryKind.Request:
                    HostDecide(sender, frame, binding);
                    break;
                case DungeonEntryKind.Entered:
                    if (sender == frame.ActorSteamId)
                        approvals.Confirm(sender, frame.Attempt, frame.Level);
                    break;
                case DungeonEntryKind.FloorRow:
                    HostReceiveFloorRow(sender, frame, binding);
                    break;
                case DungeonEntryKind.FloorLive:
                    HostReceiveFloorLive(sender, frame, binding);
                    break;
                case DungeonEntryKind.Left:
                    if (sender != frame.ActorSteamId) return;
                    var actor = new DungeonOccupancyLedger.Actor(sender, binding.Epoch);
                    if (!DungeonOccupancyLedger.Shared.IsOccupant(sender, frame.Level) &&
                        !approvals.IsCurrent(sender, frame.Attempt, frame.Level)) return;
                    // A holder's row update may follow its leave. Keep the leave's holder for that one update.
                    ulong leavingHolder;
                    if (DungeonOccupancyLedger.Shared.TryGetHolder(frame.Level, binding.HostSteamId, out leavingHolder) &&
                        leavingHolder == sender)
                        floorRows.NoteHolderLeft(frame.Level, sender, frame.Attempt);
                    approvals.Remove(sender);
                    if (frame.Code == (byte)DungeonEntryLeaveReason.Death) DungeonOccupancyLedger.Shared.Die(actor);
                    else DungeonOccupancyLedger.Shared.Exit(actor, frame.Level);
                    break;
            }
        }

        // The host's rule for a floor row: an adoption when no record exists, else an update
        // of the adopted row. Only the holder (or the holder who just left) may send one.
        private void HostReceiveFloorRow(ulong sender, DungeonEntryFrame frame, ActorOperationSessionBinding binding)
        {
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            int level = frame.Level;
            if (save == null || frame.FloorRow == null ||
                !DungeonFloorRootAccess.TryGetCurrentRoot(game, out TextureDrawer dungeon)) return;
            if (!DungeonFloorRowSync.TryReadHostRow(save, level, out bool hostRowEmpty, out int hostSeed,
                    out int hostRandomCalls)) return;
            ulong holder;
            bool hasHolder = ledger.TryGetHolder(level, binding.HostSteamId, out holder);
            bool hostOnFloor = dungeon.dungeon_is_loaded_now && dungeon.cur_dungeon_preset != null &&
                dungeon.cur_dungeon_preset.dungeon_level == level;
            bool leftAsHolder = floorRows.LeftAsHolder(level, sender, frame.Attempt);
            DungeonFloorRowRefusal refusal = DungeonFloorRowHostRule.Decide(
                ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(sender, binding.Epoch)),
                frame.IsBoundTo(binding.LobbyId, binding.Epoch), frame.ActorSteamId == sender,
                sender, hasHolder ? holder : 0, leftAsHolder, hostOnFloor, hostRowEmpty,
                hostSeed, hostRandomCalls, frame.FloorRow.Reference);
            if (refusal != DungeonFloorRowRefusal.None) return;
            if (!DungeonFloorRowSync.TryWriteHostRow(save, frame.FloorRow)) return;
            if (leftAsHolder) floorRows.ForgetLeave(sender);
        }

        // The host admits a holder's live state (the holder is the sender, and the floor's reference is the
        // host's own) and relays the same frame to the floor's other occupants. A refused frame changes nothing.
        private void HostReceiveFloorLive(ulong sender, DungeonEntryFrame frame, ActorOperationSessionBinding binding)
        {
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            int level = frame.Level;
            ulong holder;
            bool hasHolder = ledger.TryGetHolder(level, binding.HostSteamId, out holder);
            DungeonFloorReference canonical = null;
            MainGame game = MainGame.me;
            if (game != null && game.save != null)
                DungeonRegistryState.TryCaptureFloorReference(game.save, level, out canonical);
            DungeonFloorLiveRefusal refusal = DungeonFloorLiveHostRule.Decide(
                ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(sender, binding.Epoch)),
                frame.IsBoundTo(binding.LobbyId, binding.Epoch), frame.ActorSteamId == sender,
                sender, hasHolder, holder, canonical, frame.FloorLive,
                liveBook.IsNewer(level, sender, frame.FloorLive.Sequence));
            if (refusal != DungeonFloorLiveRefusal.None)
            {
                Debug.Log("[DungeonFloorLive] host refused a live snapshot: " + refusal);
                return;
            }
            liveBook.Admit(sender, frame.FloorLive);
            // The host's floor drop registry follows the holder's snapshot: place and reservation (decision DX).
            CombatSync.Instance?.ApplyFloorLiveDrops(frame.FloorLive, sender);
            byte[] body;
            if (DungeonEntryCodec.TryEncode(frame, out body)) RelayLive(body, ledger, level, sender, binding);
        }

        // A guest keeps the host's relayed live state for the floor it stands on. Nothing is applied to the native floor.
        private void GuestReceiveFloorLive(DungeonEntryFrame frame, ActorOperationSessionBinding binding)
        {
            int level = frame.Level;
            ulong holder = frame.ActorSteamId;
            bool onFloor = DungeonOccupancyLedger.Shared.IsOccupant(binding.LocalActorSteamId, level);
            DungeonFloorLiveOccupantRefusal refusal = DungeonFloorLiveOccupantRule.Decide(true,
                frame.IsBoundTo(binding.LobbyId, binding.Epoch), onFloor, frame.FloorLive,
                liveBook.IsNewer(level, holder, frame.FloorLive.Sequence));
            if (refusal != DungeonFloorLiveOccupantRefusal.None)
            {
                Debug.Log("[DungeonFloorLive] occupant refused a relayed live snapshot: " + refusal);
                return;
            }
            liveBook.Admit(holder, frame.FloorLive);
            // d-floor3: the admitted snapshot reconciles this occupant's floor drops (counts, removals, replay requests).
            CombatSync.Instance?.ReconcileFloorMirror(frame.FloorLive, holder, binding.LocalActorSteamId);
        }

        // This machine's role on one floor (DungeonMirrorRole) and the floor's holder. Single-player and offline
        // give None, because there is no session binding.
        internal bool TryGetFloorRole(int level, out DungeonFloorRole role, out ulong holder)
        {
            role = DungeonFloorRole.None;
            holder = 0;
            if (!TryGetBinding(out ActorOperationSessionBinding binding)) return false;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            bool hasHolder = ledger.TryGetHolder(level, binding.HostSteamId, out holder);
            role = DungeonMirrorRole.Decide(true, ledger.IsOccupant(binding.LocalActorSteamId, level), hasHolder,
                holder, binding.LocalActorSteamId);
            return true;
        }

        // The latest live snapshot the book admitted for a floor, and the holder that sent it.
        internal bool TryGetLiveSnapshot(int level, out ulong holder, out DungeonFloorLiveSnapshot snapshot) =>
            liveBook.TryGet(level, out holder, out snapshot);

        // The holder's live state at the fixed rate. Only the floor's holder sends.
        private void TickLive(ActorOperationSessionBinding binding, DungeonOccupancyLedger ledger, int level, double now)
        {
            if (now < nextLiveAt || !IsLiveHolder(binding, ledger, level)) return;
            nextLiveAt = now + LiveIntervalSeconds;
            SendLive(binding, ledger, level);
        }

        // The holder's final state before it leaves (note CR). A machine that is not the holder sends nothing.
        private void SendLiveIfHolder(ActorOperationSessionBinding binding, DungeonOccupancyLedger ledger, int level)
        {
            if (IsLiveHolder(binding, ledger, level)) SendLive(binding, ledger, level);
        }

        private static bool IsLiveHolder(ActorOperationSessionBinding binding, DungeonOccupancyLedger ledger, int level)
        {
            ulong holder;
            return ledger.TryGetHolder(level, binding.HostSteamId, out holder) && holder == binding.LocalActorSteamId;
        }

        // Captures the floor and sends it: a guest to the host, and the host to the floor's other occupants.
        private void SendLive(ActorOperationSessionBinding binding, DungeonOccupancyLedger ledger, int level)
        {
            ulong sequence = liveSequence + 1;
            DungeonFloorLiveSnapshot live;
            if (!DungeonFloorLiveSync.TryCapture(level, sequence, out live)) return;
            DungeonEntryFrame frame;
            byte[] body;
            if (!DungeonEntryFrame.TryCreateFloorLive(binding.LobbyId, binding.Epoch, binding.LocalActorSteamId, live, out frame) ||
                !DungeonEntryCodec.TryEncode(frame, out body)) return;
            liveSequence = sequence;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null) return;
            if (!IsHostBinding(binding))
            {
                transport.SendDungeonEntryToHost(body);
                return;
            }
            liveBook.Admit(binding.LocalActorSteamId, live);
            RelayLive(body, ledger, level, binding.LocalActorSteamId, binding);
        }

        // Sends one encoded live frame to the floor's occupants, except the sender and the host.
        private static void RelayLive(byte[] body, DungeonOccupancyLedger ledger, int level, ulong sender,
            ActorOperationSessionBinding binding)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null) return;
            foreach (ulong recipient in DungeonFloorLiveRelay.Recipients(ledger.OccupantsOf(level), sender, binding.HostSteamId))
                transport.SendDungeonEntryToPeer(new CSteamID(recipient), body);
        }

        private void HostDecide(ulong sender, DungeonEntryFrame frame, ActorOperationSessionBinding binding)
        {
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            bool admitted = ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(sender, binding.Epoch));
            bool actorMatches = frame.ActorSteamId == sender;
            int level = frame.Level;
            DungeonFloorReference canonical = null;
            Func<int, bool> completed = _ => false;
            bool unlock = false;
            MainGame game = MainGame.me;
            if (game != null && game.save != null)
            {
                if (DungeonRegistryState.TryCapture(game.save, out DungeonRegistryCapture capture))
                {
                    capture.TryFloorReference(level, out canonical);
                    completed = capture.IsFloorCompleted;
                }
                unlock = game.player != null && game.player.GetParamInt(
                    "dungeon_unlocked_" + DungeonEntryProgress.UnlockGatedLevel.ToString()) != 0;
            }

            DungeonEntryRefusal refusal = DungeonEntryHostRule.Decide(admitted, frame.IsBoundTo(binding.LobbyId, binding.Epoch), actorMatches,
                approvals.Has(sender), level, frame.Reference, canonical, completed, unlock);
            if (refusal == DungeonEntryRefusal.None &&
                (!approvals.Approve(sender, frame.Attempt, level, Time.realtimeSinceStartup) ||
                 !ledger.Enter(new DungeonOccupancyLedger.Actor(sender, binding.Epoch), level)))
            {
                approvals.Remove(sender);
                refusal = DungeonEntryRefusal.HostBusy;
            }
            SendDecision(sender, binding, frame.Attempt, level, refusal);
        }

        private void GuestReceive(ulong sender, DungeonEntryFrame frame, ActorOperationSessionBinding binding)
        {
            if (sender != binding.HostSteamId) return;
            switch (frame.Kind)
            {
                case DungeonEntryKind.Decision:
                    if (frame.ActorSteamId != binding.LocalActorSteamId) return;
                    if (!guest.OnDecision(true, frame.Attempt, frame.Level, (DungeonEntryRefusal)frame.Code,
                            Time.realtimeSinceStartup)) return;
                    if (guest.Phase != DungeonEntryPhase.Approved) return;
                    guest.Prepare(Time.realtimeSinceStartup);
                    if (!DungeonPickerTransition.RunApproved(frame.Level))
                    {
                        uint attempt = guest.Attempt;
                        if (guest.Leave()) SendLeft(binding, SteamP2PManager.Instance, attempt, frame.Level,
                            DungeonEntryLeaveReason.Abandoned);
                    }
                    break;
                case DungeonEntryKind.FloorLive:
                    GuestReceiveFloorLive(frame, binding);
                    break;
                case DungeonEntryKind.Occupancy:
                    var entries = new List<DungeonOccupancyLedger.OccupancyEntry>(frame.Occupants.Count);
                    foreach (DungeonEntryOccupant item in frame.Occupants)
                        entries.Add(new DungeonOccupancyLedger.OccupancyEntry(item.SteamId, item.Level,
                            item.HolderSteamId, item.HolderGeneration));
                    DungeonOccupancyLedger.Shared.ApplyHostOccupancy(entries, binding.HostSteamId,
                        binding.Epoch, frame.OccupancyRevision);
                    break;
            }
        }

        private void SendDecision(ulong target, ActorOperationSessionBinding binding, uint attempt, int level,
            DungeonEntryRefusal refusal)
        {
            DungeonEntryFrame frame;
            byte[] body;
            if (DungeonEntryFrame.TryCreateDecision(binding.LobbyId, binding.Epoch, target, attempt, level,
                    refusal, out frame) && DungeonEntryCodec.TryEncode(frame, out body))
                SteamP2PManager.Instance?.SendDungeonEntryToPeer(new CSteamID(target), body);
        }

        // The holder's row, read from its own registry: an adoption after a fresh draw, or an update after a save.
        private void SendFloorRow(ActorOperationSessionBinding binding, uint attempt, int level)
        {
            MainGame game = MainGame.me;
            DungeonEntryFloorRow row;
            if (game?.save == null || !DungeonFloorRowSync.TryCaptureOwnRow(game.save, level, out row)) return;
            DungeonEntryFrame frame;
            byte[] body;
            if (!DungeonEntryFrame.TryCreateFloorRow(binding.LobbyId, binding.Epoch, binding.LocalActorSteamId,
                    attempt, row, out frame) || !DungeonEntryCodec.TryEncode(frame, out body)) return;
            SteamP2PManager.Instance?.SendDungeonEntryToHost(body);
        }

        private bool SendLeft(ActorOperationSessionBinding binding, SteamP2PManager transport, uint attempt,
            int level, DungeonEntryLeaveReason reason)
        {
            if (binding == null || transport == null || !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                !TryGetBinding(out ActorOperationSessionBinding current) || !ReferenceEquals(binding, current)) return false;
            DungeonEntryFrame frame;
            byte[] body;
            if (!DungeonEntryFrame.TryCreateLeft(binding.LobbyId, binding.Epoch, binding.LocalActorSteamId,
                    attempt, level, reason, out frame) || !DungeonEntryCodec.TryEncode(frame, out body) ||
                !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                !TryGetBinding(out current) || !ReferenceEquals(binding, current)) return false;
            bool admitted = transport.SendDungeonEntryToHost(body);
            return admitted && ReferenceEquals(transport, SteamP2PManager.Instance) &&
                TryGetBinding(out current) && ReferenceEquals(binding, current);
        }

        private bool SendOccupancy(ActorOperationSessionBinding binding, DungeonOccupancyLedger ledger)
        {
            List<DungeonOccupancyLedger.OccupancyEntry> snapshot = ledger.Snapshot(binding.HostSteamId);
            var occupants = new List<DungeonEntryOccupant>(snapshot.Count);
            foreach (DungeonOccupancyLedger.OccupancyEntry item in snapshot)
                occupants.Add(new DungeonEntryOccupant(item.SteamId, item.Level, item.HolderSteamId,
                    item.HolderGeneration));
            DungeonEntryFrame frame;
            byte[] body;
            if (!DungeonEntryFrame.TryCreateOccupancy(binding.LobbyId, binding.Epoch, ledger.Revision, occupants, out frame) ||
                !DungeonEntryCodec.TryEncode(frame, out body)) return false;
            return SteamP2PManager.Instance?.BroadcastDungeonEntry(body) == true;
        }

        private static void AdmitMembers(ActorOperationSessionBinding binding, DungeonOccupancyLedger ledger)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby) return;
            CSteamID lobbyId = lobby.CurrentLobbyID;
            int count = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i);
                if (member != CSteamID.Nil) ledger.Admit(member.m_SteamID, binding.Epoch);
            }
        }

        private uint NextAttempt()
        {
            lastAttempt = lastAttempt == uint.MaxValue ? 1u : lastAttempt + 1u;
            return lastAttempt;
        }

        private static bool IsHostBinding(ActorOperationSessionBinding binding) =>
            binding.Role == ActorOperationSessionRole.Host;

        private void EnsureHostOccupancyMirror(ActorOperationSessionBinding binding)
        {
            if (binding == null || IsHostBinding(binding)) return;
            if (occupancyMirrorHost == binding.HostSteamId && occupancyMirrorEpoch == binding.Epoch) return;
            if (!DungeonOccupancyLedger.Shared.BeginHostOccupancyMirror(binding.HostSteamId, binding.Epoch)) return;
            occupancyMirrorHost = binding.HostSteamId;
            occupancyMirrorEpoch = binding.Epoch;
        }

        private static bool TryGetBinding(out ActorOperationSessionBinding binding)
        {
            binding = null;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !MainGame.game_started || OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true)
                return false;
            if (!transport.TryGetStateReceiverSession(out binding) || binding == null) return false;
            return binding.LobbyId != 0 && binding.Epoch != 0 && binding.LocalActorSteamId != 0;
        }
    }
}
