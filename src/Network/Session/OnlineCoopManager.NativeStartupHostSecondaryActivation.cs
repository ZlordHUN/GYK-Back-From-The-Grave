using System;
using System.Collections.Generic;
using System.Threading;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The exact secondary avatar rows created while one native host
    /// activation is still awaiting its receipt. A journal is bound to one
    /// activation claim and one store; it cannot release another activation's
    /// record or a later object filed under the same peer key.
    /// </summary>
    internal sealed class NativeStartupHostSecondaryRecordJournal<TRecord>
        where TRecord : class
    {
        private readonly struct Entry
        {
            internal readonly PeerSessionKey Key;
            internal readonly TRecord Record;

            internal Entry(PeerSessionKey key, TRecord record)
            {
                Key = key;
                Record = record;
            }
        }

        private readonly List<Entry> entries = new List<Entry>();

        internal NativeStartupHostSecondaryRecordJournal(object ownerClaim,
            PeerAvatarRecordStore<TRecord> store)
        {
            OwnerClaim = ownerClaim ?? throw new ArgumentNullException(
                nameof(ownerClaim));
            Store = store ?? throw new ArgumentNullException(nameof(store));
        }

        internal object OwnerClaim { get; }
        internal PeerAvatarRecordStore<TRecord> Store { get; }

        internal bool TrackCandidate(object ownerClaim,
            PeerAvatarRecordStore<TRecord> store, PeerSessionKey key,
            TRecord record)
        {
            if (!ReferenceEquals(ownerClaim, OwnerClaim) ||
                !ReferenceEquals(store, Store) || !key.IsValid ||
                record == null)
                return false;

            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Key == key &&
                    ReferenceEquals(entries[i].Record, record))
                    return true;
            }

            entries.Add(new Entry(key, record));
            return true;
        }

        /// <summary>
        /// Release only rows still held by this exact store as the exact
        /// objects this activation created. Current actor admission is not a
        /// precondition for retiring an old row: its captured key/object is
        /// the ownership proof, while the store's compare-and-release keeps a
        /// successor at the same Steam ID untouched. The claim and store are
        /// rechecked around every callback-capable release.
        /// </summary>
        internal int Rollback(Func<bool> stillOwnsClaim,
            Func<PeerAvatarRecordStore<TRecord>> currentStore,
            PeerRecordReleaseReason reason)
        {
            if (stillOwnsClaim == null)
                throw new ArgumentNullException(nameof(stillOwnsClaim));
            if (currentStore == null)
                throw new ArgumentNullException(nameof(currentStore));
            PeerRecordReleaseReasons.Require(reason, nameof(reason));

            int released = 0;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (!stillOwnsClaim())
                    break;

                PeerAvatarRecordStore<TRecord> store = currentStore();
                if (!ReferenceEquals(store, Store))
                    break;

                Entry entry = entries[i];
                if (!Store.IsHeld(entry.Key, entry.Record))
                    continue;

                // IsHeld is deliberately a store/key/reference check. Recheck
                // the claim and exact store after it, then rely on the
                // store's own expected-record overload for the mutation.
                if (!stillOwnsClaim() ||
                    !ReferenceEquals(currentStore(), Store) ||
                    !Store.IsHeld(entry.Key, entry.Record))
                    continue;

                try
                {
                    if (Store.Release(entry.Key, entry.Record, reason))
                        released++;
                }
                catch (Exception)
                {
                    // The table commits removal before invoking its teardown
                    // callback. Do not let a teardown fault suppress later
                    // exact entries or the original activation failure.
                }

                // Release invokes teardown callbacks. A callback can replace
                // this operation or its store, so the next loop iteration
                // must revalidate before touching another row.
                if (!stillOwnsClaim() ||
                    !ReferenceEquals(currentStore(), Store))
                    break;
            }

            return released;
        }

        internal void Forget()
        {
            entries.Clear();
        }
    }

    public partial class OnlineCoopManager
    {
        private sealed class RemotePeerCandidateAdmissionLease
        {
            internal RemotePeerCandidateAdmissionLease(
                PeerAvatarRecordStore<SecondaryRemotePeer> store,
                SecondaryRemotePeer candidate)
            {
                Store = store;
                Candidate = candidate;
            }

            internal PeerAvatarRecordStore<SecondaryRemotePeer> Store { get; }
            internal SecondaryRemotePeer Candidate { get; }
        }

        private sealed class SecondaryRosterRefreshLease
        {
            internal object Token;
            internal object ActivationClaim;
            internal NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer>
                Journal;
            internal PeerAvatarRecordStore<SecondaryRemotePeer> Store;
            internal SteamLobbyManager Lobby;
            internal CSteamID LobbyId;
            internal bool LobbyIsInLobby;
            internal bool LobbyIsHost;
            internal SteamP2PManager Transport;
            internal object WorldEntrySession;
            internal object WorldEntryAttempt;
            internal ulong WorldGenerationId;
            internal MainGame Game;
            internal GameSave Save;
            internal SaveSlotData SaveSlot;
            internal object WorldRoot;
            internal WorldGameObject WorldPlayer;
            internal PlayerComponent LocalPlayer;
            internal ulong SessionGeneration;
            internal bool ResolverSessionActive;
            internal bool IsOnlineEnabled;
            internal bool IsHost;
            internal bool GameStarted;
            internal PeerSessionKey SessionHostKey;
            internal PeerSessionKey SelectedPeerKey;
            internal CSteamID LocalSteamId;
        }

        private NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer>
            nativeStartupHostSecondaryRecordJournal;
        private object nativeStartupSecondaryRosterRefreshClaim;
        private RemotePeerCandidateAdmissionLease
            nativeStartupRemotePeerCandidateAdmission;

        private void EnableSecondaryRemotePeers()
        {
            nextSecondaryRosterRefreshAt = 0f;
            RefreshSecondaryRemoteRoster();
            CoopMod.Logger.LogWarning(
                "[MultiPeer] Experimental 3-4 player avatar support enabled");
        }

        private void RefreshSecondaryRemoteRoster()
        {
            object refreshClaim = new object();
            Interlocked.Exchange(
                ref nativeStartupSecondaryRosterRefreshClaim, refreshClaim);
            try
            {
                var lease = CaptureSecondaryRosterRefreshLease(refreshClaim);
                lease.LocalSteamId = SteamUser.GetSteamID();
                if (!IsSecondaryRosterRefreshCurrent(lease) ||
                    !lease.IsOnlineEnabled || lease.Lobby == null ||
                    !lease.Lobby.IsInLobby || lease.LobbyId == CSteamID.Nil)
                    return;

                if (!ReleaseStaleRemotePeerRecords(lease))
                    return;

                if (!TryCaptureSecondaryLobbyRoster(lease,
                        out HashSet<ulong> present))
                    return;

                // Count every non-local member in the captured lobby before
                // asking whether a record already exists. The old ordering
                // skipped held records before adding their IDs to `present`,
                // so the sweep below treated a current secondary as departed.
                foreach (ulong steamId in present)
                {
                    if (!IsSecondaryRosterRefreshCurrent(lease))
                        return;

                    var member = new CSteamID(steamId);
                    if (lease.GameStarted &&
                        lease.Transport?.CanPeerParticipateInActiveWorld(
                            member) != true)
                    {
                        if (!IsSecondaryRosterRefreshCurrent(lease))
                            return;
                        continue;
                    }

                    if (!IsSecondaryRosterRefreshCurrent(lease))
                        return;

                    EnsureSecondaryRemotePeer(member, lease);
                    if (!IsSecondaryRosterRefreshCurrent(lease))
                        return;
                }

                // The Steam roster can change while native peer creation and
                // currentness callbacks run. A stale snapshot may add a peer
                // only if that actor was current at creation time, but it may
                // never sweep records based on an outdated roster.
                if (!TryCaptureSecondaryLobbyRoster(lease,
                        out HashSet<ulong> currentRoster) ||
                    !present.SetEquals(currentRoster) ||
                    !IsSecondaryRosterRefreshCurrent(lease))
                    return;

                IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> rows =
                    lease.Store.SnapshotOrdered();
                for (int i = 0; i < rows.Count; i++)
                {
                    PeerSessionRecordEntry<SecondaryRemotePeer> entry = rows[i];
                    if (entry.Key == lease.Store.SelectedKey ||
                        present.Contains(entry.Key.SteamId))
                        continue;

                    // Re-read the complete roster and the exact operation
                    // stamp immediately before each release. Any callback
                    // replacement or membership change aborts the old sweep.
                    if (!TryCaptureSecondaryLobbyRoster(lease,
                            out currentRoster) ||
                        !present.SetEquals(currentRoster) ||
                        !IsSecondaryRosterRefreshCurrent(lease))
                        return;

                    if (entry.Key == lease.Store.SelectedKey ||
                        !lease.Store.IsHeld(entry.Key, entry.Record))
                        continue;

                    lease.Store.Release(entry.Key, entry.Record,
                        PeerRecordReleaseReason.PeerLeft);
                    if (!IsSecondaryRosterRefreshCurrent(lease))
                        return;
                }
            }
            finally
            {
                Interlocked.CompareExchange(
                    ref nativeStartupSecondaryRosterRefreshClaim, null,
                    refreshClaim);
            }
        }

        private SecondaryRosterRefreshLease CaptureSecondaryRosterRefreshLease(
            object refreshClaim)
        {
            MainGame game = MainGame.me;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            return new SecondaryRosterRefreshLease
            {
                Token = refreshClaim,
                ActivationClaim = nativeStartupHostActivationClaim,
                Journal = nativeStartupHostSecondaryRecordJournal,
                Store = remotePeerRecords,
                Lobby = lobby,
                LobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil,
                LobbyIsInLobby = lobby?.IsInLobby == true,
                LobbyIsHost = lobby?.IsHost == true,
                Transport = transport,
                WorldEntrySession = transport?.WorldEntryAdmissionSession,
                WorldEntryAttempt = transport?.ActiveWorldEntryAttempt,
                WorldGenerationId = transport?.ActiveWorldGenerationId ?? 0UL,
                Game = game,
                Save = game?.save,
                SaveSlot = game?.save_slot,
                WorldRoot = game?.world_root,
                WorldPlayer = game?.player,
                LocalPlayer = localPlayer,
                SessionGeneration = SteamIdCharacterResolver.SessionGeneration,
                ResolverSessionActive = SteamIdCharacterResolver.IsSessionActive,
                IsOnlineEnabled = IsOnlineCoopEnabled,
                IsHost = IsHost,
                GameStarted = MainGame.game_started,
                SessionHostKey = sessionHostKey,
                SelectedPeerKey = remotePeerRecords?.SelectedKey ??
                    default(PeerSessionKey)
            };
        }

        private bool IsSecondaryRosterRefreshCurrent(
            SecondaryRosterRefreshLease lease)
        {
            if (lease == null)
                return false;

            // Steam identity can be a callback boundary. Read all singleton
            // references after it so a replacement during that query is not
            // compared against cached pre-callback values.
            CSteamID localSteamId = SteamUser.GetSteamID();
            MainGame game = MainGame.me;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            return ReferenceEquals(OnlineCoopManager.Instance, this) &&
                   ReferenceEquals(nativeStartupSecondaryRosterRefreshClaim,
                       lease.Token) &&
                   ReferenceEquals(remotePeerRecords, lease.Store) &&
                   ReferenceEquals(nativeStartupHostActivationClaim,
                       lease.ActivationClaim) &&
                   ReferenceEquals(nativeStartupHostSecondaryRecordJournal,
                       lease.Journal) &&
                   ReferenceEquals(lobby, lease.Lobby) &&
                   lobby?.CurrentLobbyID == lease.LobbyId &&
                   (lobby?.IsInLobby == true) == lease.LobbyIsInLobby &&
                   (lobby?.IsHost == true) == lease.LobbyIsHost &&
                   ReferenceEquals(transport, lease.Transport) &&
                   ReferenceEquals(transport?.WorldEntryAdmissionSession,
                       lease.WorldEntrySession) &&
                   ReferenceEquals(transport?.ActiveWorldEntryAttempt,
                       lease.WorldEntryAttempt) &&
                   (transport?.ActiveWorldGenerationId ?? 0UL) ==
                       lease.WorldGenerationId &&
                   ReferenceEquals(game, lease.Game) &&
                   ReferenceEquals(game?.save, lease.Save) &&
                   ReferenceEquals(game?.save_slot, lease.SaveSlot) &&
                   ReferenceEquals(game?.world_root, lease.WorldRoot) &&
                   ReferenceEquals(game?.player, lease.WorldPlayer) &&
                   ReferenceEquals(localPlayer, lease.LocalPlayer) &&
                   SteamIdCharacterResolver.SessionGeneration ==
                       lease.SessionGeneration &&
                   SteamIdCharacterResolver.IsSessionActive ==
                       lease.ResolverSessionActive &&
                   IsOnlineCoopEnabled == lease.IsOnlineEnabled &&
                   IsHost == lease.IsHost &&
                   MainGame.game_started == lease.GameStarted &&
                   sessionHostKey == lease.SessionHostKey &&
                   (remotePeerRecords?.SelectedKey ??
                       default(PeerSessionKey)) == lease.SelectedPeerKey &&
                   localSteamId == lease.LocalSteamId;
        }

        private bool TryCaptureSecondaryLobbyRoster(
            SecondaryRosterRefreshLease lease,
            out HashSet<ulong> present)
        {
            present = new HashSet<ulong>();
            if (!IsSecondaryRosterRefreshCurrent(lease) ||
                lease.Lobby == null || !lease.Lobby.IsInLobby ||
                lease.LobbyId == CSteamID.Nil)
                return false;

            int count = SteamMatchmaking.GetNumLobbyMembers(lease.LobbyId);
            if (!IsSecondaryRosterRefreshCurrent(lease))
                return false;

            for (int i = 0; i < count; i++)
            {
                CSteamID member =
                    SteamMatchmaking.GetLobbyMemberByIndex(lease.LobbyId, i);
                if (!IsSecondaryRosterRefreshCurrent(lease))
                    return false;
                if (member != CSteamID.Nil && member != lease.LocalSteamId)
                    present.Add(member.m_SteamID);
            }

            return IsSecondaryRosterRefreshCurrent(lease);
        }

        private bool ReleaseStaleRemotePeerRecords(
            SecondaryRosterRefreshLease lease)
        {
            if (lease?.Store == null)
                return false;

            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> rows =
                lease.Store.SnapshotOrdered();
            for (int i = 0; i < rows.Count; i++)
            {
                PeerSessionRecordEntry<SecondaryRemotePeer> entry = rows[i];
                if (!IsSecondaryRosterRefreshCurrent(lease))
                    return false;

                bool worldCurrent = entry.Record != null &&
                    entry.Record.Key == entry.Key &&
                    IsRemotePeerRecordWorldCurrent(entry.Record);
                if (!IsSecondaryRosterRefreshCurrent(lease))
                    return false;

                bool actorCurrent = worldCurrent &&
                    lease.Store.IsCurrent(entry.Key, entry.Record);
                if (!IsSecondaryRosterRefreshCurrent(lease))
                    return false;

                if (worldCurrent && actorCurrent)
                    continue;

                if (!lease.Store.IsHeld(entry.Key, entry.Record))
                    continue;

                lease.Store.Release(entry.Key, entry.Record,
                    worldCurrent
                        ? PeerRecordReleaseReason.AdmissionChanged
                        : PeerRecordReleaseReason.Load);
                if (!IsSecondaryRosterRefreshCurrent(lease))
                    return false;
            }

            return IsSecondaryRosterRefreshCurrent(lease);
        }

        private bool TryGetRemotePeerRecord(ulong steamId,
            out PeerSessionKey key, out SecondaryRemotePeer record)
        {
            PeerAvatarRecordStore<SecondaryRemotePeer> store = remotePeerRecords;
            if (IsRemotePeerCandidateAdmissionFree() && store != null &&
                store.TryGetBySteamId(steamId, out key, out record) &&
                ReferenceEquals(store, remotePeerRecords) &&
                IsRemotePeerCandidateAdmissionFree())
                return true;

            key = default(PeerSessionKey);
            record = null;
            return false;
        }

        private bool TryEnsureRemotePeerRecord(CSteamID peer,
            string boundary, out SecondaryRemotePeer record)
        {
            return TryEnsureRemotePeerRecord(peer, boundary, null,
                out record);
        }

        private bool TryEnsureRemotePeerRecord(CSteamID peer,
            string boundary, SecondaryRosterRefreshLease rosterLease,
            out SecondaryRemotePeer record)
        {
            record = null;
            PeerAvatarRecordStore<SecondaryRemotePeer> store = remotePeerRecords;
            object activationClaim = nativeStartupHostActivationClaim;
            NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer> journal =
                nativeStartupHostSecondaryRecordJournal;
            if (!IsRemotePeerCandidateAdmissionFree() ||
                rosterLease != null &&
                    !IsSecondaryRosterRefreshCurrent(rosterLease))
                return false;
            bool journaledActivation = journal != null &&
                ReferenceEquals(journal.OwnerClaim, activationClaim) &&
                ReferenceEquals(journal.Store, store);

            if (store == null || peer == CSteamID.Nil)
                return false;

            CSteamID localSteamId = rosterLease?.LocalSteamId ??
                SteamUser.GetSteamID();
            if (peer == localSteamId ||
                !IsRemotePeerCandidateAdmissionFree() ||
                !IsRemotePeerRecordOperationCurrent(
                    store, activationClaim, journal) ||
                rosterLease != null &&
                    !IsSecondaryRosterRefreshCurrent(rosterLease))
                return false;

            if (store.TryGetBySteamId(peer.m_SteamID,
                    out PeerSessionKey existingKey,
                    out SecondaryRemotePeer existing))
            {
                // Existing rows are never claimed by this operation. The
                // currentness query above can re-enter the manager; accept the
                // row only when this exact operation/store still owns the
                // boundary and the same object remains held.
                if (IsRemotePeerRecordOperationCurrent(
                        store, activationClaim, journal) &&
                    IsRemotePeerCandidateAdmissionFree() &&
                    (rosterLease == null ||
                     IsSecondaryRosterRefreshCurrent(rosterLease)) &&
                    store.IsHeld(existingKey, existing))
                {
                    record = existing;
                    return true;
                }
                record = null;
                return false;
            }

            if (!IsRemotePeerRecordOperationCurrent(
                    store, activationClaim, journal) ||
                !IsRemotePeerCandidateAdmissionFree() ||
                rosterLease != null &&
                    !IsSecondaryRosterRefreshCurrent(rosterLease))
                return false;

            SecondaryRemotePeer candidate = null;
            if (!TryCreateRemotePeerRecord(peer, boundary,
                    out candidate))
                return false;

            // Creation validates actor/session/world boundaries and can run
            // callbacks. Never switch to a successor store or claim after it.
            if (!ReferenceEquals(store, remotePeerRecords) ||
                !ReferenceEquals(activationClaim,
                    nativeStartupHostActivationClaim) ||
                !ReferenceEquals(journal,
                    nativeStartupHostSecondaryRecordJournal) ||
                !IsRemotePeerCandidateAdmissionFree() ||
                rosterLease != null &&
                    !IsSecondaryRosterRefreshCurrent(rosterLease))
                return false;

            // Reserve the exact newly-created object before it is offered to
            // the store. A Current() callback can retire this activation after
            // insertion but before TryAdd reports success; the reservation
            // keeps a reentrant replacement from adopting that in-flight row,
            // allowing exact compare-release after the activation claim retires.
            var candidateLease = new RemotePeerCandidateAdmissionLease(
                store, candidate);
            if (Interlocked.CompareExchange(
                    ref nativeStartupRemotePeerCandidateAdmission,
                    candidateLease, null) != null)
                return false;

            bool committed = false;
            try
            {
                // The activation journal covers later rollback; this separate
                // in-flight lease covers receipt retirement reentered from
                // the store's post-insertion actor-currentness callback.
                if (journaledActivation && !journal.TrackCandidate(
                        activationClaim, store, candidate.Key, candidate))
                    return false;

                bool added = store.TryAdd(candidate,
                    out PeerRecordAddResult result);

                if (rosterLease != null &&
                    !IsSecondaryRosterRefreshCurrent(rosterLease))
                    return false;

                if (!added)
                {
                    if (result == PeerRecordAddResult.DuplicateSameIncarnation &&
                        IsRemotePeerRecordOperationCurrent(
                            store, activationClaim, journal) &&
                        store.TryGetBySteamId(peer.m_SteamID,
                            out existingKey, out existing) &&
                        IsRemotePeerRecordOperationCurrent(
                            store, activationClaim, journal) &&
                        store.IsHeld(existingKey, existing))
                    {
                        record = existing;
                        return true;
                    }

                    return false;
                }

                // Selection's TryAdd checks currentness both before and after
                // insertion. Either callback can throw, replace the world, or
                // retire the receipt. The lease blocks adoption until this
                // exact candidate commits or is compare-released.
                bool candidateCurrent = store.IsCurrent(
                    candidate.Key, candidate);

                if (!candidateCurrent ||
                    !IsRemotePeerRecordOperationCurrent(
                        store, activationClaim, journal) ||
                    !store.IsHeld(candidate.Key, candidate) ||
                    rosterLease != null &&
                        !IsSecondaryRosterRefreshCurrent(rosterLease))
                    return false;

                record = candidate;
                committed = true;
                return true;
            }
            finally
            {
                // Every callback after insertion—including the roster lease
                // checks immediately after TryAdd and IsCurrent—can throw or
                // retire its caller. Keep the candidate lease installed while
                // exact compare-release runs, and do so before allowing a
                // reentrant operation to acquire the candidate slot.
                if (!committed)
                    ReleaseUncommittedRemotePeerRecord(candidateLease);
                Interlocked.CompareExchange(
                    ref nativeStartupRemotePeerCandidateAdmission, null,
                    candidateLease);
            }
        }

        private bool IsRemotePeerRecordOperationCurrent(
            PeerAvatarRecordStore<SecondaryRemotePeer> store,
            object activationClaim,
            NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer> journal)
        {
            return ReferenceEquals(store, remotePeerRecords) &&
                   ReferenceEquals(activationClaim,
                       nativeStartupHostActivationClaim) &&
                   ReferenceEquals(journal,
                       nativeStartupHostSecondaryRecordJournal);
        }

        private bool IsRemotePeerCandidateAdmissionFree() =>
            Interlocked.CompareExchange(
                ref nativeStartupRemotePeerCandidateAdmission, null, null) == null;

        private void ReleaseUncommittedRemotePeerRecord(
            RemotePeerCandidateAdmissionLease candidateLease)
        {
            if (candidateLease == null || candidateLease.Store == null ||
                candidateLease.Candidate == null ||
                !ReferenceEquals(Interlocked.CompareExchange(
                    ref nativeStartupRemotePeerCandidateAdmission, null,
                    null), candidateLease))
                return;

            try
            {
                if (candidateLease.Store.IsHeld(candidateLease.Candidate.Key,
                        candidateLease.Candidate))
                    candidateLease.Store.Release(candidateLease.Candidate.Key,
                        candidateLease.Candidate,
                        PeerRecordReleaseReason.Cancelled);
            }
            catch (Exception)
            {
                // Preserve the admission/currentness failure that caused
                // cleanup. The table removes the exact holding before calling
                // teardown, so a callback fault cannot leave it filed.
            }
        }

        private void EnsureSecondaryRemotePeer(CSteamID steamID) =>
            EnsureSecondaryRemotePeer(steamID, null);

        private void EnsureSecondaryRemotePeer(CSteamID steamID,
            SecondaryRosterRefreshLease rosterLease)
        {
            PeerAvatarRecordStore<SecondaryRemotePeer> store = remotePeerRecords;
            object activationClaim = nativeStartupHostActivationClaim;
            NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer> journal =
                nativeStartupHostSecondaryRecordJournal;
            CSteamID localSteamId = rosterLease?.LocalSteamId ??
                SteamUser.GetSteamID();
            if (rosterLease != null &&
                !IsSecondaryRosterRefreshCurrent(rosterLease))
                return;
            bool currentMember = IsCurrentLobbyMember(steamID);
            if (rosterLease != null &&
                !IsSecondaryRosterRefreshCurrent(rosterLease))
                return;
            bool participatesInWorld = !MainGame.game_started ||
                SteamP2PManager.Instance?.CanPeerParticipateInActiveWorld(
                    steamID) == true;
            if (rosterLease != null &&
                !IsSecondaryRosterRefreshCurrent(rosterLease))
                return;
            if (!IsOnlineCoopEnabled || steamID == CSteamID.Nil ||
                steamID == localSteamId ||
                store?.SelectedKey.SteamId == steamID.m_SteamID ||
                !currentMember || MainGame.me?.player == null ||
                !participatesInWorld)
                return;

            if (!ReferenceEquals(store, remotePeerRecords) ||
                !ReferenceEquals(activationClaim,
                    nativeStartupHostActivationClaim) ||
                !ReferenceEquals(journal,
                    nativeStartupHostSecondaryRecordJournal) ||
                rosterLease != null &&
                    !IsSecondaryRosterRefreshCurrent(rosterLease))
                return;

            if (!TryEnsureRemotePeerRecord(steamID,
                    "secondary presentation spawn", rosterLease,
                    out SecondaryRemotePeer peer))
                return;

            if (!ReferenceEquals(store, remotePeerRecords) ||
                !ReferenceEquals(activationClaim,
                    nativeStartupHostActivationClaim) ||
                !ReferenceEquals(journal,
                    nativeStartupHostSecondaryRecordJournal) ||
                rosterLease != null &&
                    !IsSecondaryRosterRefreshCurrent(rosterLease))
                return;

            if (peer.Player == null)
                SpawnSecondaryRemotePeer(peer,
                    System.Math.Max(2, store.Count + 1));
        }

        private void RollbackNativeStartupHostSecondaryRecords(
            object operationClaim)
        {
            NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer> journal =
                nativeStartupHostSecondaryRecordJournal;
            if (operationClaim == null || journal == null ||
                !ReferenceEquals(journal.OwnerClaim, operationClaim) ||
                !ReferenceEquals(nativeStartupHostActivationClaim,
                    operationClaim))
                return;

            try
            {
                journal.Rollback(
                    () => ReferenceEquals(nativeStartupHostActivationClaim,
                        operationClaim),
                    () => remotePeerRecords,
                    PeerRecordReleaseReason.Cancelled);
            }
            finally
            {
                if (ReferenceEquals(nativeStartupHostActivationClaim,
                        operationClaim) &&
                    ReferenceEquals(nativeStartupHostSecondaryRecordJournal,
                        journal))
                {
                    nativeStartupHostSecondaryRecordJournal = null;
                    journal.Forget();
                }
            }
        }

        private void CommitNativeStartupHostSecondaryRecords(
            object operationClaim)
        {
            NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer> journal =
                nativeStartupHostSecondaryRecordJournal;
            if (journal == null ||
                !ReferenceEquals(journal.OwnerClaim, operationClaim) ||
                !ReferenceEquals(nativeStartupHostActivationClaim,
                    operationClaim) ||
                !ReferenceEquals(nativeStartupHostSecondaryRecordJournal,
                    journal))
                return;

            nativeStartupHostSecondaryRecordJournal = null;
            journal.Forget();
        }
    }
}
