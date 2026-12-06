using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using DLCRefugees;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What the DLC sync tells the baseline coordinator about one payload it received, so the
    /// coordinator can report it to the host as the receipt for the refresh lane: the payload
    /// was applied, was overtaken by one already applied, or means nothing to this receiver
    /// (its DLC option is off or the DLC is not installed). None reports nothing: the payload
    /// was malformed, or applying it was refused or interrupted, which the host's stall
    /// window judges.
    /// </summary>
    public enum DlcReceiptOutcome : byte
    {
        None = 0,
        Applied = 1,
        Stale = 2,
        NotApplicable = 3
    }

    public partial class DLCSync : PeriodicSyncBehaviour
    {
        public static DLCSync Instance => GetInstance<DLCSync>();

        // Revision 66: version 2 adds the identity block after the sequence (see IdentityOffset).
        private const byte PayloadVersion = 2;
        private const int MaxRefugeeEntries = 32;
        private const int MaxVisitorEntries = 16;
        private const int MaxLockEntries = 16;

        internal const byte SubRefugeeCampSync = 0;
        internal const byte SubTavernEngineSync = 1;

        protected override string LogPrefix => "[DLCSync]";
        protected override float SyncIntervalSeconds => 10f;

        protected override void OnPeriodicSyncEnabled()
        {
            ResetDlcSendState();
            ResetTavernReceiveState();
            ResetRefugeeReceiveState();

            if (!SessionAuthorityConfig.EnableDlcRefugees || !DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Refugees))
                CoopMod.Logger.LogInfo($"{LogPrefix} Refugee camp sync disabled (config or DLC not installed)");
            if (!SessionAuthorityConfig.EnableDlcStories || !DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Stories))
                CoopMod.Logger.LogInfo($"{LogPrefix} Tavern engine sync disabled (config or DLC not installed)");

            SendLocalSnapshot(force: true);
        }

        protected override void OnSyncDisabled()
        {
            ResetDlcSendState();
            ResetTavernReceiveState();
            ResetRefugeeReceiveState();
        }

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnDLCSyncReceived -= OnDLCSyncReceived;
                SteamP2PManager.Instance.OnDLCSyncReceived += OnDLCSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnDLCSyncReceived -= OnDLCSyncReceived;
            }
        }

        protected override bool ShouldUpdate() =>
            MainGame.me != null && MainGame.game_started && MainGame.me.save != null && IsHost &&
            Time.realtimeSinceStartup >= nextDlcAttemptAt;

        protected override bool ShouldSend() =>
            MainGame.me != null && MainGame.game_started && MainGame.me.save != null && IsHost;


        protected override byte[] CaptureSnapshot(out string fingerprint)
        {
            fingerprint = "";
            return null;
        }

        protected override void BroadcastPayload(byte[] payload)
        {
            SteamP2PManager.Instance?.BroadcastDLCSync(payload);
        }

        protected override void BroadcastPayload(byte[] payload, Func<bool> isStillCurrent)
        {
            SteamP2PManager.Instance?.BroadcastDLCSync(payload, isStillCurrent);
        }

        private byte[] CaptureRefugeeCamp(RefugeeCampData data, out string fingerprint)
        {
            fingerprint = string.Empty;
            if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage()) return null;
            if (!DlcWorkerRecordStateBoundary.TryValidateRefugee(data, out string coverageError))
                throw new InvalidDataException(coverageError);
            if (!RefugeeCampSnapshot.IsValidMusic((byte)data.camp_music, (byte)data.camp_music_alarich) ||
                (int)data.camp_music != (byte)data.camp_music || (int)data.camp_music_alarich != (byte)data.camp_music_alarich)
                throw new InvalidDataException("Invalid refugee camp music; no snapshot sent.");
            if (!TryCaptureIdentity(out DlcSnapshotIdentity identity)) return null;
            if (!TryReserveNextSequence(out uint sequence)) return null;
            using (var stream = new MemoryStream(512))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubRefugeeCampSync);
                bw.Write(sequence);
                WriteIdentity(bw, identity);

                bw.Write(data.is_camp_living);
                bw.Write(data.camp_was_started_at_once);
                bw.Write((byte)data.camp_music);
                bw.Write((byte)data.camp_music_alarich);

                int activeCount = BoundedCount(data.active_refugee_list, MaxRefugeeEntries, "active refugees");
                bw.Write((ushort)activeCount);
                for (int i = 0; i < activeCount; i++)
                {
                    var refugee = data.active_refugee_list[i];
                    bw.Write(refugee.unique_id);
                    WriteRefugeeString(bw, refugee.home_gd_point_tag);
                }

                int spawnedCount = BoundedCount(data.refugee_already_spawned_list, MaxRefugeeEntries, "spawned refugees");
                bw.Write((ushort)spawnedCount);
                for (int i = 0; i < spawnedCount; i++)
                {
                    var info = data.refugee_already_spawned_list[i];
                    WriteRefugeeString(bw, info.obj_id);
                    WriteRefugeeString(bw, info.custom_tag);
                }

                int toSpawnCount = BoundedCount(data.refugee_to_spawn_ordered_list, MaxRefugeeEntries, "queued refugees");
                bw.Write((ushort)toSpawnCount);
                for (int i = 0; i < toSpawnCount; i++)
                {
                    var info = data.refugee_to_spawn_ordered_list[i];
                    WriteRefugeeString(bw, info.obj_id);
                    WriteRefugeeString(bw, info.custom_tag);
                }

                bw.Flush();
                byte[] payload = stream.ToArray();
                fingerprint = SnapshotContentFingerprint(payload);
                return payload;
            }
        }

        private static void WriteRefugeeString(BinaryWriter writer, string value)
        {
            if (!RefugeeCampSnapshot.IsValidString(value))
                throw new InvalidDataException("Refugee identifier exceeds the UTF-8 limit or is malformed; no snapshot sent.");
            writer.Write(value ?? string.Empty);
        }

        private byte[] CaptureTavernEngine(PlayersTavernEngine engine, out string fingerprint)
        {
            fingerprint = string.Empty;
            if (!TavernEngineSnapshot.EnsureRecordTypeCoverage()) return null;
            if (!DlcWorkerRecordStateBoundary.TryValidateTavern(engine, out string coverageError))
                throw new InvalidDataException(coverageError);
            var availPointsField = typeof(PlayersTavernEngine).GetField("available_idle_points",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            var visitorsIdsField = typeof(PlayersTavernEngine).GetField("visitors_unique_ids",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);

            if (availPointsField == null || visitorsIdsField == null)
                throw new MissingFieldException("Native tavern point/visitor fields are unavailable.");
            var availPoints = availPointsField.GetValue(engine) as List<int>;
            var visitorIds = visitorsIdsField.GetValue(engine) as List<long>;
            if (!TryCaptureIdentity(out DlcSnapshotIdentity identity)) return null;
            if (!TryReserveNextSequence(out uint sequence)) return null;

            using (var stream = new MemoryStream(512))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubTavernEngineSync);
                bw.Write(sequence);
                WriteIdentity(bw, identity);

                bw.Write(engine.visitors_temporarily_removed);

                int pointCount = BoundedCount(availPoints, MaxLockEntries, "tavern points");
                bw.Write((ushort)pointCount);
                for (int i = 0; i < pointCount; i++)
                {
                    bw.Write(availPoints[i]);
                }

                int visitorCount = BoundedCount(visitorIds, MaxVisitorEntries, "tavern visitors");
                bw.Write((ushort)visitorCount);
                for (int i = 0; i < visitorCount; i++)
                {
                    bw.Write(visitorIds[i]);
                }

                int lockCount = BoundedCount(engine.locks, MaxLockEntries, "tavern locks");
                bw.Write((ushort)lockCount);
                for (int i = 0; i < lockCount; i++)
                {
                    var loc = engine.locks[i];
                    bw.Write(loc.num);
                    bw.Write(loc.locker_unique_id);
                }

                bw.Flush();
                byte[] payload = stream.ToArray();
                fingerprint = SnapshotContentFingerprint(payload);
                return payload;
            }
        }

        // Revision 66 layout (PayloadVersion 2): version (u8), subtype (u8), sequence (u32), the
        // identity block, then the body. The identity block is 41 bytes: a campaign flag (1 when a
        // campaign id follows, 0 for no campaign), the 16-byte campaign id (empty for no campaign),
        // then the lobby, the host and the session epoch as u64, little-endian. The campaign is read
        // from the save slot the same way the world-entry receipts read it: a modern slot gives its
        // campaign id, a legacy slot is WorldEntryInstalledReceipt.NoCampaign, and any other name is
        // unusable and sends nothing.
        internal const int SequenceOffset = 2;
        internal const int IdentityOffset = 6;
        internal const int IdentityBytes = 1 + 16 + 8 + 8 + 8;
        internal const int BodyOffset = IdentityOffset + IdentityBytes;

        internal struct DlcSnapshotIdentity
        {
            public bool HasCampaign;
            public Guid CampaignId;
            public ulong LobbyId;
            public ulong HostSteamId;
            public ulong SessionEpoch;
        }

        // The campaign a save slot names. False for a name that is not a usable campaign slot.
        internal static bool TryReadSlotCampaign(string slot, out bool hasCampaign, out Guid campaignId)
        {
            hasCampaign = false;
            campaignId = Guid.Empty;
            if (string.IsNullOrEmpty(slot)) return false;
            switch (SteamP2PManager.ClassifyCheckpointSlot(slot))
            {
                case SteamP2PManager.CheckpointSlotMarker.Legacy:
                    hasCampaign = WorldEntryInstalledReceipt.NoCampaign.HasCampaign;
                    campaignId = WorldEntryInstalledReceipt.NoCampaign.CampaignId;
                    return true;
                case SteamP2PManager.CheckpointSlotMarker.Modern:
                    hasCampaign = SteamP2PManager.TryGetCheckpointCampaignId(slot, out campaignId);
                    return hasCampaign;
                default:
                    return false;
            }
        }

        // The identity the host stamps on a snapshot: the host's own bound session and its campaign.
        private static bool TryCaptureIdentity(out DlcSnapshotIdentity identity)
        {
            identity = default(DlcSnapshotIdentity);
            try
            {
                ulong lobbyId = SteamLobbyManager.Instance?.CurrentLobbyID.m_SteamID ?? 0UL;
                if (lobbyId == 0UL || !ActorOperationSession.TryGetLobbyBinding(lobbyId, out var binding) ||
                    binding == null || binding.Role != ActorOperationSessionRole.Host ||
                    binding.LobbyId != lobbyId || SteamUser.GetSteamID().m_SteamID != binding.HostSteamId) return false;
                if (!TryReadSlotCampaign(MainGame.me?.save_slot?.filename_no_extension,
                        out bool hasCampaign, out Guid campaignId)) return false;
                identity = new DlcSnapshotIdentity
                {
                    HasCampaign = hasCampaign,
                    CampaignId = campaignId,
                    LobbyId = binding.LobbyId,
                    HostSteamId = binding.HostSteamId,
                    SessionEpoch = binding.Epoch
                };
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void WriteIdentity(BinaryWriter writer, DlcSnapshotIdentity identity)
        {
            writer.Write((byte)(identity.HasCampaign ? 1 : 0));
            writer.Write(identity.CampaignId.ToByteArray());
            writer.Write(identity.LobbyId);
            writer.Write(identity.HostSteamId);
            writer.Write(identity.SessionEpoch);
        }

        private static bool TryReadIdentity(byte[] payload, out DlcSnapshotIdentity identity)
        {
            identity = default(DlcSnapshotIdentity);
            if (payload == null || payload.Length < BodyOffset) return false;
            using (var reader = new BinaryReader(new MemoryStream(payload, IdentityOffset, IdentityBytes), Encoding.UTF8))
            {
                byte flag = reader.ReadByte();
                if (flag > 1) return false;
                identity.HasCampaign = flag == 1;
                identity.CampaignId = new Guid(reader.ReadBytes(16));
                if (identity.HasCampaign == (identity.CampaignId == Guid.Empty)) return false;
                identity.LobbyId = reader.ReadUInt64();
                identity.HostSteamId = reader.ReadUInt64();
                identity.SessionEpoch = reader.ReadUInt64();
                return true;
            }
        }

        // True only when the snapshot names this receiver's own campaign and bound session, and
        // the bound host sent it. A mismatch of any field refuses the whole frame.
        private static bool TryMatchIdentity(byte[] payload, ulong sender)
        {
            if (!TryMatchSessionIdentity(payload, sender, out DlcSnapshotIdentity sent)) return false;
            try
            {
                if (!TryReadSlotCampaign(MainGame.me?.save_slot?.filename_no_extension,
                        out bool hasCampaign, out Guid campaignId)) return false;
                return sent.HasCampaign == hasCampaign && sent.CampaignId == campaignId;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryMatchSessionIdentity(byte[] payload, ulong sender,
            out DlcSnapshotIdentity sent)
        {
            if (!TryReadIdentity(payload, out sent)) return false;
            try
            {
                ulong lobbyId = SteamLobbyManager.Instance?.CurrentLobbyID.m_SteamID ?? 0UL;
                if (lobbyId == 0UL || !ActorOperationSession.TryGetLobbyBinding(lobbyId, out var binding) ||
                    binding == null || binding.Role != ActorOperationSessionRole.Client || binding.LobbyId != lobbyId)
                    return false;
                return sent.LobbyId == binding.LobbyId && sent.HostSteamId == binding.HostSteamId &&
                    sent.HostSteamId == sender && sent.SessionEpoch == binding.Epoch;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // The payload without its identity block: version, subtype and sequence, then the body.
        private static byte[] StripIdentity(byte[] payload)
        {
            if (payload == null || payload.Length < BodyOffset) return null;
            var body = new byte[IdentityOffset + (payload.Length - BodyOffset)];
            System.Buffer.BlockCopy(payload, 0, body, 0, IdentityOffset);
            System.Buffer.BlockCopy(payload, BodyOffset, body, IdentityOffset, payload.Length - BodyOffset);
            return body;
        }

        // At most one refusal line every thirty seconds, whoever the sender is, so a flood of refused
        // frames cannot flood the log.
        private static long nextSenderRefusalLogTicks;
        // The same bound for refusals of a frame whose identity names another campaign or session.
        private static long nextIdentityRefusalLogTicks;

        // True only for a client whose session binding names this sender as its host. Judged before
        // any payload byte is read or any receipt is accounted, so a member's or a stranger's frame
        // reaches neither a handler nor the host's refresh-lane bookkeeping (S13g).
        internal static bool IsFromBoundHost(CSteamID senderID)
        {
            try
            {
                ulong lobbyId = SteamLobbyManager.Instance?.CurrentLobbyID.m_SteamID ?? 0UL;
                return lobbyId != 0UL && ActorOperationSession.TryGetLobbyBinding(lobbyId, out var binding) &&
                    binding != null && binding.Role == ActorOperationSessionRole.Client &&
                    senderID.m_SteamID == binding.HostSteamId;
            }
            catch (Exception) { return false; }
        }

        private void OnDLCSyncReceived(CSteamID senderID, byte[] payload)
        {
            if (!IsFromBoundHost(senderID))
            {
                try
                {
                    long now = DateTime.UtcNow.Ticks;
                    if (now >= nextSenderRefusalLogTicks)
                    {
                        nextSenderRefusalLogTicks = now + TimeSpan.TicksPerSecond * 30;
                        CoopMod.Logger.LogWarning($"{LogPrefix} Refused a frame from {senderID}: not the session's host");
                    }
                }
                catch (Exception) { /* A refusal log cannot cause a retry. */ }
                return;
            }

            // The identity is checked before any body byte is read or any state is installed. The
            // body decoders then read the header and body exactly as before, from a copy that
            // leaves the identity block out.
            if (payload == null || payload.Length < BodyOffset) return;
            byte offeredSubtype = payload[1];
            if (offeredSubtype != SubRefugeeCampSync && offeredSubtype != SubTavernEngineSync) return;
            if (payload[0] != PayloadVersion || !TryMatchSessionIdentity(payload, senderID.m_SteamID, out _))
            {
                LogIdentityRefusal(senderID);
                return;
            }

            bool optionEnabled;
            try
            {
                optionEnabled = offeredSubtype == SubRefugeeCampSync
                    ? SessionAuthorityConfig.EnableDlcRefugees
                    : SessionAuthorityConfig.EnableDlcStories;
            }
            catch (Exception)
            {
                return;
            }

            if (!optionEnabled)
            {
                try
                {
                    CoopMod.Logger.LogWarning(offeredSubtype == SubRefugeeCampSync
                        ? $"{LogPrefix} Received RefugeeCampSync but DLC Refugees is disabled in config"
                        : $"{LogPrefix} Received TavernEngineSync but DLC Stories is disabled in config");
                }
                catch (Exception) { /* Logging cannot affect receipt handling. */ }
                ReportDlcResult(offeredSubtype, DlcReceiptOutcome.NotApplicable, payload);
                return;
            }

            if (!TryReadSlotCampaign(MainGame.me?.save_slot?.filename_no_extension, out _, out _))
            {
                // The host leaves the optional lane outstanding and requests a fresh offer after its bounded stall
                // window. The receiver installs nothing and sends no settlement while its campaign identity is unknown.
                return;
            }

            if (!TryMatchIdentity(payload, senderID.m_SteamID))
            {
                try
                {
                    long now = DateTime.UtcNow.Ticks;
                    if (now >= nextIdentityRefusalLogTicks)
                    {
                        nextIdentityRefusalLogTicks = now + TimeSpan.TicksPerSecond * 30;
                        CoopMod.Logger.LogWarning($"{LogPrefix} Refused a frame from {senderID}: its campaign or session identity does not match this session");
                    }
                }
                catch (Exception) { /* A refusal log cannot cause a retry. */ }
                return;
            }
            byte[] body = StripIdentity(payload);
            if (body == null) return;

            TryReadPayloadWithSubtype(body, PayloadVersion, (reader, subType) =>
            {
                DlcReceiptOutcome outcome = DlcReceiptOutcome.None;
                // The payload's own sequence (bytes 2 to 5), which both handlers read the same way.
                uint sequence = payload.Length >= 6 ? BitConverter.ToUInt32(payload, 2) : 0U;
                switch (subType)
                {
                    case SubRefugeeCampSync:
                        if (SessionAuthorityConfig.EnableDlcRefugees)
                        {
                            bool had = hasRefugeeSequence;
                            uint last = lastRefugeeSequence;
                            HandleRefugeeCampSync(reader, senderID);
                            outcome = ReceiptOutcome(had, last, hasRefugeeSequence, lastRefugeeSequence, sequence,
                                () => DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Refugees));
                        }
                        else
                        {
                            CoopMod.Logger.LogWarning($"{LogPrefix} Received RefugeeCampSync but DLC Refugees is disabled in config");
                            outcome = DlcReceiptOutcome.NotApplicable;
                        }
                        break;
                    case SubTavernEngineSync:
                        if (SessionAuthorityConfig.EnableDlcStories)
                        {
                            bool had = hasTavernSequence;
                            uint last = lastTavernSequence;
                            HandleTavernEngineSync(reader, senderID);
                            outcome = ReceiptOutcome(had, last, hasTavernSequence, lastTavernSequence, sequence,
                                () => DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Stories));
                        }
                        else
                        {
                            CoopMod.Logger.LogWarning($"{LogPrefix} Received TavernEngineSync but DLC Stories is disabled in config");
                            outcome = DlcReceiptOutcome.NotApplicable;
                        }
                        break;
                    default:
                        CoopMod.Logger.LogWarning($"{LogPrefix} Unknown sub-type {subType}");
                        break;
                }

                ReportDlcResult(subType, outcome, payload);
            });
        }

        private static void LogIdentityRefusal(CSteamID senderID)
        {
            try
            {
                long now = DateTime.UtcNow.Ticks;
                if (now >= nextIdentityRefusalLogTicks)
                {
                    nextIdentityRefusalLogTicks = now + TimeSpan.TicksPerSecond * 30;
                    CoopMod.Logger.LogWarning($"[DLCSync] Refused a frame from {senderID}: its session identity does not match this session");
                }
            }
            catch (Exception) { /* A refusal log cannot cause a retry. */ }
        }

        // How a payload ended, read from what the handler left behind rather than from the handler
        // itself: applied when the subtype's applied sequence became this payload's; overtaken when
        // it already was this payload's or a later one; not applicable when the DLC is not installed;
        // nothing when the handler refused or was interrupted, which the host's stall window judges.
        private static DlcReceiptOutcome ReceiptOutcome(bool hadSequence, uint lastBefore, bool hasSequence,
            uint lastAfter, uint sequence, Func<bool> dlcAvailable)
        {
            if (sequence == 0U) return DlcReceiptOutcome.None;
            if (hasSequence && lastAfter == sequence && !(hadSequence && lastBefore == sequence))
                return DlcReceiptOutcome.Applied;
            if (hadSequence && sequence <= lastBefore) return DlcReceiptOutcome.Stale;
            return dlcAvailable() ? DlcReceiptOutcome.None : DlcReceiptOutcome.NotApplicable;
        }

        // Tells the baseline coordinator how this payload ended, so a joining receiver can
        // report it to the host. The identity is the payload's own sequence and the SHA-256 of
        // its exact bytes. Contained: reporting can never disturb the receive path.
        private static void ReportDlcResult(byte subType, DlcReceiptOutcome outcome, byte[] payload)
        {
            if (outcome == DlcReceiptOutcome.None || payload == null || payload.Length < 6) return;
            try
            {
                var online = OnlineCoopManager.Instance;
                if (online == null || !online.WantsRefreshReceipts) return;
                online.NoteDlcSnapshotResult(subType, BitConverter.ToUInt32(payload, 2), Sha256Of(payload), outcome);
            }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogWarning($"[DLCSync] Could not report the received payload: {ex.Message}"); }
                catch (Exception) { /* Reporting cannot cause a retry. */ }
            }
        }

        private static byte[] Sha256Of(byte[] bytes)
        {
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                return sha.ComputeHash(bytes);
        }

    }
}
