using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Host-authoritative campaign player-identification colours. On a character's
    /// first admission to a campaign the host keeps one unused palette entry (its
    /// stored claim when available, otherwise a random free hue), replicates the
    /// complete assignment to every admitted peer and writes the campaign's
    /// Steam-ID-keyed record. Presentation is a live session-runtime projection in
    /// <see cref="PlayerIdentificationColors"/>; it is never a persistence source.
    /// </summary>
    public sealed class PlayerIdentificationColorSync : SyncBehaviour
    {
        public static PlayerIdentificationColorSync Instance =>
            GetInstance<PlayerIdentificationColorSync>();

        private const float ReconcileSeconds = 1f;
        private const float ClaimRequestSeconds = 1f;
        private const float ClaimRetrySeconds = 1.5f;
        private const int MaxClaimAttempts = 8;
        private const int MaxClaimRequestsPerPeer = 8;
        private const float ClaimGraceSeconds = 3f;
        private const float RecordWriteRetrySeconds = 2f;
        private const float RecordWriteRetryLogSeconds = 30f;
        private const float SelfTagRetrySeconds = 2f;

        protected override string LogPrefix => "[PlayerColors]";

        private sealed class ClaimNegotiation
        {
            public float FirstSeenAt;
            public bool ClaimReceived;
            public bool HasClaim;
            public int ClaimIndex = -1;
            public int ClaimRequestsSent;
            public float NextClaimRequestAt;
        }

        private readonly Dictionary<ulong, ClaimNegotiation> negotiations =
            new Dictionary<ulong, ClaimNegotiation>();
        private readonly HashSet<ulong> campaignRecordIds = new HashSet<ulong>();
        private readonly List<ulong> activeRoster = new List<ulong>(8);
        private readonly List<ulong> deferredRoster = new List<ulong>(8);
        private readonly Dictionary<ulong, int> claimsBuffer =
            new Dictionary<ulong, int>();

        private PlayerIdentificationCampaignState campaign;
        private System.Random random = new System.Random();
        private string recordPath = string.Empty;
        private string resolvedSlot = string.Empty;
        private bool identityResolved;
        private bool recordLoaded;
        private bool recordWritable;
        private bool hostDirty;
        private bool forceBroadcast;
        private float nextReconcileAt;
        private float nextRecordWriteAt;
        private float nextRecordWriteLogAt;
        private string lastBroadcastSignature = string.Empty;
        private int localClaimIndex = -1;
        private int localClaimAttempts;
        private float nextLocalClaimAt;
        private GameObject selfNameTag;
        private WorldGameObject selfNameTagPlayer;
        private float nextSelfTagAttemptAt;

        protected override void SubscribeEvents()
        {
            // Identification traffic arrives through the opcode dispatcher, not
            // through a transport event. There is nothing to subscribe to.
        }

        protected override void UnsubscribeEvents()
        {
        }

        protected override void OnSyncEnabled()
        {
            ResetSessionState();
            RandomizeSource();
            nextReconcileAt = 0f;
            if (IsHost)
            {
                LogInfo("Host identification control enabled");
            }
            else
            {
                RefreshLocalClaimFromProfile();
                localClaimAttempts = 0;
                nextLocalClaimAt = 0f;
                LogInfo("Client identification control enabled");
            }
        }

        protected override void OnSyncDisabled()
        {
            DestroySelfTag();
            PlayerIdentificationColors.Clear();
            NameTagManager.RefreshIdentificationColors();
            ResetSessionState();
        }

        private void ResetSessionState()
        {
            negotiations.Clear();
            campaignRecordIds.Clear();
            campaign = null;
            recordPath = string.Empty;
            resolvedSlot = string.Empty;
            identityResolved = false;
            recordLoaded = false;
            recordWritable = false;
            hostDirty = false;
            forceBroadcast = false;
            lastBroadcastSignature = string.Empty;
            localClaimIndex = -1;
            localClaimAttempts = 0;
            nextLocalClaimAt = 0f;
            nextRecordWriteAt = 0f;
            nextRecordWriteLogAt = 0f;
        }

        private void RandomizeSource()
        {
            // Cosmetic allocation only; a deterministic sequence is not security
            // relevant, but a session-specific seed avoids echoing the same order
            // on every host launch.
            int seed = unchecked(Environment.TickCount * 397);
            seed ^= unchecked((int)SteamUser.GetSteamID().m_SteamID);
            random = new System.Random(seed);
        }

        private void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (IsSyncEnabled && IsOnline)
            {
                if (now < nextReconcileAt && !forceBroadcast)
                    return;
                nextReconcileAt = now + ReconcileSeconds;

                if (IsHost)
                    HostTick(now);
                else
                    ClientTick(now);
                return;
            }

            // A host is alone in its lobby until the first client is admitted;
            // the full online-coop session is not enabled yet. Keep the campaign
            // record and the host's own identification tag working in that window
            // so a lone host sees the same colour a later peer will receive.
            if (IsInSteamLobby() && SteamLobbyManager.Instance.IsHost)
            {
                if (now < nextReconcileAt)
                    return;
                nextReconcileAt = now + ReconcileSeconds;
                SoloLobbyTick(now);
                return;
            }

            DestroySelfTag();
            if (PlayerIdentificationColors.Count > 0)
            {
                PlayerIdentificationColors.Clear();
                NameTagManager.RefreshIdentificationColors();
            }
        }

        private static bool IsInSteamLobby()
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            return SteamManager.Initialized && lobby != null && lobby.IsInLobby &&
                lobby.CurrentLobbyID != CSteamID.Nil;
        }

        private void SoloLobbyTick(float now)
        {
            EnsureCampaignIdentity();
            BuildActiveRoster(activeRoster);
            if (campaign == null || activeRoster.Count > 1)
            {
                // No save identity yet, or the full session path owns the tag.
                RefreshSelfTag(now);
                return;
            }

            UpdateClaimNegotiations(now);
            BuildAllocationInputs(now);
            if (!campaign.TryReconcile(
                    activeRoster,
                    deferredRoster,
                    claimsBuffer,
                    NextRandomIndex,
                    out bool changed,
                    out PlayerIdentificationCampaignFailure failure))
            {
                LogThrottled($"Solo reconcile rejected ({failure})");
                RefreshSelfTag(now);
                return;
            }

            if (changed)
                hostDirty = true;
            RefreshHostPresentation();
            WriteRecordIfDirty(now);
            RefreshSelfTag(now);
        }

        private void RefreshSelfTag(float now)
        {
            bool hasLocalColor = TryGetLocalSteamId(out ulong localId) &&
                PlayerIdentificationColors.TryGetIndex(localId, out _);
            bool shouldShow = PlayerIdentificationPresencePolicy.ShouldShowSelfTag(
                IsInSteamLobby(),
                SteamLobbyManager.Instance?.IsHost == true,
                activeRoster.Count,
                MainGame.game_started,
                hasLocalColor);
            EnsureSelfTag(shouldShow, now);
        }

        private void EnsureSelfTag(bool shouldShow, float now)
        {
            if (!shouldShow)
            {
                DestroySelfTag();
                return;
            }

            WorldGameObject player = MainGame.me?.player;
            if (player == null || !MainGame.game_started ||
                !TryGetLocalSteamId(out ulong localId) ||
                !PlayerIdentificationColors.TryGetIndex(localId, out _))
            {
                // Never show an uncoloured or pre-spawn tag.
                DestroySelfTag();
                return;
            }
            if (selfNameTag != null && selfNameTagPlayer == player)
                return;

            DestroySelfTag();
            if (now < nextSelfTagAttemptAt)
                return;
            nextSelfTagAttemptAt = now + SelfTagRetrySeconds;

            selfNameTag = NameTagManager.CreateNameTag(
                player.gameObject,
                NameTagManager.GetSteamDisplayName(SteamUser.GetSteamID()),
                SteamUser.GetSteamID());
            selfNameTagPlayer = selfNameTag != null ? player : null;
            if (selfNameTag != null)
                LogInfo("Showing the lone host's identification name tag");
        }

        private void DestroySelfTag()
        {
            if (selfNameTag != null)
                NameTagManager.DestroyNameTag(selfNameTag);
            selfNameTag = null;
            selfNameTagPlayer = null;
        }

        // ─── Host ───────────────────────────────────────────────────────────

        private void HostTick(float now)
        {
            EnsureCampaignIdentity();

            BuildActiveRoster(activeRoster);
            if (campaign == null)
                return;

            UpdateClaimNegotiations(now);
            BuildAllocationInputs(now);

            if (!campaign.TryReconcile(
                    activeRoster,
                    deferredRoster,
                    claimsBuffer,
                    NextRandomIndex,
                    out bool changed,
                    out PlayerIdentificationCampaignFailure failure))
            {
                LogThrottled(
                    $"Reconcile rejected ({failure}); retaining the previous assignment");
                return;
            }

            if (changed)
            {
                hostDirty = true;
                if (TryGetLocalSteamId(out ulong localId) &&
                    campaign.TryGetIndex(localId, out int localIndex))
                {
                    LogInfo(
                        $"Assigned {activeRoster.Count} character colour(s); " +
                        $"local={PlayerIdentificationPalette.GetName(localIndex)}");
                }
            }

            RefreshHostPresentation();
            BroadcastAssignmentIfChanged();
            WriteRecordIfDirty(now);
            // The host shows its own tag only while no peer is admitted; a normal
            // multi-peer session keeps the established remote-tag-only view.
            RefreshSelfTag(now);
        }

        private void BuildAllocationInputs(float now)
        {
            claimsBuffer.Clear();
            deferredRoster.Clear();
            TryGetLocalSteamId(out ulong localId);
            for (int i = 0; i < activeRoster.Count; i++)
            {
                ulong steamId = activeRoster[i];
                bool hasNegotiation = negotiations.TryGetValue(
                    steamId, out ClaimNegotiation negotiation);
                PlayerIdentificationAllocationDecision decision =
                    PlayerIdentificationAllocationPolicy.Decide(
                        campaign.TryGetIndex(steamId, out _),
                        isLocalPlayer: steamId == localId,
                        hasNegotiation,
                        claimReceived: hasNegotiation && negotiation.ClaimReceived,
                        hasClaim: hasNegotiation && negotiation.HasClaim,
                        secondsSinceFirstSeen: hasNegotiation
                            ? now - negotiation.FirstSeenAt
                            : 0f,
                        claimGraceSeconds: ClaimGraceSeconds);

                if (decision == PlayerIdentificationAllocationDecision.UseStoredClaim)
                    claimsBuffer[steamId] = negotiation.ClaimIndex;
                else if (decision == PlayerIdentificationAllocationDecision.Defer)
                    deferredRoster.Add(steamId);
            }
        }

        private void UpdateClaimNegotiations(float now)
        {
            var stale = new List<ulong>();
            foreach (ulong peer in negotiations.Keys)
            {
                if (!Contains(activeRoster, peer))
                    stale.Add(peer);
            }
            for (int i = 0; i < stale.Count; i++)
                negotiations.Remove(stale[i]);

            for (int i = 0; i < activeRoster.Count; i++)
            {
                ulong steamId = activeRoster[i];
                if (IsLocalSteamId(steamId) ||
                    campaign.TryGetIndex(steamId, out _))
                {
                    continue;
                }

                if (!negotiations.TryGetValue(steamId, out ClaimNegotiation negotiation))
                {
                    negotiation = new ClaimNegotiation
                    {
                        FirstSeenAt = now,
                        NextClaimRequestAt = now
                    };
                    negotiations[steamId] = negotiation;
                }

                if (negotiation.ClaimReceived ||
                    negotiation.ClaimRequestsSent >= MaxClaimRequestsPerPeer ||
                    now < negotiation.NextClaimRequestAt)
                {
                    continue;
                }

                negotiation.ClaimRequestsSent++;
                negotiation.NextClaimRequestAt = now + ClaimRequestSeconds;
                SendClaimRequest(new CSteamID(steamId));
            }
        }

        private void RefreshHostPresentation()
        {
            List<PlayerIdentificationCampaignEntry> snapshot =
                BuildActiveSnapshot();
            PlayerIdentificationColors.ReplaceAll(snapshot);
            NameTagManager.RefreshIdentificationColors();
        }

        private List<PlayerIdentificationCampaignEntry> BuildActiveSnapshot()
        {
            var snapshot = new List<PlayerIdentificationCampaignEntry>(
                activeRoster.Count);
            for (int i = 0; i < activeRoster.Count; i++)
            {
                if (campaign.TryGetEntry(
                        activeRoster[i],
                        out PlayerIdentificationCampaignEntry entry))
                {
                    snapshot.Add(entry);
                }
            }
            return snapshot;
        }

        private void BroadcastAssignmentIfChanged()
        {
            List<PlayerIdentificationCampaignEntry> snapshot =
                BuildActiveSnapshot();
            var signature = new System.Text.StringBuilder(activeRoster.Count * 22);
            for (int i = 0; i < snapshot.Count; i++)
            {
                signature.Append(snapshot[i].SteamId);
                signature.Append(':');
                signature.Append(snapshot[i].ColorIndex);
                signature.Append(';');
            }

            string current = signature.ToString();
            if (!forceBroadcast && string.Equals(
                    current,
                    lastBroadcastSignature,
                    StringComparison.Ordinal))
            {
                return;
            }

            forceBroadcast = false;
            lastBroadcastSignature = current;
            if (snapshot.Count == 0)
                return;

            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null)
                return;

            byte[] body = PlayerIdentificationColorCodec.EncodeAssignment(snapshot);
            using (var writer = new MsgWriter(Op.PlayerIdentificationColor))
            {
                writer.WriteRaw(body);
                transport.BroadcastBinary(
                    writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
        }

        private int NextRandomIndex(int count)
        {
            if (count <= 0)
                return 0;
            return random.Next(count);
        }

        // ─── Client ─────────────────────────────────────────────────────────

        private void ClientTick(float now)
        {
            // Character restoration can finish after the host's grace window
            // and first assignment. Still report the newly restored claim once;
            // otherwise a slow save download permanently loses its stored hue.
            if (RefreshLocalClaimFromProfile())
            {
                SendLocalClaim();
                nextLocalClaimAt = now + ClaimRetrySeconds;
                return;
            }

            if (PlayerIdentificationColors.TryGetIndex(
                    SteamUser.GetSteamID().m_SteamID,
                    out int assigned))
            {
                // An unassigned/legacy profile may finish installing after the
                // host broadcast. Retain that already-authoritative assignment
                // for its next character save instead of persisting absence.
                if (CharacterIdentificationColor.TryCreate(assigned, out var color))
                    JoinerProfileManager.Instance?.ApplyAssignedIdentificationColor(color);
                return;
            }

            if (localClaimAttempts >= MaxClaimAttempts || now < nextLocalClaimAt)
                return;

            SendLocalClaim();
            nextLocalClaimAt = now + ClaimRetrySeconds;
        }

        private bool RefreshLocalClaimFromProfile()
        {
            JoinerProfileManager profiles = JoinerProfileManager.Instance;
            if (profiles != null &&
                profiles.TryGetStoredIdentificationColor(
                    out CharacterIdentificationColor stored))
            {
                if (localClaimIndex != stored.Index)
                {
                    localClaimIndex = stored.Index;
                    localClaimAttempts = 0;
                    nextLocalClaimAt = 0f;
                    return true;
                }
            }
            return false;
        }

        private void SendLocalClaim()
        {
            if (IsHost)
                return;

            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null)
                return;

            localClaimAttempts++;
            bool hasClaim = localClaimIndex >= 0;
            byte[] body = PlayerIdentificationColorCodec.EncodeClaim(
                hasClaim,
                hasClaim ? localClaimIndex : 0);
            using (var writer = new MsgWriter(Op.PlayerIdentificationColor))
            {
                writer.WriteRaw(body);
                transport.SendToHost(
                    writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
            LogInfo(
                localClaimAttempts == 1
                    ? "Reported stored character colour claim"
                    : $"Retried stored character colour claim ({localClaimAttempts})");
        }

        private void SendClaimRequest(CSteamID peer)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || peer == CSteamID.Nil)
                return;

            using (var writer = new MsgWriter(Op.PlayerIdentificationColor))
            {
                writer.WriteRaw(PlayerIdentificationColorCodec.EncodeClaimRequest());
                transport.SendBinary(
                    peer,
                    writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
        }

        // ─── Inbound ────────────────────────────────────────────────────────

        public void HandleMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!IsSyncEnabled || !IsOnline)
                return;

            int remaining = reader.Remaining;
            if (remaining <= 0 ||
                remaining > PlayerIdentificationColorCodec.MaxAssignmentBodyBytes)
            {
                LogThrottled($"Dropped invalid identification frame ({remaining} bytes)");
                return;
            }
            byte[] body = reader.ReadRawBytes(remaining);
            if (body == null || body.Length != remaining || reader.Remaining != 0)
                return;

            var kind = (PlayerIdentificationMessageKind)body[0];
            switch (kind)
            {
                case PlayerIdentificationMessageKind.Claim:
                    HandleClaim(senderID, body);
                    break;
                case PlayerIdentificationMessageKind.ClaimRequest:
                    HandleClaimRequest(senderID, body);
                    break;
                case PlayerIdentificationMessageKind.Assignment:
                    HandleAssignment(senderID, body);
                    break;
                default:
                    LogThrottled($"Ignored unknown identification message kind {body[0]}");
                    break;
            }
        }

        private void HandleClaim(CSteamID senderID, byte[] body)
        {
            if (!IsHost || senderID == CSteamID.Nil)
                return;
            if (!IsAdmittedPeer(senderID))
                return;
            if (!PlayerIdentificationColorCodec.TryDecodeClaim(
                    body, out bool hasColor, out int colorIndex))
            {
                LogThrottled("Rejected malformed colour claim");
                return;
            }
            if (campaign == null)
                return;

            if (!negotiations.TryGetValue(
                    senderID.m_SteamID,
                    out ClaimNegotiation negotiation))
            {
                negotiation = new ClaimNegotiation
                {
                    FirstSeenAt = Time.realtimeSinceStartup
                };
                negotiations[senderID.m_SteamID] = negotiation;
            }
            // Only a claim that changes the negotiation asks for a broadcast; the
            // same claim repeated sends nothing (S13i). The hue a player gets is
            // decided as before.
            bool claimChanged = !negotiation.ClaimReceived ||
                                negotiation.HasClaim != hasColor ||
                                negotiation.ClaimIndex != (hasColor ? colorIndex : -1);
            negotiation.ClaimReceived = true;
            negotiation.HasClaim = hasColor;
            negotiation.ClaimIndex = hasColor ? colorIndex : -1;
            negotiation.NextClaimRequestAt = float.MaxValue;
            if (claimChanged)
                forceBroadcast = true;

            if (campaign.TryGetIndex(senderID.m_SteamID, out _) &&
                campaignRecordIds.Contains(senderID.m_SteamID))
            {
                // The campaign record is authoritative; a claim can never reroll it.
                return;
            }
            if (!hasColor)
                return;

            // A character whose random hue was already chosen while its stored
            // claim was in flight recovers that claim when it is still free.
            if (campaign.TryReplaceColor(
                    senderID.m_SteamID,
                    colorIndex,
                    out bool replaced))
            {
                if (replaced)
                {
                    forceBroadcast = true;
                    hostDirty = true;
                    campaignRecordIds.Add(senderID.m_SteamID);
                    LogInfo(
                        $"Adopted stored claim " +
                        $"{PlayerIdentificationPalette.GetName(colorIndex)} for an " +
                        "admitted character");
                }
                return;
            }
        }

        private void HandleClaimRequest(CSteamID senderID, byte[] body)
        {
            if (IsHost)
                return;
            if (!IsExpectedHost(senderID))
                return;
            if (!PlayerIdentificationColorCodec.TryDecodeClaimRequest(body))
                return;

            RefreshLocalClaimFromProfile();
            localClaimAttempts = 0;
            nextLocalClaimAt = 0f;
            SendLocalClaim();
        }

        private void HandleAssignment(CSteamID senderID, byte[] body)
        {
            if (IsHost)
                return;
            if (!IsExpectedHost(senderID))
                return;
            if (!PlayerIdentificationColorCodec.TryDecodeAssignment(
                    body, out PlayerIdentificationCampaignEntry[] entries,
                    out string error))
            {
                LogThrottled($"Rejected malformed assignment: {error}");
                return;
            }
            if (!AllEntriesAreLobbyMembers(entries))
            {
                LogThrottled("Rejected assignment naming a non-member character");
                return;
            }

            PlayerIdentificationColors.ReplaceAll(entries);
            NameTagManager.RefreshIdentificationColors();

            ulong localId = SteamUser.GetSteamID().m_SteamID;
            if (!PlayerIdentificationColors.TryGetIndex(localId, out int assigned))
                return;

            localClaimAttempts = MaxClaimAttempts;
            if (localClaimIndex != assigned)
                localClaimIndex = assigned;

            if (CharacterIdentificationColor.TryCreate(assigned, out var color))
                JoinerProfileManager.Instance?.ApplyAssignedIdentificationColor(color);
            LogInfo(
                $"Applied canonical colour " +
                $"{PlayerIdentificationPalette.GetName(assigned)}");
        }

        private bool AllEntriesAreLobbyMembers(
            PlayerIdentificationCampaignEntry[] entries)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (entries == null || lobby == null || !lobby.IsInLobby ||
                lobby.CurrentLobbyID == CSteamID.Nil)
            {
                return false;
            }

            ulong localId = SteamUser.GetSteamID().m_SteamID;
            int memberCount = SteamMatchmaking.GetNumLobbyMembers(
                lobby.CurrentLobbyID);
            for (int i = 0; i < entries.Length; i++)
            {
                ulong steamId = entries[i].SteamId;
                if (steamId == localId)
                    continue;

                bool found = false;
                for (int m = 0; m < memberCount; m++)
                {
                    if (SteamMatchmaking.GetLobbyMemberByIndex(
                            lobby.CurrentLobbyID, m).m_SteamID == steamId)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                    return false;
            }
            return true;
        }

        // ─── Campaign record ────────────────────────────────────────────────

        private void EnsureCampaignIdentity()
        {
            if (!TryResolveCampaignIdentity(out string slot, out int worldSeed))
            {
                if (!identityResolved)
                    return;
                // The save is gone (menu/teardown); keep the session in memory.
                identityResolved = false;
                recordLoaded = false;
                recordPath = string.Empty;
                resolvedSlot = string.Empty;
                return;
            }

            if (identityResolved &&
                string.Equals(slot, resolvedSlot, StringComparison.Ordinal) &&
                campaign != null && campaign.WorldSeed == worldSeed)
            {
                return;
            }

            identityResolved = true;
            resolvedSlot = slot;
            recordPath = GetRecordPath(slot);
            recordLoaded = true;
            recordWritable = true;
            campaignRecordIds.Clear();
            lastBroadcastSignature = string.Empty;
            hostDirty = false;
            campaign = PlayerIdentificationCampaignState.CreateEmpty(worldSeed);

            if (PlayerIdentificationCampaignStore.TryLoad(
                    recordPath, worldSeed, out var loaded,
                    out PlayerIdentificationCampaignFailure failure))
            {
                campaign = loaded;
                for (int i = 0; i < loaded.Count; i++)
                    campaignRecordIds.Add(loaded.GetEntry(i).SteamId);
                LogInfo(
                    $"Loaded campaign colour record " +
                    $"({loaded.Count} retained character(s))");
                return;
            }

            if (failure == PlayerIdentificationCampaignFailure.NotFound)
            {
                LogInfo("No campaign colour record yet; it will be created");
                return;
            }

            // Preserve unreadable or foreign artifacts instead of overwriting
            // them. The session still receives complete in-memory assignments.
            recordWritable = false;
            LogInfo(
                $"Campaign colour record rejected ({failure}); preserving the " +
                "existing file and keeping this session in memory");
        }

        private void WriteRecordIfDirty(float now)
        {
            if (!hostDirty)
                return;
            if (!recordLoaded || !recordWritable || campaign == null ||
                string.IsNullOrEmpty(recordPath))
            {
                hostDirty = false;
                return;
            }
            if (now < nextRecordWriteAt)
                return;

            nextRecordWriteAt = now + RecordWriteRetrySeconds;
            if (PlayerIdentificationCampaignStore.TrySave(
                    recordPath, campaign,
                    out PlayerIdentificationCampaignFailure failure))
            {
                hostDirty = false;
                LogInfo(
                    $"Wrote campaign colour record " +
                    $"({campaign.Count} retained character(s))");
                return;
            }

            if (now >= nextRecordWriteLogAt)
            {
                nextRecordWriteLogAt = now + RecordWriteRetryLogSeconds;
                LogThrottled(
                    $"Could not write the campaign colour record ({failure}); " +
                    "assignments remain valid for this session");
            }
        }

        private bool TryResolveCampaignIdentity(out string slot, out int worldSeed)
        {
            slot = string.Empty;
            worldSeed = 0;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            SaveSlotData slotData = game?.save_slot;
            if (save == null || slotData == null ||
                string.IsNullOrEmpty(slotData.filename_no_extension))
            {
                return false;
            }

            slot = slotData.filename_no_extension.Trim();
            if (slot.Length == 0 || slot.Length > 256 ||
                slot.IndexOfAny(new[] { '/', '\\', ':', '\t', '\r', '\n' }) >= 0)
            {
                slot = string.Empty;
                return false;
            }
            worldSeed = save.dungeon_seed;
            return true;
        }

        private static string GetRecordPath(string slot)
        {
            return PlatformSpecific.GetSaveFolder() + slot +
                PlayerIdentificationCampaignStore.Extension;
        }

        /// <summary>Deletes the campaign record when its save is deleted.</summary>
        public static void DeleteCampaignRecord(string slot)
        {
            if (string.IsNullOrEmpty(slot))
                return;
            try
            {
                PlayerIdentificationCampaignStore.Delete(GetRecordPath(slot));
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[PlayerColors] Could not delete the campaign colour " +
                    $"record for '{slot}': {ex.Message}");
            }
        }

        // ─── Membership helpers ─────────────────────────────────────────────

        private void BuildActiveRoster(List<ulong> roster)
        {
            roster.Clear();
            if (!TryGetLocalSteamId(out ulong localId))
                return;

            roster.Add(localId);
            SteamP2PManager transport = SteamP2PManager.Instance;
            CSteamID[] peers = transport?.GetCurrentAdmittedRemotePeers();
            if (peers != null)
            {
                for (int i = 0; i < peers.Length; i++)
                {
                    if (peers[i] == CSteamID.Nil ||
                        peers[i].m_SteamID == localId)
                    {
                        continue;
                    }
                    roster.Add(peers[i].m_SteamID);
                }
            }
            roster.Sort();
        }

        private static bool TryGetLocalSteamId(out ulong steamId)
        {
            steamId = 0UL;
            if (!SteamManager.Initialized)
                return false;
            steamId = SteamUser.GetSteamID().m_SteamID;
            return steamId != 0UL;
        }

        private static bool IsLocalSteamId(ulong steamId)
        {
            return TryGetLocalSteamId(out ulong localId) && localId == steamId;
        }

        private bool IsAdmittedPeer(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return false;
            SteamP2PManager transport = SteamP2PManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            return transport != null &&
                transport.IsCurrentLobbyMember(peer) &&
                lobby != null &&
                lobby.IsPeerCompatibilityValidated(peer);
        }

        private bool IsExpectedHost(CSteamID senderID)
        {
            if (senderID == CSteamID.Nil || IsHost)
                return false;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby ||
                lobby.GetLobbyOwner() != senderID)
            {
                return false;
            }
            return IsAdmittedPeer(senderID);
        }

        private static bool Contains(IReadOnlyList<ulong> values, ulong value)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (values[i] == value)
                    return true;
            }
            return false;
        }

        private static void LogInfo(string message)
        {
            CoopMod.Logger.LogInfo($"[PlayerColors] {message}");
        }

        private static void LogThrottled(string message)
        {
            CoopMod.Logger.LogWarning($"[PlayerColors] {message}");
        }
    }
}
