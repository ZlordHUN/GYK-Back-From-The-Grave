using System;
using System.IO;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Client-side binding of one admitted entrant's announced H2 for the
    /// exact accepted new-game attempt. Only the entrant route mints it. It
    /// authorizes requesting and checking that one published H2; it is not
    /// install, entry, or gameplay authority by itself.
    /// </summary>
    internal interface INativeBootstrapEntrantH2Binding
    {
        WorldEntryLoadAttempt Attempt { get; }
        Persistence.CampaignRevisionReference H1Reference { get; }
        Persistence.CampaignRevisionReference H2Reference { get; }
        Guid BootstrapId { get; }
        ulong LocalSteamId { get; }
        /// <summary>Callback-capable owner check, closed by passive reads.</summary>
        bool IsCurrent();
        bool IsPassiveCurrent();
        /// <summary>
        /// The exact framed fresh capsule this entrant uploaded and the
        /// prepare position it was built at, for the received H2 check.
        /// </summary>
        bool TryGetExpectedLocalCharacter(out byte[] capsule, out float x, out float y,
            out float z);
        void ReportTransferProgress(float progress);
        void ReportTransferFailure(string reason);
        /// <summary>
        /// Native entry is starting for this exact H2: the route must still
        /// own the load, and keeps its pre-handoff failure custody until the
        /// native load is admitted. From here the route no longer checks the
        /// keeper profile state native entry itself prepares.
        /// </summary>
        bool TryBeginNativeEntry();
        /// <summary>
        /// The prepared character load native entry left behind, whether its
        /// preparation succeeded or failed (the attempt, and its preparation
        /// when one is pending); the route's staged cleanup cancels exactly
        /// that if it must end the load.
        /// </summary>
        void AdoptNativeEntryPreparation(object profileAttempt, object profilePreparation);
        /// <summary>
        /// The native load of this exact H2 was admitted: failure custody now
        /// belongs to the native-read owner, and the route hands off.
        /// </summary>
        void OnNativeLoadAdmitted();
    }

    /// <summary>
    /// Handles transferring save data from host to client.
    /// Save files consist of:
    /// - .info file (JSON metadata)
    /// - .dat file (binary game save)
    /// </summary>
    public static partial class SaveTransferManager
    {
        // Message types for save transfer
        private const string MSG_SAVE_INFO = "SAVE_INFO";
        private const string MSG_SAVE_DATA_CHUNK = "SAVE_DATA";
        private const string MSG_SAVE_COMPLETE = "SAVE_COMPLETE";
        private const string MSG_SAVE_COOP_POSITIONS = "SAVE_COOP_POSITIONS";
        // Host -> client: stable identity for the save revision that follows.
        // filename_no_extension is [NonSerialized] in SaveSlotData, so it cannot
        // travel inside the vanilla .info JSON.
        private const string MSG_SAVE_IDENTITY = "SAVE_IDENTITY";
        private const string MSG_REQUEST_SAVE = "REQUEST_SAVE";
        // Client -> host: REQUEST_SAVE_HASHED|<cached hash>
        // If the host's current save matches the cached hash, the host responds
        // with MSG_SAVE_CACHED and skips the data transfer entirely.
        private const string MSG_REQUEST_SAVE_HASHED = "REQUEST_SAVE_HASHED";
        // Host -> client: SAVE_CACHED|<infoJson>
        // Tells the client to reuse its locally cached slot for this host.
        private const string MSG_SAVE_CACHED = "SAVE_CACHED";
        private const float SAVE_REQUEST_RETRY_INTERVAL_SECONDS = 5f;
        private const int MAX_SAVE_REQUEST_RETRIES = 6;
        // A transfer that makes no progress for this long is released so a
        // stalled or abandoned send cannot pin its buffer for the whole session.
        private const float STALLED_TRANSFER_TIMEOUT_SECONDS = 60f;
        
        // Chunking for large save files (Steam P2P has message size limits). The
        // stride is the save-lane policy's chunk size, so the receive bounds and
        // the copy offset can never disagree.
        private const int CHUNK_SIZE = SaveStringLanePolicy.ChunkBytes;
        
        // Track transfer progress
        private static string pendingSaveFilename;
        private static string pendingHostSlotFilename;
        private static int pendingWorldSeed = -1;
        private static byte[] receivedSaveData;
        private static int expectedChunks;
        private static int receivedChunks;
        private static int[] receivedChunkLengths;
        private static bool receiveStarted;
        private static int stalledTransferRestarts;
        private static SaveSlotData pendingSlotData;
        private static bool pendingCoopPositionsReceived;
        private static string pendingCoopPositionsJson;
        private static float lastTransferProgress;
        private static float lastTransferProgressAt;
        private static CSteamID pendingRequestHost = CSteamID.Nil;
        private static float nextSaveRequestRetryAt;
        private static int saveRequestRetryCount;
        private static bool awaitingFullTransferAfterCacheRefusal;
        private static bool transferCompletionReceived;
        private static int receivedSaveLoadGeneration;
        private static ReceivedSaveRequestContext receivedSaveRequestContext;
        private static ReceivedSaveCacheClaim pendingSaveCacheClaim;
        private static bool saveCacheClaimFinalized;
        private static ReceivedSaveAdmission receivedSaveAdmission;
        private static CSteamID lastInvalidatedPeer = CSteamID.Nil;
        private static float lastInvalidationRestartAt;

        // Client-side: Steam ID of the host we're currently receiving from
        // (used to persist the hash cache once the transfer completes).
        private static CSteamID pendingSenderHost = CSteamID.Nil;
        
        // Host: Save slot to send to clients (set before game starts loading)
        private static SaveSlotData hostSaveSlotToSend;
        private static bool hostSavePreparationInFlight;
        private static string hostSavePreparationSlot = string.Empty;
        private static int hostSavePreparationGeneration;
        private static MainGame hostSavePreparationGame;
        private static GameSave hostSavePreparationSave;
        private static SaveSlotData hostSavePreparationSlotData;
        private static string hostSavePreparationFilename = string.Empty;
        private static HostSaveTransferTarget hostSavePreparationTarget;
        private static readonly List<Action<SaveSlotData>> hostSavePreparationWaiters =
            new List<Action<SaveSlotData>>();

        private sealed class HostSaveTransferTarget
        {
            internal readonly SaveSlotData Slot;
            internal readonly string Filename;
            internal readonly string SaveFolder;

            internal HostSaveTransferTarget(SaveSlotData slot, string filename,
                string saveFolder)
            {
                Slot = slot;
                Filename = filename;
                SaveFolder = saveFolder;
            }
        }

        /// <summary>
        /// Immutable owner for one local save request. A content proof is useful
        /// only while this exact authenticated actor, lobby epoch, and accepted
        /// world-entry attempt remain current.
        /// </summary>
        private sealed class ReceivedSaveRequestContext
        {
            internal readonly CSteamID Host;
            internal readonly CSteamID Actor;
            internal readonly CSteamID LobbyId;
            internal readonly SteamLobbyManager Lobby;
            internal readonly SteamP2PManager Transport;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly GameLoadSync LoadSync;
            internal readonly int Generation;
            /// <summary>
            /// Non-null only for a new-game entrant acquiring its announced
            /// H2; such a context never enters the legacy save lane.
            /// </summary>
            internal readonly INativeBootstrapEntrantH2Binding Bootstrap;

            internal ReceivedSaveRequestContext(CSteamID host, CSteamID actor,
                CSteamID lobbyId, SteamLobbyManager lobby, SteamP2PManager transport,
                ActorOperationSessionBinding session, WorldEntryLoadAttempt attempt,
                GameLoadSync loadSync, int generation,
                INativeBootstrapEntrantH2Binding bootstrap = null)
            {
                Bootstrap = bootstrap;
                Host = host;
                Actor = actor;
                LobbyId = lobbyId;
                Lobby = lobby;
                Transport = transport;
                Session = session;
                Attempt = attempt;
                LoadSync = loadSync;
                Generation = generation;
            }
        }

        /// <summary>The exact cache claim advertised by one request, never a later cache lookup.</summary>
        private sealed class ReceivedSaveCacheClaim
        {
            internal readonly ReceivedSaveRequestContext Request;
            internal readonly CSteamID Host;
            internal readonly string HostSlotFilename;
            internal readonly int WorldSeed;
            internal readonly string LocalSlotFilename;
            internal readonly string Hash;
            internal readonly string RealTime;
            internal readonly string SaveFolder;
            internal readonly ReceivedSaveContentProof Proof;

            internal ReceivedSaveCacheClaim(ReceivedSaveRequestContext request,
                string hostSlotFilename, int worldSeed, string localSlotFilename,
                string hash, string realTime, string saveFolder,
                ReceivedSaveContentProof proof)
            {
                Request = request;
                Host = request.Host;
                HostSlotFilename = hostSlotFilename;
                WorldSeed = worldSeed;
                LocalSlotFilename = localSlotFilename;
                Hash = hash;
                RealTime = realTime;
                SaveFolder = saveFolder;
                Proof = proof;
            }
        }

        /// <summary>One verified payload observation carried through preparation and native load gates.</summary>
        private sealed class ReceivedSaveAdmission
        {
            internal readonly ReceivedSaveRequestContext Request;
            internal readonly ReceivedSaveContentProof Proof;
            internal readonly SaveSlotData Slot;
            internal readonly string LocalSlotFilename;
            internal readonly string SaveFolder;
            internal readonly string HostSlotFilename;
            internal readonly int WorldSeed;

            internal ReceivedSaveAdmission(ReceivedSaveRequestContext request,
                ReceivedSaveContentProof proof, SaveSlotData slot,
                string localSlotFilename, string saveFolder,
                string hostSlotFilename, int worldSeed)
            {
                Request = request;
                Proof = proof;
                Slot = slot;
                LocalSlotFilename = localSlotFilename;
                SaveFolder = saveFolder;
                HostSlotFilename = hostSlotFilename;
                WorldSeed = worldSeed;
            }
        }

        private sealed class ReceivedSavePayloadTarget
        {
            internal readonly ReceivedSaveRequestContext Request;
            internal readonly ReceivedSaveContentProof Proof;
            internal readonly CSteamID Host;
            internal readonly SaveSlotData Slot;
            internal readonly string LocalSlotFilename;
            internal readonly string SaveFolder;
            internal readonly string HostSlotFilename;
            internal readonly int WorldSeed;
            internal readonly string RealTime;
            internal readonly bool PositionsReceived;
            internal readonly string PositionsJson;

            internal ReceivedSavePayloadTarget(ReceivedSaveRequestContext request,
                ReceivedSaveContentProof proof, SaveSlotData slot,
                string localSlotFilename, string saveFolder,
                string hostSlotFilename, int worldSeed, string realTime,
                bool positionsReceived, string positionsJson)
            {
                Request = request;
                Proof = proof;
                Host = request.Host;
                Slot = slot;
                LocalSlotFilename = localSlotFilename;
                SaveFolder = saveFolder;
                HostSlotFilename = hostSlotFilename;
                WorldSeed = worldSeed;
                RealTime = realTime;
                PositionsReceived = positionsReceived;
                PositionsJson = positionsJson;
            }
        }

        private enum ReceivedSaveLoadStatus
        {
            Stale,
            Published,
            Unpublished
        }

        private static ReceivedSaveRequestContext CaptureReceivedSaveRequestContext(
            CSteamID host, int generation,
            INativeBootstrapEntrantH2Binding bootstrap = null)
        {
            CSteamID actor = SteamUser.GetSteamID();
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session =
                transport?.WorldEntryAdmissionSession;
            WorldEntryLoadAttempt attempt = transport?.ActiveWorldEntryAttempt;
            GameLoadSync loadSync = GameLoadSync.Instance;
            var context = new ReceivedSaveRequestContext(host, actor,
                lobby?.CurrentLobbyID ?? CSteamID.Nil, lobby, transport,
                session, attempt, loadSync, generation, bootstrap);
            return IsReceivedSaveRequestContextValid(context) ? context : null;
        }

        private static bool IsReceivedSaveRequestContextCurrent(
            ReceivedSaveRequestContext context)
        {
            if (context == null ||
                !ReferenceEquals(receivedSaveRequestContext, context) ||
                context.Generation != receivedSaveLoadGeneration ||
                !IsReceivedSaveRequestContextValid(context))
                return false;

            // Session/transport probes may reenter request admission. Keep the
            // original generation current after those callback-capable reads.
            return ReferenceEquals(receivedSaveRequestContext, context) &&
                context.Generation == receivedSaveLoadGeneration;
        }

        private static bool IsReceivedSaveRequestContextValid(
            ReceivedSaveRequestContext context)
        {
            if (context == null || context.Host == CSteamID.Nil ||
                context.Actor == CSteamID.Nil || context.LobbyId == CSteamID.Nil ||
                context.Lobby == null || context.Transport == null ||
                context.Session == null || context.Attempt == null ||
                context.LoadSync == null || !IsReceivedSaveRequestShape(context) ||
                context.Session.Role != ActorOperationSessionRole.Client ||
                context.Attempt.HostSteamId != context.Host.m_SteamID ||
                context.Attempt.LobbyId != context.LobbyId.m_SteamID ||
                !context.Attempt.Contains(context.Actor.m_SteamID) ||
                !context.Attempt.MatchesSession(context.Session))
                return false;

            try
            {
                if (!ReferenceEquals(SteamLobbyManager.Instance, context.Lobby) ||
                    !context.Lobby.IsInLobby || context.Lobby.IsHost ||
                    context.Lobby.CurrentLobbyID != context.LobbyId ||
                    context.Lobby.GetLobbyOwner() != context.Host ||
                    !ReferenceEquals(SteamP2PManager.Instance, context.Transport) ||
                    !ReferenceEquals(context.Transport.WorldEntryAdmissionSession,
                        context.Session) ||
                    !context.Transport.IsCurrentWorldEntryAdmissionSession(context.Session) ||
                    !ReferenceEquals(context.Transport.ActiveWorldEntryAttempt,
                        context.Attempt) ||
                    !context.Transport.IsCurrentWorldEntryAttempt(context.Attempt) ||
                    !ReferenceEquals(GameLoadSync.Instance, context.LoadSync) ||
                    !context.LoadSync.IsWaitingForAttempt(context.Attempt) ||
                    SteamUser.GetSteamID() != context.Actor ||
                    (context.Bootstrap != null && !context.Bootstrap.IsCurrent()))
                    return false;

                // Transport/session reads may run callbacks; finish with passive
                // identity checks so replacement owners cannot validate stale state.
                return (context.Bootstrap == null ||
                        context.Bootstrap.IsPassiveCurrent()) &&
                    ReferenceEquals(SteamLobbyManager.Instance, context.Lobby) &&
                    ReferenceEquals(SteamP2PManager.Instance, context.Transport) &&
                    ReferenceEquals(context.Transport.WorldEntryAdmissionSession,
                        context.Session) &&
                    ReferenceEquals(context.Transport.ActiveWorldEntryAttempt,
                        context.Attempt) &&
                    ReferenceEquals(GameLoadSync.Instance, context.LoadSync) &&
                    context.Lobby.IsInLobby &&
                    context.Lobby.CurrentLobbyID == context.LobbyId &&
                    SteamUser.GetSteamID() == context.Actor;
            }
            catch (Exception ex)
            {
                try
                {
                    CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Received-save request owner check failed: " +
                        ex.Message);
                }
                catch { }
                return false;
            }
        }

        /// <summary>
        /// An ordinary request loads an existing save slot. A new-game request
        /// exists only for an admitted entrant bound to that exact attempt's
        /// announced H2.
        /// </summary>
        private static bool IsReceivedSaveRequestShape(ReceivedSaveRequestContext context)
        {
            if (context.Bootstrap == null)
                return !context.Attempt.IsNewGame &&
                    !string.IsNullOrEmpty(context.Attempt.SaveSlotName);
            Persistence.CampaignRevisionReference h1 = context.Bootstrap.H1Reference;
            Persistence.CampaignRevisionReference h2 = context.Bootstrap.H2Reference;
            return context.Attempt.IsNewGame &&
                string.IsNullOrEmpty(context.Attempt.SaveSlotName) &&
                ReferenceEquals(context.Bootstrap.Attempt, context.Attempt) &&
                context.Bootstrap.LocalSteamId == context.Actor.m_SteamID &&
                context.Bootstrap.BootstrapId != Guid.Empty &&
                h1 != null && h2 != null && h1.Revision == 1UL && h2.Revision == 2UL &&
                h1.CampaignId == h2.CampaignId;
        }

        private static bool IsCurrentReceivedSaveOperation(
            ReceivedSaveRequestContext context) =>
            context?.Bootstrap == null &&
            IsReceivedSaveRequestContextCurrent(context) &&
            SteamP2PManager.ClassifyCheckpointSlot(context.Attempt.SaveSlotName) ==
                SteamP2PManager.CheckpointSlotMarker.Legacy &&
            pendingSenderHost == context.Host && !transferCompletionReceived;

        private static bool IsReceivedSaveAdmissionCurrent(
            ReceivedSaveAdmission admission)
        {
            return admission != null &&
                ReferenceEquals(receivedSaveAdmission, admission) &&
                ReferenceEquals(admission.Slot, pendingSlotData) &&
                IsReceivedSaveRequestContextCurrent(admission.Request);
        }

        private static ReceivedSavePayloadTarget CaptureReceivedSavePayloadTarget(
            SaveSlotData slot, byte[] finalData,
            ReceivedSaveRequestContext expectedRequest)
        {
            ReceivedSaveRequestContext request = expectedRequest;
            if (slot == null || finalData == null ||
                !ReferenceEquals(receivedSaveRequestContext, request) ||
                !IsCurrentReceivedSaveOperation(request) ||
                !ReferenceEquals(slot, pendingSlotData))
                return null;

            string localFilename = slot.filename_no_extension;
            string hostFilename = pendingHostSlotFilename;
            int worldSeed = pendingWorldSeed;
            string realTime = slot.real_time;
            bool positionsReceived = pendingCoopPositionsReceived;
            string positionsJson = pendingCoopPositionsJson;
            string folder;
            ReceivedSaveContentProof proof;
            try
            {
                folder = PlatformSpecific.GetSaveFolder();
                if (!IsSafeReceivedSaveFolder(folder) ||
                    !IsSafeReceivedSlotName(localFilename) ||
                    !IsSafeReceivedSlotName(hostFilename) ||
                    !string.Equals(hostFilename, request.Attempt.SaveSlotName,
                        StringComparison.Ordinal) ||
                    !ReceivedSaveContentProof.TryFromBytes(finalData, out proof))
                    return null;
            }
            catch
            {
                return null;
            }

            var target = new ReceivedSavePayloadTarget(request, proof, slot,
                localFilename, folder, hostFilename, worldSeed, realTime,
                positionsReceived, positionsJson);
            return IsCurrentReceivedSavePayloadTarget(target) ? target : null;
        }

        private static bool IsSafeReceivedSlotName(string filename)
        {
            if (string.IsNullOrWhiteSpace(filename) || filename == "." ||
                filename == ".." || filename[filename.Length - 1] == '.' ||
                filename[filename.Length - 1] == ' ')
                return false;
            if (filename.IndexOfAny(new[]
                { '/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0' }) >= 0)
                return false;
            try
            {
                if (Path.IsPathRooted(filename) ||
                    !string.Equals(Path.GetFileName(filename), filename,
                        StringComparison.Ordinal))
                    return false;
                foreach (char invalid in Path.GetInvalidFileNameChars())
                    if (filename.IndexOf(invalid) >= 0)
                        return false;
                return true;
            }
            catch { return false; }
        }

        private static bool IsSafeReceivedSaveFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
                return false;
            try
            {
                string fullPath = Path.GetFullPath(folder);
                string root = Path.GetPathRoot(fullPath);
                if (!Path.IsPathRooted(folder) || string.Equals(
                        fullPath.TrimEnd(Path.DirectorySeparatorChar,
                            Path.AltDirectorySeparatorChar),
                        (root ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar,
                            Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!Directory.Exists(fullPath))
                    return false;
                FileAttributes attributes = File.GetAttributes(fullPath);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
            }
            catch { return false; }
        }

        private static bool IsSafeReceivedSaveWriteTarget(
            string folder, string filename, string extension)
        {
            if (!IsSafeReceivedSaveFolder(folder) ||
                !IsSafeReceivedSlotName(filename) ||
                (extension != ".info" && extension != ".dat"))
                return false;

            try
            {
                string fullFolder = Path.GetFullPath(folder);
                string path = Path.GetFullPath(Path.Combine(
                    fullFolder, filename + extension));
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                string expectedParent = fullFolder.TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string actualParent = (Path.GetDirectoryName(path) ?? string.Empty)
                    .TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar);
                if (!string.Equals(expectedParent, actualParent, comparison))
                    return false;

                try
                {
                    FileAttributes attributes = File.GetAttributes(path);
                    return (attributes & (FileAttributes.Directory |
                        FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
                }
                catch (FileNotFoundException)
                {
                    return true;
                }
                catch (DirectoryNotFoundException)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsCurrentReceivedSavePayloadTarget(
            ReceivedSavePayloadTarget target)
        {
            if (!IsReceivedSavePayloadTargetStateCurrent(target) ||
                !IsCurrentReceivedSaveOperation(target.Request))
                return false;

            string currentFolder;
            try { currentFolder = PlatformSpecific.GetSaveFolder(); }
            catch { return false; }
            return string.Equals(currentFolder, target.SaveFolder,
                    StringComparison.Ordinal) &&
                IsCurrentReceivedSaveOperation(target.Request) &&
                IsReceivedSavePayloadTargetStateCurrent(target);
        }

        private static bool IsReceivedSavePayloadTargetStateCurrent(
            ReceivedSavePayloadTarget target)
        {
            return target != null && target.Request != null &&
                target.Request.Attempt != null && target.Slot != null &&
                IsSafeReceivedSaveFolder(target.SaveFolder) &&
                IsSafeReceivedSlotName(target.LocalSlotFilename) &&
                IsSafeReceivedSlotName(target.HostSlotFilename) &&
                target.Host == target.Request.Host &&
                string.Equals(target.HostSlotFilename,
                    target.Request.Attempt.SaveSlotName, StringComparison.Ordinal) &&
                ReferenceEquals(target.Slot, pendingSlotData) &&
                string.Equals(target.LocalSlotFilename,
                    target.Slot.filename_no_extension, StringComparison.Ordinal) &&
                string.Equals(target.RealTime, target.Slot.real_time,
                    StringComparison.Ordinal) &&
                string.Equals(target.HostSlotFilename, pendingHostSlotFilename,
                    StringComparison.Ordinal) && target.WorldSeed == pendingWorldSeed &&
                target.PositionsReceived == pendingCoopPositionsReceived &&
                string.Equals(target.PositionsJson, pendingCoopPositionsJson,
                    StringComparison.Ordinal);
        }

        private static void RevokeReceivedSaveEvidence(bool revokeCacheClaim)
        {
            receivedSaveAdmission = null;
            if (revokeCacheClaim)
            {
                pendingSaveCacheClaim = null;
                saveCacheClaimFinalized = true;
            }
        }

        // Events
        public static event Action<float> OnTransferProgress;
        public static event Action<SaveSlotData> OnSaveReceived;
        public static event Action<string> OnTransferError;

        public static bool IsTransferActive => expectedChunks > 0 && receivedChunks < expectedChunks;
        public static float LastTransferProgress => lastTransferProgress;
        public static int ReceivedChunks => receivedChunks;
        public static int ExpectedChunks => expectedChunks;
        
        /// <summary>
        /// Host: Set the save slot to send to clients (call before game starts loading)
        /// </summary>
        public static void SetHostSaveSlot(SaveSlotData slot)
        {
            hostSaveSlotToSend = slot;
            CoopMod.Logger.LogInfo($"[SaveTransfer] Host save slot set: {slot?.filename_no_extension ?? "null"}");
        }
        
        /// <summary>
        /// Host: Send save data to a specific client
        /// </summary>
        public static void SendSaveToClient(
            CSteamID clientID, SaveSlotData slot, Func<bool> maySend = null)
        {
            if (slot == null)
            {
                if (maySend == null || maySend())
                    CoopMod.Logger.LogError("[SaveTransfer] Cannot send null save slot");
                return;
            }

            // Modern campaign slots have their own authenticated opcode-124
            // transfer lane. Never let a direct or delayed legacy caller turn a
            // marked campaign into 40..44 save bytes.
            if (SteamP2PManager.ClassifyCheckpointSlot(
                    slot.filename_no_extension) !=
                SteamP2PManager.CheckpointSlotMarker.Legacy)
                return;

            HostSaveTransferTarget target = CaptureHostSaveTransferTarget(slot);
            if (target == null)
                return;
            if (maySend != null && !maySend())
                return;
            if (!EnsureSaveFieldCoverage())
                return;
            if (maySend != null && !maySend())
                return;
            
            try
            {
                if (!IsCurrentHostSaveTransferTarget(target, maySend))
                    return;

                string infoPath = target.SaveFolder + target.Filename + ".info";
                string dataPath = target.SaveFolder + target.Filename + ".dat";
                
                if (!File.Exists(infoPath) || !File.Exists(dataPath))
                {
                    CoopMod.Logger.LogError($"[SaveTransfer] Save files not found: {target.Filename}");
                    return;
                }
                
                // Read files
                if (!IsCurrentHostSaveTransferTarget(target, maySend))
                    return;
                string infoJson = File.ReadAllText(infoPath);
                if (!IsCurrentHostSaveTransferTarget(target, maySend))
                    return;
                byte[] saveData = File.ReadAllBytes(dataPath);
                int worldSeed = ResolveHostWorldSeed(slot, saveData);
                if (!IsCurrentHostSaveTransferTarget(target, maySend))
                    return;
                
                CoopMod.Logger.LogInfo($"[SaveTransfer] Sending save to client. Info: {infoJson.Length} bytes, Data: {saveData.Length} bytes");
                
                if (!IsCurrentHostSaveTransferTarget(target, maySend))
                    return;
                // The client refuses a transfer over the bound chunk by chunk;
                // say so here instead of pacing every chunk to be refused.
                if (saveData.Length > SaveStringLanePolicy.MaxTransferBytes)
                {
                    CoopMod.Logger.LogError(
                        $"[SaveTransfer] Not sending the save to {clientID}: {saveData.Length} bytes is over " +
                        $"the {SaveStringLanePolicy.MaxTransferBytes}-byte transfer limit");
                    return;
                }

                // Calculate chunks
                int totalChunks = (int)Math.Ceiling(saveData.Length / (double)CHUNK_SIZE);
                CoopMod.Logger.LogInfo($"[SaveTransfer] Sending {totalChunks} chunks");

                // Every message of the transfer, its identity, metadata and
                // positions first, is paced through the reliable queues, which
                // hold less than a large save's encoded chunks: a refused message
                // is offered again, never skipped, and nothing overtakes it.
                var leading = new List<string>(3);
                string identity = BuildSaveIdentityMessage(target.Filename, worldSeed);
                if (identity != null)
                    leading.Add(identity);
                leading.Add($"{MSG_SAVE_INFO}|{infoJson}");
                string positions = BuildCoopPositionsMessage(slot);
                if (positions != null)
                    leading.Add(positions);
                if (!IsCurrentHostSaveTransferTarget(target, maySend))
                    return;
                StartOutgoingSaveTransfer(clientID, leading.ToArray(), saveData, totalChunks,
                    $"{MSG_SAVE_COMPLETE}|{saveData.Length}",
                    () => IsCurrentHostSaveTransferTarget(target, maySend));
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[SaveTransfer] Error sending save: {ex.Message}");
            }
        }

        private static HostSaveTransferTarget CaptureHostSaveTransferTarget(
            SaveSlotData slot)
        {
            if (slot == null)
                return null;
            string filename = slot.filename_no_extension;
            try
            {
                string saveFolder = PlatformSpecific.GetSaveFolder();
                if (!string.Equals(filename, slot.filename_no_extension,
                        StringComparison.Ordinal))
                    return null;
                return new HostSaveTransferTarget(slot, filename, saveFolder);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsCurrentHostSaveTransferTarget(
            HostSaveTransferTarget target)
        {
            if (target?.Slot == null ||
                !ReferenceEquals(GetHostSlotToSend(), target.Slot))
                return false;

            string currentFolder = PlatformSpecific.GetSaveFolder();
            if (!string.Equals(target.SaveFolder, currentFolder,
                    StringComparison.Ordinal) ||
                !string.Equals(target.Filename,
                    target.Slot.filename_no_extension, StringComparison.Ordinal) ||
                !ReferenceEquals(GetHostSlotToSend(), target.Slot))
                return false;

            return ManualSavePublication.IsVisibleInDiscovery(
                target.SaveFolder, target.Filename);
        }

        private static bool IsCurrentHostSaveTransferTarget(
            HostSaveTransferTarget target, Func<bool> mayProceed)
        {
            if (!IsCurrentHostSaveTransferTarget(target))
                return false;
            if (mayProceed != null && !mayProceed())
                return false;

            // mayProceed is an existing admission callback and may reenter,
            // replace the selected slot/folder, or publish a conflicting marker.
            return IsCurrentHostSaveTransferTarget(target);
        }

        /// <summary>
        /// The position-sidecar message of a transfer (an empty payload clears the
        /// client's), or null when the sidecar cannot be read.
        /// </summary>
        private static string BuildCoopPositionsMessage(SaveSlotData slot)
        {
            try
            {
                string sidecarJson = MultiplayerSavePositions.ReadSidecarJson(slot?.filename_no_extension);
                string payload = string.IsNullOrEmpty(sidecarJson)
                    ? string.Empty
                    : Convert.ToBase64String(Encoding.UTF8.GetBytes(sidecarJson));

                if (string.IsNullOrEmpty(sidecarJson))
                {
                    CoopMod.Logger.LogInfo($"[SaveTransfer] No multiplayer position sidecar for '{slot?.filename_no_extension}', sending clear marker");
                }
                else
                {
                    CoopMod.Logger.LogInfo($"[SaveTransfer] Sending multiplayer position sidecar for '{slot?.filename_no_extension}' ({sidecarJson.Length} bytes)");
                }
                return $"{MSG_SAVE_COOP_POSITIONS}|{payload}";
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[SaveTransfer] Failed to prepare multiplayer position sidecar: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Paces one legacy save transfer's messages, in order, and its final
        /// message through a send that can refuse. The caller numbers the
        /// messages before the final one (the transfer's identity, metadata and
        /// positions, then its chunks). One peer's transport queue holds about
        /// 16 MiB, less than a large save's encoded chunks, so the save is not
        /// queued in one go: a refused message is offered again after
        /// <see cref="RetryDelaySeconds"/>, never skipped, every message precedes
        /// the final one, and a transfer whose offer is refused when nothing was
        /// accepted for <see cref="StallSeconds"/> stops instead of waiting for
        /// ever. Free of Steam and Unity: the caller supplies the clock, the
        /// sends and whether the transfer may still continue.
        /// </summary>
        internal sealed class SaveChunkPacer
        {
            /// <summary>How long a refused message waits before it is offered again.</summary>
            internal const double RetryDelaySeconds = 0.25;

            /// <summary>How long a transfer may have nothing accepted before it stops.</summary>
            internal const double StallSeconds = 30.0;

            /// <summary>The most messages one per-frame pump offers.</summary>
            internal const int MaxMessagesPerPump = 16;

            internal enum State
            {
                /// <summary>Messages remain; pump again later.</summary>
                Sending,
                /// <summary>Every message, the final one last, was accepted.</summary>
                Complete,
                /// <summary>The caller said the transfer may not continue.</summary>
                Cancelled,
                /// <summary>Nothing was accepted for <see cref="StallSeconds"/>.</summary>
                Stalled
            }

            private readonly int totalChunks;
            private int nextChunk;
            private double nextAttemptAt;
            private double lastAcceptedAt;

            /// <summary>
            /// A transfer of <paramref name="totalChunks"/> messages before its
            /// final one (the leading messages and the chunks), started at
            /// <paramref name="now"/>. A negative count or an unusable clock
            /// reading makes a transfer that has already stopped.
            /// </summary>
            internal SaveChunkPacer(int totalChunks, double now)
            {
                this.totalChunks = totalChunks;
                nextAttemptAt = now;
                lastAcceptedAt = now;
                CurrentState = totalChunks < 0 || !IsUsableClock(now) ? State.Stalled : State.Sending;
            }

            internal State CurrentState { get; private set; }

            internal int TotalChunks => totalChunks;

            /// <summary>
            /// Messages before the final one accepted so far, in order; the
            /// transfer's leading messages count as well as its chunks.
            /// </summary>
            internal int ChunksAccepted => nextChunk;

            /// <summary>
            /// Offers the next messages in order, message 0 to the last and then
            /// the final one, at most <paramref name="maxMessages"/> of them. Stops at
            /// the first refusal and offers that message again no sooner than
            /// <see cref="RetryDelaySeconds"/> later. <paramref name="mayContinue"/>
            /// is asked before every offer; once it says no, nothing more is sent.
            /// </summary>
            internal State Pump(double now, int maxMessages, Func<bool> mayContinue,
                Func<int, bool> trySendChunk, Func<bool> trySendCompletion)
            {
                if (CurrentState != State.Sending)
                    return CurrentState;
                if (mayContinue == null || trySendChunk == null || trySendCompletion == null)
                    return CurrentState = State.Cancelled;
                // An unusable reading, or one before the retry time, decides
                // nothing. A stall is judged on a refused offer, so a long gap
                // between pumps (a frame hitch) still makes one offer first.
                if (!IsUsableClock(now) || now < nextAttemptAt)
                    return CurrentState;

                for (int offered = 0; offered < maxMessages; offered++)
                {
                    if (!mayContinue())
                        return CurrentState = State.Cancelled;
                    bool accepted = nextChunk < totalChunks
                        ? trySendChunk(nextChunk)
                        : trySendCompletion();
                    if (!accepted)
                    {
                        if (now - lastAcceptedAt >= StallSeconds)
                            return CurrentState = State.Stalled;
                        nextAttemptAt = now + RetryDelaySeconds;
                        return CurrentState;
                    }

                    lastAcceptedAt = now;
                    if (nextChunk < totalChunks)
                    {
                        nextChunk++;
                        continue;
                    }
                    return CurrentState = State.Complete;
                }
                return CurrentState;
            }

            private static bool IsUsableClock(double now) =>
                !double.IsNaN(now) && !double.IsInfinity(now);
        }

        // The legacy save transfers this host is sending, one per client. A new
        // transfer to a client replaces the one before it; a client that becomes
        // unavailable, a transfer that may no longer continue, and the end of the
        // session drop them.
        private static readonly Dictionary<ulong, OutgoingSaveTransfer> outgoingSaveTransfers =
            new Dictionary<ulong, OutgoingSaveTransfer>();

        private sealed class OutgoingSaveTransfer
        {
            internal CSteamID Client;
            // The identity, metadata and positions, offered before any chunk.
            internal string[] Leading;
            internal byte[] SaveData;
            internal int SaveChunks;
            // SAVE_COMPLETE after the chunks, or SAVE_CACHED for a cached reply.
            internal string Final;
            internal Func<bool> MayContinue;
            internal SaveChunkPacer Pacer;
        }

        /// <summary>Clients this host is still sending a legacy save to.</summary>
        internal static int OutgoingSaveTransferCount => outgoingSaveTransfers.Count;

        private static void StartOutgoingSaveTransfer(CSteamID clientID, string[] leading,
            byte[] saveData, int totalChunks, string final, Func<bool> mayContinue)
        {
            if (clientID == CSteamID.Nil || leading == null || final == null ||
                totalChunks < 0 || (totalChunks > 0 && saveData == null))
                return;
            var transfer = new OutgoingSaveTransfer
            {
                Client = clientID,
                Leading = leading,
                SaveData = saveData,
                SaveChunks = totalChunks,
                Final = final,
                MayContinue = mayContinue,
                Pacer = new SaveChunkPacer(leading.Length + totalChunks, Time.realtimeSinceStartup)
            };
            outgoingSaveTransfers[clientID.m_SteamID] = transfer;
            // The first offer queues as much as the transport takes now, as the
            // single loop did; what it refuses follows from the frame pump.
            PumpOutgoingSaveTransfer(transfer, int.MaxValue);
        }

        private static void PumpOutgoingSaveTransfers()
        {
            if (outgoingSaveTransfers.Count == 0)
                return;
            // A send can reach the release path, which forgets a transfer, so the
            // table is not walked while it is pumped.
            var transfers = new List<OutgoingSaveTransfer>(outgoingSaveTransfers.Values);
            for (int i = 0; i < transfers.Count; i++)
                PumpOutgoingSaveTransfer(transfers[i], SaveChunkPacer.MaxMessagesPerPump);
        }

        private static void ForgetOutgoingSaveTransfer(CSteamID client)
        {
            outgoingSaveTransfers.Remove(client.m_SteamID);
        }

        private static void ClearOutgoingSaveTransfers()
        {
            outgoingSaveTransfers.Clear();
        }

        private static void PumpOutgoingSaveTransfer(OutgoingSaveTransfer transfer, int maxMessages)
        {
            if (!IsOutgoingSaveTransferHeld(transfer))
                return;
            SaveChunkPacer.State state;
            try
            {
                state = transfer.Pacer.Pump(Time.realtimeSinceStartup, maxMessages,
                    () => IsOutgoingSaveTransferHeld(transfer) &&
                          (transfer.MayContinue == null || transfer.MayContinue()),
                    index => TrySendOutgoingSaveMessage(transfer, index),
                    () => TrySendSaveLaneMessage(transfer.Client, transfer.Final));
            }
            catch (Exception ex)
            {
                // A failing send or check must not throw out of every frame's
                // tick: the transfer stops, and the client's own timeout recovers.
                if (IsOutgoingSaveTransferHeld(transfer))
                    outgoingSaveTransfers.Remove(transfer.Client.m_SteamID);
                CoopMod.Logger.LogWarning(
                    $"[SaveTransfer] Stopped the save transfer to {transfer.Client} after an error: {ex.Message}");
                Network.NetworkDiagnostics.RecordError("SaveTransfer", "outgoing_transfer_fault");
                return;
            }
            if (state == SaveChunkPacer.State.Sending)
                return;

            // Still held means the transfer itself ended; one replaced or
            // forgotten in the meantime ends silently.
            bool held = IsOutgoingSaveTransferHeld(transfer);
            if (held)
                outgoingSaveTransfers.Remove(transfer.Client.m_SteamID);
            int chunksAccepted = Math.Max(0, transfer.Pacer.ChunksAccepted - transfer.Leading.Length);
            if (state == SaveChunkPacer.State.Complete)
            {
                CoopMod.Logger.LogInfo(
                    $"[SaveTransfer] Save transfer queued for {transfer.Client}: {transfer.SaveChunks} chunks " +
                    "and the final message");
            }
            else if (state == SaveChunkPacer.State.Stalled)
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveTransfer] Stopped the save transfer to {transfer.Client}: nothing was accepted for " +
                    $"{SaveChunkPacer.StallSeconds:0} s after {chunksAccepted} of {transfer.SaveChunks} chunks");
                Network.NetworkDiagnostics.RecordError("SaveTransfer", "outgoing_transfer_stalled");
            }
            else if (held)
            {
                CoopMod.Logger.LogInfo(
                    $"[SaveTransfer] Stopped the save transfer to {transfer.Client}: its request or target is no " +
                    $"longer current, after {chunksAccepted} of {transfer.SaveChunks} chunks");
            }
        }

        private static bool IsOutgoingSaveTransferHeld(OutgoingSaveTransfer transfer) =>
            outgoingSaveTransfers.TryGetValue(transfer.Client.m_SteamID, out OutgoingSaveTransfer held) &&
            ReferenceEquals(held, transfer);

        private static bool TrySendOutgoingSaveMessage(OutgoingSaveTransfer transfer, int index)
        {
            if (index < transfer.Leading.Length)
                return TrySendSaveLaneMessage(transfer.Client, transfer.Leading[index]);
            int chunk = index - transfer.Leading.Length;
            int offset = chunk * CHUNK_SIZE;
            int length = transfer.SaveData == null ? 0 : Math.Min(CHUNK_SIZE, transfer.SaveData.Length - offset);
            if (offset < 0 || length <= 0)
                return false;
            return TrySendSaveLaneMessage(transfer.Client,
                $"{MSG_SAVE_DATA_CHUNK}|{chunk}|{transfer.SaveChunks}|" +
                Convert.ToBase64String(transfer.SaveData, offset, length));
        }

        // The mod implements this with the transport's answer
        // (SaveTransferManager.SaveLaneSend.cs). A harness without an
        // implementation keeps the plain send, whose answer it cannot see, and
        // counts every message as accepted.
        static partial void SendSaveLaneMessage(CSteamID client, string message,
            ref bool handled, ref bool accepted);

        private static bool TrySendSaveLaneMessage(CSteamID client, string message)
        {
            bool handled = false;
            bool accepted = false;
            SendSaveLaneMessage(client, message, ref handled, ref accepted);
            if (handled)
                return accepted;
            Network.SteamP2PManager.Instance?.SendP2PMessage(client, message);
            return true;
        }

        /// <summary>
        /// The stable save-identity message of a transfer, or null (with a
        /// warning) when the slot or world seed cannot be named.
        /// </summary>
        private static string BuildSaveIdentityMessage(string hostSlotFilename, int worldSeed)
        {
            string normalizedSlot = (hostSlotFilename ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(normalizedSlot) || normalizedSlot.Length > 256 || worldSeed < 0)
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveTransfer] Could not send stable save identity " +
                    $"(slot='{normalizedSlot}', world={worldSeed})");
                return null;
            }

            string encodedSlot = Convert.ToBase64String(
                Encoding.UTF8.GetBytes(normalizedSlot));
            CoopMod.Logger.LogInfo(
                $"[SaveTransfer] Sending stable save identity: " +
                $"host_slot='{normalizedSlot}', world={worldSeed}");
            return $"{MSG_SAVE_IDENTITY}|{encodedSlot}|{worldSeed}";
        }

        private static int ResolveHostWorldSeed(
            SaveSlotData slot,
            byte[] saveData = null)
        {
            SaveSlotData activeSlot = MainGame.me?.save_slot;
            GameSave activeSave = MainGame.me?.save;
            if (slot != null && activeSlot != null && activeSave != null &&
                string.Equals(
                    slot.filename_no_extension,
                    activeSlot.filename_no_extension,
                    StringComparison.Ordinal))
            {
                return activeSave.dungeon_seed;
            }

            return saveData != null && saveData.Length > 0
                ? SaveHashCache.ComputeWorldSeed(saveData)
                : SaveHashCache.ComputeSlotWorldSeed(
                    slot?.filename_no_extension);
        }
        
        /// <summary>
        /// Client: Request save data from host.
        /// If a cached save exists for this host, the cached hash is sent with the
        /// request; the host will short-circuit with MSG_SAVE_CACHED when the hash
        /// matches its current save, avoiding a full re-download.
        /// </summary>
        public static void RequestSaveFromHost(CSteamID hostID)
        {
            WorldEntryLoadAttempt currentAttempt =
                Network.SteamP2PManager.Instance?.ActiveWorldEntryAttempt;
            if (IsLegacyCheckpointRequest(currentAttempt) &&
                !EnsureSaveFieldCoverage())
                return;
            RetireCheckpointTransferRequest(null);
            awaitingFullTransferAfterCacheRefusal = false;
            receivedSaveLoadGeneration++;
            int requestGeneration = receivedSaveLoadGeneration;
            receivedSaveRequestContext = null;
            RevokeReceivedSaveEvidence(revokeCacheClaim: true);
            saveCacheClaimFinalized = false;
            ClearReceiveBuffer();
            pendingSlotData = null;
            receiveStarted = false;
            stalledTransferRestarts = 0;
            pendingSenderHost = hostID;
            pendingSaveFilename = null;
            pendingHostSlotFilename = null;
            pendingWorldSeed = -1;
            transferCompletionReceived = false;
            lastInvalidatedPeer = CSteamID.Nil;
            lastInvalidationRestartAt = 0f;
            pendingCoopPositionsReceived = false;
            pendingCoopPositionsJson = null;
            lastTransferProgress = 0f;
            if (hostID == CSteamID.Nil)
            {
                OnTransferError?.Invoke("The current lobby host is unavailable.");
                return;
            }

            ReceivedSaveRequestContext request = CaptureReceivedSaveRequestContext(
                hostID, requestGeneration);
            if (requestGeneration != receivedSaveLoadGeneration)
                return;
            receivedSaveRequestContext = request;
            if (!IsReceivedSaveRequestContextCurrent(request))
            {
                if (requestGeneration != receivedSaveLoadGeneration ||
                    !ReferenceEquals(receivedSaveRequestContext, request))
                    return;
                receivedSaveRequestContext = null;
                pendingSenderHost = CSteamID.Nil;
                const string error =
                    "The save request is not attached to the current accepted lobby load.";
                CoopMod.Logger.LogWarning("[SaveTransfer] " + error);
                OnTransferError?.Invoke(error);
                return;
            }

            TrackPendingSaveRequest(hostID);
            if (TryCreateModernCheckpointTransferRequest(request,
                    out bool modernRouteHandled))
                return;
            if (modernRouteHandled)
            {
                RetireCheckpointTransferRequest(request);
                ClearPendingSaveRequest();
                const string modernError =
                    "This checkpoint transfer could not be started on the authenticated modern route.";
                CoopMod.Logger.LogWarning("[SaveTransfer] " + modernError);
                OnTransferError?.Invoke(modernError);
                return;
            }

            SendSaveRequest(hostID, retry: false);
        }

        /// <summary>
        /// Entrant: requests exactly the announced H2 of the bound admitted
        /// enrollment on the authenticated modern lane. Returns false when the
        /// request never started; later failures go to the binding, never to
        /// the lobby UI's legacy handlers.
        /// </summary>
        internal static bool RequestBootstrapH2FromHost(CSteamID hostID,
            INativeBootstrapEntrantH2Binding binding, out string error)
        {
            error = "the new-game world request could not start";
            if (hostID == CSteamID.Nil || binding?.Attempt == null ||
                hostID.m_SteamID != binding.Attempt.HostSteamId || !binding.IsCurrent())
                return false;
            RetireCheckpointTransferRequest(null);
            awaitingFullTransferAfterCacheRefusal = false;
            receivedSaveLoadGeneration++;
            int requestGeneration = receivedSaveLoadGeneration;
            receivedSaveRequestContext = null;
            RevokeReceivedSaveEvidence(revokeCacheClaim: true);
            saveCacheClaimFinalized = false;
            ClearReceiveBuffer();
            pendingSlotData = null;
            receiveStarted = false;
            stalledTransferRestarts = 0;
            pendingSenderHost = hostID;
            pendingSaveFilename = null;
            pendingHostSlotFilename = null;
            pendingWorldSeed = -1;
            transferCompletionReceived = false;
            lastInvalidatedPeer = CSteamID.Nil;
            lastInvalidationRestartAt = 0f;
            pendingCoopPositionsReceived = false;
            pendingCoopPositionsJson = null;
            lastTransferProgress = 0f;

            ReceivedSaveRequestContext request = CaptureReceivedSaveRequestContext(
                hostID, requestGeneration, binding);
            if (requestGeneration != receivedSaveLoadGeneration)
                return false;
            receivedSaveRequestContext = request;
            if (!IsReceivedSaveRequestContextCurrent(request))
            {
                if (requestGeneration == receivedSaveLoadGeneration &&
                    ReferenceEquals(receivedSaveRequestContext, request))
                {
                    receivedSaveRequestContext = null;
                    pendingSenderHost = CSteamID.Nil;
                }
                error = "the new-game world request is not attached to the current accepted load";
                return false;
            }

            TrackPendingSaveRequest(hostID);
            if (TryCreateBootstrapCheckpointTransferRequest(request))
            {
                error = string.Empty;
                return true;
            }
            RetireCheckpointTransferRequest(request);
            ClearPendingSaveRequest();
            if (ReferenceEquals(receivedSaveRequestContext, request))
            {
                receivedSaveRequestContext = null;
                pendingSenderHost = CSteamID.Nil;
            }
            error = "the new-game world request could not start on the authenticated modern route";
            return false;
        }

        /// <summary>
        /// Passive: the bound entrant's own H2 request row is still the live
        /// receive operation. A row that retired silently before native
        /// handoff leaves its route to end the load.
        /// </summary>
        internal static bool IsBootstrapH2AcquisitionCurrent(
            INativeBootstrapEntrantH2Binding binding)
        {
            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            return binding != null && row != null && !row.Retired &&
                ReferenceEquals(row.Request?.Bootstrap, binding) &&
                ReferenceEquals(receivedSaveRequestContext, row.Request) &&
                row.IsPassiveCurrent();
        }

        /// <summary>
        /// Releases an incomplete receive that stopped making progress. The
        /// request retry budget is reset because the previous attempt did not
        /// fail by response timeout: it stalled mid-transfer, so one fresh
        /// attempt against the same host is allowed.
        /// </summary>
        private static void ExpireStalledTransfer()
        {
            if (!receiveStarted || transferCompletionReceived || pendingSenderHost == CSteamID.Nil)
                return;

            float now = Time.realtimeSinceStartup;
            if (now - lastTransferProgressAt <= STALLED_TRANSFER_TIMEOUT_SECONDS)
                return;

            CSteamID host = pendingSenderHost;
            RevokeReceivedSaveEvidence(revokeCacheClaim: false);
            ClearReceiveBuffer();
            pendingSlotData = null;
            pendingSaveFilename = null;
            pendingHostSlotFilename = null;
            pendingWorldSeed = -1;
            pendingCoopPositionsReceived = false;
            pendingCoopPositionsJson = null;
            receiveStarted = false;
            lastTransferProgress = 0f;
            lastTransferProgressAt = 0f;
            transferCompletionReceived = false;
            CoopMod.Logger.LogWarning(
                "[SaveTransfer] Released a stalled incomplete save transfer; retrying");
            Network.NetworkDiagnostics.RecordError(
                "SaveTransfer", "stalled_incomplete_transfer");

            if (stalledTransferRestarts++ == 0)
            {
                TrackPendingSaveRequest(host);
                nextSaveRequestRetryAt = now;
            }
            else
            {
                Reset();
                OnTransferError?.Invoke("Save transfer stalled again after retrying");
            }
        }

        public static void UpdateRetry()
        {
            // The host side: offer the next chunks of each outgoing transfer.
            PumpOutgoingSaveTransfers();

            // Modern reserved checkpoint slots own a separate, progress-based
            // clock. Keep the legacy 40–44 retry/timeout behavior unchanged.
            if (UpdateCheckpointTransferRetry()) return;

            ExpireStalledTransfer();

            // A passive typed replica is durable storage custody only. Do not
            // fall back to the legacy loader or keep requesting the same bytes;
            // a later received-entry admission owns gameplay continuation.
            if (pendingCheckpointTransferRequest?.PassiveInstalled == true)
                return;

            if (pendingRequestHost == CSteamID.Nil || IsTransferActive)
                return;

            float now = Time.realtimeSinceStartup;
            if (now < nextSaveRequestRetryAt)
                return;

            if (saveRequestRetryCount >= MAX_SAVE_REQUEST_RETRIES)
            {
                string error = $"No save transfer response from host after {MAX_SAVE_REQUEST_RETRIES} retries";
                CoopMod.Logger.LogWarning($"[SaveTransfer] {error}");
                Network.NetworkDiagnostics.RecordError("SaveTransfer", error);
                // Terminal failure revokes the receive before user/UI callbacks.
                // A delayed response must not write a save after cancellation,
                // and a callback may safely start a different request.
                Reset();
                OnTransferError?.Invoke(error);
                return;
            }

            saveRequestRetryCount++;
            nextSaveRequestRetryAt = now + SAVE_REQUEST_RETRY_INTERVAL_SECONDS;
            SendSaveRequest(pendingRequestHost, retry: true);
        }

        private static void TrackPendingSaveRequest(CSteamID hostID)
        {
            pendingRequestHost = hostID;
            nextSaveRequestRetryAt = Time.realtimeSinceStartup + SAVE_REQUEST_RETRY_INTERVAL_SECONDS;
            saveRequestRetryCount = 0;
        }

        private static void ClearPendingSaveRequest()
        {
            pendingRequestHost = CSteamID.Nil;
            nextSaveRequestRetryAt = 0f;
            saveRequestRetryCount = 0;
        }

        private static void DisarmPendingSaveRequest()
        {
            pendingRequestHost = CSteamID.Nil;
            nextSaveRequestRetryAt = 0f;
        }

        private static void MarkHostSaveResponse(CSteamID senderID)
        {
            if (awaitingFullTransferAfterCacheRefusal)
            {
                awaitingFullTransferAfterCacheRefusal = false;
                receiveStarted = true;
                lastTransferProgressAt = Time.realtimeSinceStartup;
                return;
            }
            if (pendingRequestHost == CSteamID.Nil || pendingRequestHost == senderID)
                DisarmPendingSaveRequest();
            receiveStarted = true;
            lastTransferProgressAt = Time.realtimeSinceStartup;
        }

        private static void MarkTransferComplete()
        {
            awaitingFullTransferAfterCacheRefusal = false;
            transferCompletionReceived = true;
            pendingSenderHost = CSteamID.Nil;
            ClearPendingSaveRequest();
            ClearReceiveBuffer();
            receiveStarted = false;
        }

        private static void ClearReceiveBuffer()
        {
            receivedSaveData = null;
            receivedChunkLengths = null;
            expectedChunks = 0;
            receivedChunks = 0;
        }

        private static void SendSaveRequest(CSteamID hostID, bool retry)
        {
            ReceivedSaveRequestContext request = receivedSaveRequestContext;
            if (hostID == CSteamID.Nil || request == null || request.Host != hostID ||
                !IsReceivedSaveRequestContextCurrent(request))
                return;

            // An entrant's empty new-game slot would classify as legacy; its
            // only route is the exact announced H2 on the modern lane.
            if (request.Bootstrap != null)
            {
                TryCreateBootstrapCheckpointTransferRequest(request);
                return;
            }

            SteamP2PManager.CheckpointSlotMarker checkpointMarker =
                SteamP2PManager.ClassifyCheckpointSlot(request.Attempt.SaveSlotName);
            if (checkpointMarker != SteamP2PManager.CheckpointSlotMarker.Legacy)
            {
                // Marked modern requests never enter the legacy 40–44 cache and
                // save path, even if their modern route is unavailable on retry.
                TryCreateModernCheckpointTransferRequest(request, out _);
                return;
            }
            if (!IsCurrentReceivedSaveOperation(request)) return;

            if (!saveCacheClaimFinalized)
            {
                saveCacheClaimFinalized = true;
                SaveHashCache.Entry cached = SaveHashCache.Get(hostID.m_SteamID);
                ulong cachedHost = cached?.hostId ?? 0UL;
                string cachedHostSlot = cached?.hostSlotFilename;
                int cachedWorldSeed = cached?.worldSeed ?? -1;
                string cachedLocalSlot = cached?.slotFilename;
                string cachedHash = cached?.hash;
                string cachedRealTime = cached?.realTime;
                if (IsCurrentReceivedSaveOperation(request) && cached != null &&
                    cachedHost == hostID.m_SteamID &&
                    !string.IsNullOrWhiteSpace(cachedHostSlot) &&
                    cachedWorldSeed >= 0 &&
                    !string.IsNullOrWhiteSpace(cachedLocalSlot) &&
                    string.Equals(cachedHostSlot,
                        request.Attempt.SaveSlotName, StringComparison.Ordinal))
                {
                    try
                    {
                        string folder = PlatformSpecific.GetSaveFolder();
                        if (!IsCurrentReceivedSaveOperation(request))
                            return;
                        bool matches = ReceivedSaveContentProof.TryFromExpectedFile(
                            folder, cachedLocalSlot, cachedHash,
                            out ReceivedSaveContentProof proof);
                        if (matches && IsCurrentReceivedSaveOperation(request))
                        {
                            string currentFolder = PlatformSpecific.GetSaveFolder();
                            if (IsCurrentReceivedSaveOperation(request) &&
                                string.Equals(currentFolder, folder,
                                    StringComparison.Ordinal))
                            {
                                pendingSaveCacheClaim = new ReceivedSaveCacheClaim(
                                    request, cachedHostSlot, cachedWorldSeed,
                                    cachedLocalSlot, proof.Digest, cachedRealTime,
                                    folder, proof);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogWarning(
                            "[SaveTransfer] Could not verify cached save for request: " +
                            ex.Message);
                    }
                }

                if (cached != null && pendingSaveCacheClaim == null)
                {
                    CoopMod.Logger.LogWarning(
                        $"[SaveTransfer] Cached save slot '{cached.slotFilename}' " +
                        "did not match the current bounded receive claim; requesting a full copy");
                }
            }

            ReceivedSaveCacheClaim claim = pendingSaveCacheClaim;
            if (claim != null && !IsCurrentReceivedSaveCacheClaim(claim))
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveTransfer] Cached claim for '{claim.LocalSlotFilename}' " +
                    "changed before request send; cache reuse is disabled for this request");
                if (IsCurrentReceivedSaveOperation(request) &&
                    ReferenceEquals(pendingSaveCacheClaim, claim))
                    pendingSaveCacheClaim = null;
                if (!IsCurrentReceivedSaveOperation(request))
                    return;
            }

            claim = pendingSaveCacheClaim;
            if (claim != null && IsCurrentReceivedSaveOperation(request))
            {
                CoopMod.Logger.LogInfo(
                    $"[SaveTransfer] {(retry ? "Retrying" : "Requesting")} save from host " +
                    $"(verified cached slot='{claim.LocalSlotFilename}', hash={ShortHash(claim.Hash)})");
                Network.SteamP2PManager.Instance?.SendP2PMessage(
                    hostID, $"{MSG_REQUEST_SAVE_HASHED}|{claim.Hash}");
                return;
            }

            if (!IsCurrentReceivedSaveOperation(request))
                return;
            CoopMod.Logger.LogInfo(
                $"[SaveTransfer] {(retry ? "Retrying" : "Requesting")} save from host " +
                "(no verified cache)...");
            Network.SteamP2PManager.Instance?.SendP2PMessage(hostID, MSG_REQUEST_SAVE);
        }

        private static bool IsCurrentReceivedSaveCacheClaim(
            ReceivedSaveCacheClaim claim)
        {
            if (claim == null || !ReferenceEquals(pendingSaveCacheClaim, claim) ||
                !saveCacheClaimFinalized ||
                !IsCurrentReceivedSaveOperation(claim.Request))
                return false;

            try
            {
                return claim.Host == claim.Request.Host &&
                    claim.HostSlotFilename == claim.Request.Attempt.SaveSlotName &&
                    claim.WorldSeed >= 0 &&
                    !string.IsNullOrWhiteSpace(claim.LocalSlotFilename) &&
                    string.Equals(PlatformSpecific.GetSaveFolder(), claim.SaveFolder,
                        StringComparison.Ordinal) &&
                    claim.Proof != null && claim.Proof.MatchesFile(
                        claim.SaveFolder, claim.LocalSlotFilename) &&
                    IsCurrentReceivedSaveOperation(claim.Request);
            }
            catch
            {
                return false;
            }
        }

        private static void RequestFullTransferAfterCacheRefusal(
            CSteamID senderID, ReceivedSaveRequestContext request)
        {
            if (senderID == CSteamID.Nil || request == null ||
                request.Host != senderID ||
                !IsCurrentReceivedSaveOperation(request))
                return;

            // SAVE_CACHED carries no request token/hash. Once this advertised
            // claim is refused, this local request can only ask for full data.
            pendingSaveCacheClaim = null;
            saveCacheClaimFinalized = true;
            if (pendingRequestHost != CSteamID.Nil && pendingRequestHost != senderID)
                return;
            // A prior identity response may have disarmed the retry timer. Keep
            // its consumed retry count, but allow this same local request to
            // await the required plain transfer.
            pendingRequestHost = senderID;
            nextSaveRequestRetryAt = Time.realtimeSinceStartup +
                SAVE_REQUEST_RETRY_INTERVAL_SECONDS;
            awaitingFullTransferAfterCacheRefusal = true;
            if (!IsCurrentReceivedSaveOperation(request))
                return;
            Network.SteamP2PManager.Instance?.SendP2PMessage(
                senderID, MSG_REQUEST_SAVE);
        }

        private static string ShortHash(string hash)
        {
            if (string.IsNullOrEmpty(hash))
                return "missing";

            return hash.Substring(0, Math.Min(12, hash.Length)) + "...";
        }
        
        // The binary save opcodes are refused, not received. A refusal is logged
        // at most this many times between resets, so a stream of frames cannot
        // flood the log.
        private const int MaxRefusedBinarySaveFrameWarnings = 8;
        private static int refusedBinarySaveFrameWarnings;

        /// <summary>
        /// The binary save opcodes (SaveRequest to SaveAck, 40 to 44) stay
        /// reserved in the opcode table, but nothing sends them and this is no
        /// receive route: the legacy save lane is the string lane
        /// (<c>HandleMessage</c>) and a typed campaign's checkpoint travels on
        /// opcode 124. Every frame is refused, whatever its sender, the local
        /// role or the session, before it is read, so none can start a host
        /// send or begin, feed, finish or reset a receive.
        /// </summary>
        public static void HandleBinaryMessage(CSteamID senderID, Network.Op op, byte[] data, int length)
        {
            if (refusedBinarySaveFrameWarnings >= MaxRefusedBinarySaveFrameWarnings)
                return;
            refusedBinarySaveFrameWarnings++;
            bool request = op == Network.Op.SaveRequest;
            CoopMod.Logger.LogWarning(
                $"[SaveTransfer] Refused a binary save {(request ? "request" : "frame")} " +
                $"{op} ({length} bytes) from {senderID.m_SteamID}: opcodes 40-44 are reserved " +
                "and no longer received");
        }

        /// <summary>
        /// Process incoming save transfer messages. The legacy string lane is the
        /// live save path, so it is authorized before anything is parsed or
        /// mutated: only the current lobby owner may send save content to a member,
        /// and only a member may ask the host for a save. A rejected message never
        /// touches transfer state, so a hostile peer cannot reset or hijack an
        /// in-flight legitimate transfer.
        /// </summary>
        /// <returns>The outcome, for the transport's bounded rejection log.</returns>
        public static SaveStringLaneOutcome HandleMessage(
            CSteamID senderID,
            string message,
            out string rejection)
        {
            rejection = string.Empty;
            SaveStringLaneMessage kind = SaveStringLanePolicy.Classify(message);
            if (kind == SaveStringLaneMessage.None)
                return SaveStringLaneOutcome.NotSaveTransfer;
            int dispatchGeneration = receivedSaveLoadGeneration;
            ReceivedSaveRequestContext dispatchRequest = receivedSaveRequestContext;

            // The whole-message bound runs before any parsing, so a bounded amount
            // of work is done no matter how long the payload is.
            if (!SaveStringLanePolicy.TryValidateMessageLength(message, out string reason))
            {
                rejection = SaveStringLanePolicy.DescribeRejection(
                    kind,
                    SaveStringLaneOutcome.RejectedLength,
                    null,
                    null,
                    reason);
                return SaveStringLaneOutcome.RejectedLength;
            }

            Network.SteamLobbyManager lobby = Network.SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || senderID == CSteamID.Nil)
            {
                rejection = SaveStringLanePolicy.DescribeRejection(
                    kind,
                    SaveStringLaneOutcome.RejectedState,
                    null,
                    null,
                    "not in a lobby");
                return SaveStringLaneOutcome.RejectedState;
            }

            bool senderIsHost = Network.SteamP2PManager.IsExactCurrentLobbyOwner(senderID);
            if (!SaveStringLanePolicy.IsAuthorized(kind, lobby.IsHost, senderIsHost))
            {
                rejection = SaveStringLanePolicy.DescribeRejection(
                    kind,
                    SaveStringLaneOutcome.RejectedRole,
                    lobby.IsHost,
                    senderIsHost,
                    null);
                return SaveStringLaneOutcome.RejectedRole;
            }

            // A host-authored payload belongs to the transfer this peer asked for.
            // A straggler from a previous lobby owner is refused before
            // MarkHostSaveResponse clears the request state or a handler resets the
            // receive buffer, so it cannot complete a transfer that is now another
            // host's.
            if (!SaveStringLanePolicy.IsExpectedTransferHost(
                    kind,
                    pendingSenderHost.m_SteamID,
                    senderID.m_SteamID))
            {
                rejection = SaveStringLanePolicy.DescribeRejection(
                    kind,
                    SaveStringLaneOutcome.RejectedState,
                    lobby.IsHost,
                    senderIsHost,
                    $"pending transfer belongs to {pendingSenderHost}");
                return SaveStringLaneOutcome.RejectedState;
            }

            if (SaveStringLanePolicy.IsHostAuthored(kind) &&
                !IsCurrentReceivedSaveOperation(dispatchRequest))
            {
                rejection = SaveStringLanePolicy.DescribeRejection(
                    kind,
                    SaveStringLaneOutcome.RejectedState,
                    lobby.IsHost,
                    senderIsHost,
                    "the accepted local save request is no longer current");
                return SaveStringLaneOutcome.RejectedState;
            }

            string status = string.Empty;
            SaveStringLaneOutcome outcome;
            switch (kind)
            {
                case SaveStringLaneMessage.ClientRequest:
                    outcome = HandleSaveRequest(senderID, message, out status);
                    break;
                case SaveStringLaneMessage.HostSaveCached:
                    string cachedInfo = SaveStringLanePolicy.PayloadAfterSeparator(message);
                    if (!SaveStringLanePolicy.TryValidateInfoCharacters(cachedInfo.Length, out status))
                    {
                        outcome = SaveStringLaneOutcome.RejectedBounds;
                        break;
                    }
                    HandleSaveCached(senderID, message);
                    outcome = SaveStringLaneOutcome.Handled;
                    break;
                case SaveStringLaneMessage.HostSaveIdentity:
                    outcome = HandleSaveIdentity(senderID, message, out status);
                    break;
                case SaveStringLaneMessage.HostSaveCoopPositions:
                    outcome = HandleSaveCoopPositions(senderID, message, out status);
                    break;
                case SaveStringLaneMessage.HostSaveInfo:
                    outcome = HandleSaveInfo(message, out status);
                    break;
                case SaveStringLaneMessage.HostSaveDataChunk:
                    outcome = HandleSaveDataChunk(message, out status);
                    break;
                case SaveStringLaneMessage.HostSaveComplete:
                    outcome = HandleSaveComplete(message, out status);
                    break;
                default:
                    outcome = SaveStringLaneOutcome.RejectedState;
                    status = "unhandled lane message";
                    break;
            }

            if (outcome == SaveStringLaneOutcome.Handled &&
                SaveStringLanePolicy.IsHostAuthored(kind) && !transferCompletionReceived &&
                kind != SaveStringLaneMessage.HostSaveCached &&
                dispatchGeneration == receivedSaveLoadGeneration &&
                ReferenceEquals(receivedSaveRequestContext, dispatchRequest) &&
                IsCurrentReceivedSaveOperation(dispatchRequest) &&
                pendingSenderHost == senderID)
            {
                MarkHostSaveResponse(senderID);
            }
            else if (outcome != SaveStringLaneOutcome.Handled)
            {
                rejection = SaveStringLanePolicy.DescribeRejection(
                    kind,
                    outcome,
                    lobby.IsHost,
                    senderIsHost,
                    status);
            }

            return outcome;
        }

        private static SaveStringLaneOutcome HandleSaveRequest(
            CSteamID clientID,
            string message,
            out string reason)
        {
            reason = string.Empty;
            if (message.Length > SaveStringLanePolicy.MaxRequestCharacters)
            {
                reason = $"request_characters={message.Length}";
                return SaveStringLaneOutcome.RejectedLength;
            }

            // A typed campaign never serves this lane. The refusal is the lane's
            // outcome, so the transport logs it through its bounded per-sender
            // throttle, and it comes before either handler reads a slot, a
            // folder or a hash, or saves.
            if (IsTypedCampaignSession())
            {
                reason = "a typed campaign is served on the checkpoint lane (opcode 124), not on this one";
                return SaveStringLaneOutcome.RejectedState;
            }

            // Order matters: REQUEST_SAVE_HASHED carries a cached hash and is
            // checked before the plain request it starts with.
            if (message.StartsWith(MSG_REQUEST_SAVE_HASHED, StringComparison.Ordinal))
            {
                HandleSaveRequestHashed(clientID, message);
                return SaveStringLaneOutcome.Handled;
            }

            HandleSaveRequest(clientID);
            return SaveStringLaneOutcome.Handled;
        }

        // A typed campaign (a managed coop_<campaign> slot, or a new game whose
        // only checkpoint is the bootstrap H2) never uses this lane: its
        // checkpoint travels on the authenticated opcode-124 lane, and
        // SendSaveToClient refuses its slot. Only a modified peer can ask such
        // a host for a legacy save, and serving it would make the host save its
        // active campaign slot first. The session is named by the world entry
        // in progress and, once that entry is released or revoked with a roster
        // peer, by the slot the lane would save and send (the running game's,
        // else the staged one), so no admission or load state can turn it
        // legacy. This reads no file and no folder.
        private static bool IsTypedCampaignSession()
        {
            WorldEntryLoadAttempt attempt = SteamP2PManager.Instance?.ActiveWorldEntryAttempt;
            if (attempt != null && (attempt.IsNewGame || IsCheckpointSlotName(attempt.SaveSlotName)))
                return true;
            return IsCheckpointSlotName(GetHostSlotToSend()?.filename_no_extension);
        }

        private static bool IsCheckpointSlotName(string slot) =>
            SteamP2PManager.ClassifyCheckpointSlot(slot) != SteamP2PManager.CheckpointSlotMarker.Legacy;

        private static bool IsAdmittedHostSaveRequestSender(CSteamID clientID) =>
            IsAdmittedHostSaveRequestSender(clientID, out _);

        // A member of the initial world-entry roster fetches the host's save
        // while it joins. Once the host has released that world entry, or the
        // entry failed, or there is none, the member's admission no longer
        // lets a request make the host save and stream its slot (product
        // decision of 2026-10-28). The initial roster's admission proof is its
        // WorldEntryLoadAttempt, the same contract the checkpoint lane's
        // admission relies on; any other proof, such as a running join's, is
        // left to its own admission. A refusal is logged at most this many
        // times between resets.
        private const int MaxRefusedLateSaveRequestWarnings = 8;
        private static int refusedLateSaveRequestWarnings;

        private static bool IsStillJoiningSaveRequest(CSteamID clientID, object admissionProof)
        {
            if (!(admissionProof is WorldEntryLoadAttempt initial) ||
                GameLoadSync.Instance?.IsWaitingForAttempt(initial) == true)
                return true;
            if (refusedLateSaveRequestWarnings < MaxRefusedLateSaveRequestWarnings)
            {
                refusedLateSaveRequestWarnings++;
                CoopMod.Logger.LogWarning(
                    $"[SaveTransfer] Refused a save request from {clientID}: its world entry is no longer joining");
            }
            return false;
        }

        private static bool IsAdmittedHostSaveRequestSender(
            CSteamID clientID, out object admissionProof)
        {
            Network.SteamLobbyManager lobby = Network.SteamLobbyManager.Instance;
            Network.SteamP2PManager transport = Network.SteamP2PManager.Instance;
            admissionProof = null;
            return lobby?.IsInLobby == true && lobby.IsHost &&
                transport?.TryCaptureHostSaveRequestAdmission(clientID,
                    out admissionProof) == true;
        }
        
        private static void HandleSaveRequest(CSteamID clientID)
        {
            // A typed campaign is served on the modern lane, whatever the sender's
            // admission says; HandleMessage answers it with the logged outcome.
            if (IsTypedCampaignSession())
                return;

            SaveSlotData slotToSend = GetHostSlotToSend();
            HostSaveTransferTarget target = CaptureHostSaveTransferTarget(slotToSend);
            if (!IsAdmittedHostSaveRequestSender(clientID, out object admissionProof))
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveTransfer] Ignoring save request from non-admitted peer {clientID}");
                return;
            }
            if (!IsStillJoiningSaveRequest(clientID, admissionProof))
                return;

            if (!EnsureSaveFieldCoverage(MainGame.me?.save) ||
                !IsCurrentHostSaveRequestAdmission(clientID, admissionProof))
                return;
            if (slotToSend == null)
            {
                CoopMod.Logger.LogError("[SaveTransfer] No save slot available to send!");
                return;
            }
            if (!IsCurrentHostSaveTransferTarget(target))
                return;
            CoopMod.Logger.LogInfo($"[SaveTransfer] Received save request from {clientID}");
            
            // First try the host's pre-set save slot, then fall back to active save
            if (!IsCurrentHostSaveRequestAdmission(clientID, admissionProof) ||
                !IsCurrentHostSaveTransferTarget(target))
                return;
            
            if (slotToSend != null)
            {
                GameLoadSync.Instance?.NotifyHostSaveTransferStarted();
                if (!IsCurrentHostSaveRequestAdmission(clientID, admissionProof) ||
                    !IsCurrentHostSaveTransferTarget(target))
                    return;
                PrepareHostSlotForTransfer(slotToSend, target,
                    (readySlot, transferTarget) =>
                {
                    if (IsCurrentHostSaveRequestAdmission(clientID, admissionProof) &&
                        IsCurrentHostSaveTransferTarget(transferTarget))
                        SendSaveToClient(clientID, readySlot,
                            () => IsCurrentHostSaveRequestAdmission(clientID, admissionProof) &&
                                  IsCurrentHostSaveTransferTarget(transferTarget));
                }, () => IsCurrentHostSaveRequestAdmission(clientID, admissionProof));
            }
            else
            {
                CoopMod.Logger.LogError("[SaveTransfer] No save slot available to send!");
            }
        }

        /// <summary>
        /// Host: client sent REQUEST_SAVE_HASHED|&lt;clientCachedHash&gt;.
        /// If our current save data hashes to the same value, reply with
        /// SAVE_CACHED|&lt;infoJson&gt; so the client can reuse its cached slot.
        /// Otherwise fall back to the normal full transfer.
        /// </summary>
        private static void HandleSaveRequestHashed(CSteamID clientID, string message)
        {
            // A typed campaign is served on the modern lane, whatever the sender's
            // admission says; HandleMessage answers it with the logged outcome.
            if (IsTypedCampaignSession())
                return;

            SaveSlotData slotToSend = GetHostSlotToSend();
            HostSaveTransferTarget target = CaptureHostSaveTransferTarget(slotToSend);
            if (!IsAdmittedHostSaveRequestSender(clientID, out object admissionProof))
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveTransfer] Ignoring hashed save request from non-admitted peer {clientID}");
                return;
            }
            if (!IsStillJoiningSaveRequest(clientID, admissionProof))
                return;

            if (!EnsureSaveFieldCoverage(MainGame.me?.save) ||
                !IsCurrentHostSaveRequestAdmission(clientID, admissionProof))
                return;
            if (slotToSend == null)
            {
                CoopMod.Logger.LogError("[SaveTransfer] (hashed req) No save slot available to send!");
                return;
            }
            if (!IsCurrentHostSaveTransferTarget(target))
                return;
            string clientHash = string.Empty;
            int sep = message.IndexOf('|');
            if (sep >= 0 && sep < message.Length - 1)
            {
                clientHash = message.Substring(sep + 1);
            }

            if (!IsCurrentHostSaveRequestAdmission(clientID, admissionProof) ||
                !IsCurrentHostSaveTransferTarget(target))
                return;
            if (slotToSend == null)
            {
                CoopMod.Logger.LogError("[SaveTransfer] (hashed req) No save slot available to send!");
                return;
            }

            GameLoadSync.Instance?.NotifyHostSaveTransferStarted();
            if (!IsCurrentHostSaveRequestAdmission(clientID, admissionProof) ||
                !IsCurrentHostSaveTransferTarget(target))
                return;

            PrepareHostSlotForTransfer(slotToSend, target,
                (readySlot, transferTarget) =>
            {
                if (!IsCurrentHostSaveRequestAdmission(clientID, admissionProof) ||
                    !IsCurrentHostSaveTransferTarget(transferTarget))
                    return;
                string hostHash = SaveHashCache.ComputeSlotHash(transferTarget.Filename);
                if (!IsCurrentHostSaveRequestAdmission(clientID, admissionProof) ||
                    !IsCurrentHostSaveTransferTarget(transferTarget))
                    return;

                if (!string.IsNullOrEmpty(clientHash) && !string.IsNullOrEmpty(hostHash) && hostHash == clientHash)
                {
                    try
                    {
                        string infoPath = transferTarget.SaveFolder +
                                          transferTarget.Filename + ".info";
                        if (!IsCurrentHostSaveTransferTarget(transferTarget))
                            return;
                        string infoJson = File.Exists(infoPath) ? File.ReadAllText(infoPath) : readySlot.ToJSON();
                        if (!IsCurrentHostSaveRequestAdmission(clientID, admissionProof) ||
                            !IsCurrentHostSaveTransferTarget(transferTarget))
                            return;
                        string response = $"{MSG_SAVE_CACHED}|{infoJson}";
                        int worldSeed = ResolveHostWorldSeed(readySlot);
                        if (!IsCurrentHostSaveRequestAdmission(clientID, admissionProof) ||
                            !IsCurrentHostSaveTransferTarget(transferTarget))
                            return;
                        var leading = new List<string>(2);
                        string identity = BuildSaveIdentityMessage(transferTarget.Filename, worldSeed);
                        if (identity != null)
                            leading.Add(identity);
                        CoopMod.Logger.LogInfo(
                            $"[SaveTransfer] Client's cached hash matches host save - sending SAVE_CACHED (skip transfer, hash={hostHash.Substring(0, Math.Min(12, hostHash.Length))}...)");
                        string positions = BuildCoopPositionsMessage(readySlot);
                        if (positions != null)
                            leading.Add(positions);
                        if (!IsCurrentHostSaveRequestAdmission(clientID, admissionProof) ||
                            !IsCurrentHostSaveTransferTarget(transferTarget))
                            return;
                        // The identity, the positions and SAVE_CACHED are paced like a
                        // transfer without chunks, so one refusal cannot drop or reorder them.
                        StartOutgoingSaveTransfer(clientID, leading.ToArray(), null, 0, response,
                            () => IsCurrentHostSaveRequestAdmission(clientID, admissionProof) &&
                                  IsCurrentHostSaveTransferTarget(transferTarget));
                        return;
                    }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogError($"[SaveTransfer] Error building SAVE_CACHED response: {ex.Message}");
                        // fall through to full transfer
                    }
                }

                string clientHashShort = clientHash.Length > 12 ? clientHash.Substring(0, 12) + "..." : clientHash;
                string hostHashShort = hostHash.Length > 12 ? hostHash.Substring(0, 12) + "..." : hostHash;
                CoopMod.Logger.LogInfo(
                    $"[SaveTransfer] Hash mismatch or missing (clientHash='{clientHashShort}', hostHash='{hostHashShort}') - performing full transfer");
                SendSaveToClient(clientID, readySlot,
                    () => IsCurrentHostSaveRequestAdmission(clientID, admissionProof) &&
                          IsCurrentHostSaveTransferTarget(transferTarget));
            }, () => IsCurrentHostSaveRequestAdmission(clientID, admissionProof));
        }

        private static SaveSlotData GetHostSlotToSend()
        {
            if (MainGame.game_started && MainGame.me?.save != null &&
                MainGame.me.save_slot != null)
                return MainGame.me.save_slot;
            return hostSaveSlotToSend ?? MainGame.me?.save_slot;
        }

        private static bool IsCurrentHostSaveRequestAdmission(
            CSteamID clientID, object admissionProof) =>
            Network.SteamP2PManager.Instance?.IsCurrentHostSaveRequestAdmission(
                clientID, admissionProof) == true;

        private static void PrepareHostSlotForTransfer(
            SaveSlotData slot,
            HostSaveTransferTarget target,
            Action<SaveSlotData, HostSaveTransferTarget> onReady,
            Func<bool> mayPrepare)
        {
            if ((mayPrepare != null && !mayPrepare()) ||
                !EnsureSaveFieldCoverage(MainGame.me?.save) ||
                (mayPrepare != null && !mayPrepare()))
                return;
            if (slot == null)
            {
                CoopMod.Logger.LogError("[SaveTransfer] Cannot prepare null host save slot");
                return;
            }
            if (!ReferenceEquals(slot, target?.Slot) ||
                !IsCurrentHostSaveTransferTarget(target, mayPrepare))
                return;

            int preparationGeneration = -1;
            try
            {
                MainGame hostGame = MainGame.me;
                GameSave hostSave = hostGame?.save;
                SaveSlotData hostSlot = hostGame?.save_slot;
                string hostFilename = hostSlot?.filename_no_extension;
                bool isActiveRunningSave = MainGame.game_started &&
                                           hostGame != null && hostSave != null &&
                                           hostSlot != null &&
                                           string.Equals(hostFilename,
                                               slot.filename_no_extension,
                                               StringComparison.Ordinal);

                if (!isActiveRunningSave)
                {
                    if (!IsCurrentHostSaveTransferTarget(target, mayPrepare)) return;
                    onReady?.Invoke(slot,
                        target);
                    return;
                }

                if (hostSavePreparationInFlight &&
                    string.Equals(
                        hostSavePreparationSlot,
                        slot.filename_no_extension,
                        StringComparison.Ordinal) &&
                    ReferenceEquals(hostSavePreparationGame, hostGame) &&
                    ReferenceEquals(hostSavePreparationSave, hostSave) &&
                    ReferenceEquals(hostSavePreparationSlotData, hostSlot) &&
                    ReferenceEquals(hostSavePreparationTarget?.Slot, target.Slot) &&
                    string.Equals(hostSavePreparationTarget?.SaveFolder,
                        target.SaveFolder, StringComparison.Ordinal) &&
                    string.Equals(hostSavePreparationFilename, hostFilename,
                        StringComparison.Ordinal) &&
                    IsCurrentHostSavePreparation(hostSavePreparationGeneration))
                {
                    if (!IsCurrentHostSaveTransferTarget(target, mayPrepare) ||
                        !IsCurrentHostSavePreparation(hostSavePreparationGeneration))
                        return;
                    if (onReady != null)
                        hostSavePreparationWaiters.Add(
                            CreateHostSaveTransferWaiter(target, onReady));
                    CoopMod.Logger.LogInfo(
                        $"[SaveTransfer] Coalesced save request while preparing " +
                        $"'{slot.filename_no_extension}' " +
                        $"(waiting clients={hostSavePreparationWaiters.Count})");
                    return;
                }

                if (hostSavePreparationInFlight)
                {
                    CoopMod.Logger.LogWarning(
                        $"[SaveTransfer] Cannot prepare '{slot.filename_no_extension}' " +
                        $"while '{hostSavePreparationSlot}' is still in flight");
                    return;
                }

                hostSavePreparationInFlight = true;
                hostSavePreparationSlot = slot.filename_no_extension ?? string.Empty;
                preparationGeneration = ++hostSavePreparationGeneration;
                hostSavePreparationGame = hostGame;
                hostSavePreparationSave = hostSave;
                hostSavePreparationSlotData = hostSlot;
                hostSavePreparationFilename = hostFilename ?? string.Empty;
                hostSavePreparationTarget = target;
                hostSavePreparationWaiters.Clear();
                if (onReady != null)
                    hostSavePreparationWaiters.Add(
                        CreateHostSaveTransferWaiter(target, onReady));

                CoopMod.Logger.LogInfo($"[SaveTransfer] Saving current host game before transfer: {slot.filename_no_extension}");
                if (!IsCurrentHostSavePreparation(preparationGeneration))
                {
                    CompleteHostSavePreparation(null, preparationGeneration);
                    return;
                }
                hostSave.PrepareForSave();
                if (!IsCurrentHostSavePreparation(preparationGeneration))
                {
                    CompleteHostSavePreparation(null, preparationGeneration);
                    return;
                }
                CoopMod.Logger.LogInfo($"[SaveTransfer] Prepared active host save before transfer. Local player position: {hostSave.player_position}");
                PlatformSpecific.SaveGame(slot, hostSave, (savedSlot) =>
                {
                    if (!OwnsHostSavePreparation(preparationGeneration))
                    {
                        CoopMod.Logger.LogInfo(
                            "[SaveTransfer] Ignoring stale host-save callback from a previous session");
                        return;
                    }
                    if (!IsHostSavePreparationIdentityCurrent())
                    {
                        CompleteHostSavePreparation(null, preparationGeneration);
                        return;
                    }

                    if (savedSlot == null)
                    {
                        CompleteHostSavePreparation(null, preparationGeneration);
                        CoopMod.Logger.LogError("[SaveTransfer] Failed to save current host game before transfer");
                        OnTransferError?.Invoke("Host failed to save current game before transfer");
                        return;
                    }

                    // Vanilla invokes this callback even after a caught disk exception.
                    // The SaveGameDataToSlot postfix verifies the final .dat and releases
                    // the waiting transfers through NotifyHostSaveWriteCompleted.
                });
            }
            catch (Exception ex)
            {
                if (preparationGeneration >= 0 &&
                    OwnsHostSavePreparation(preparationGeneration))
                {
                    bool identityCurrent = IsHostSavePreparationIdentityCurrent();
                    CompleteHostSavePreparation(null, preparationGeneration);
                    if (identityCurrent)
                    {
                        CoopMod.Logger.LogError($"[SaveTransfer] Error preparing host save for transfer: {ex.Message}");
                        OnTransferError?.Invoke("Host failed to prepare save transfer");
                    }
                }
                else if (preparationGeneration < 0)
                {
                    CoopMod.Logger.LogError($"[SaveTransfer] Error preparing host save for transfer: {ex.Message}");
                    OnTransferError?.Invoke("Host failed to prepare save transfer");
                }
            }
        }

        private static Action<SaveSlotData> CreateHostSaveTransferWaiter(
            HostSaveTransferTarget target,
            Action<SaveSlotData, HostSaveTransferTarget> onReady) => readySlot =>
        {
            if (!IsCurrentHostSaveTransferTarget(target))
                return;
            onReady?.Invoke(readySlot, target);
        };

        private static bool IsCurrentHostSavePreparation(int generation)
        {
            return OwnsHostSavePreparation(generation) &&
                IsHostSavePreparationIdentityCurrent();
        }

        private static bool OwnsHostSavePreparation(int generation) =>
            hostSavePreparationInFlight && generation > 0 &&
            generation == hostSavePreparationGeneration;

        private static bool IsHostSavePreparationIdentityCurrent()
        {
            MainGame game = hostSavePreparationGame;
            return game != null && MainGame.game_started &&
                ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save, hostSavePreparationSave) &&
                ReferenceEquals(game.save_slot, hostSavePreparationSlotData) &&
                IsCurrentHostSaveTransferTarget(hostSavePreparationTarget) &&
                string.Equals(hostSavePreparationFilename,
                    hostSavePreparationSlotData?.filename_no_extension,
                    StringComparison.Ordinal) &&
                string.Equals(hostSavePreparationSlot,
                    hostSavePreparationFilename, StringComparison.Ordinal);
        }

        private static void CompleteHostSavePreparation(
            SaveSlotData savedSlot, int expectedGeneration)
        {
            if (!hostSavePreparationInFlight || expectedGeneration <= 0 ||
                expectedGeneration != hostSavePreparationGeneration)
                return;
            Action<SaveSlotData>[] waiters = hostSavePreparationWaiters.ToArray();
            hostSavePreparationWaiters.Clear();
            hostSavePreparationInFlight = false;
            hostSavePreparationSlot = string.Empty;
            hostSavePreparationGame = null;
            hostSavePreparationSave = null;
            hostSavePreparationSlotData = null;
            hostSavePreparationFilename = string.Empty;
            hostSavePreparationTarget = null;

            if (savedSlot == null)
                return;

            for (int i = 0; i < waiters.Length; i++)
            {
                try
                {
                    waiters[i]?.Invoke(savedSlot);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogError(
                        $"[SaveTransfer] Failed to serve a waiting client: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Called by the save writer postfix after it verifies whether the final host
        /// .dat was actually replaced. A verified profile commit is queued before this
        /// releases save-transfer waiters, preserving transaction order on the wire.
        /// </summary>
        internal static void NotifyHostSaveWriteCompleted(
            SaveSlotData savedSlot,
            bool succeeded)
        {
            int generation = hostSavePreparationGeneration;
            if (!OwnsHostSavePreparation(generation) || savedSlot == null ||
                !ReferenceEquals(hostSavePreparationSlotData, savedSlot) ||
                !string.Equals(
                    hostSavePreparationSlot,
                    savedSlot.filename_no_extension,
                    StringComparison.Ordinal))
            {
                return;
            }

            if (!IsHostSavePreparationIdentityCurrent())
            {
                CompleteHostSavePreparation(null, generation);
                return;
            }

            if (!succeeded)
            {
                CompleteHostSavePreparation(null, generation);
                CoopMod.Logger.LogError(
                    "[SaveTransfer] Verified host save write failed before transfer");
                OnTransferError?.Invoke("Host failed to save current game before transfer");
                return;
            }

            hostSaveSlotToSend = savedSlot;
            MultiplayerSavePositions.CaptureCurrentSession(savedSlot);
            if (IsCurrentHostSavePreparation(generation))
                CompleteHostSavePreparation(savedSlot, generation);
        }

        /// <summary>
        /// Client: host said our cache is up-to-date. Reuse the previously cached
        /// local slot for this host and proceed to load the game as if the transfer
        /// had completed normally.
        /// </summary>
        private static void HandleSaveCached(CSteamID senderID, string message)
        {
            ReceivedSaveRequestContext request = receivedSaveRequestContext;
            ReceivedSaveCacheClaim claim = pendingSaveCacheClaim;
            if (claim == null || claim.Host != senderID ||
                !IsCurrentReceivedSaveCacheClaim(claim))
            {
                RequestFullTransferAfterCacheRefusal(senderID, request);
                return;
            }

            if (!EnsureSaveFieldCoverage() ||
                !IsCurrentReceivedSaveCacheClaim(claim))
                return;

            try
            {
                if (!string.Equals(pendingHostSlotFilename,
                        claim.HostSlotFilename, StringComparison.Ordinal) ||
                    pendingWorldSeed != claim.WorldSeed ||
                    !string.Equals(pendingSaveFilename,
                        claim.LocalSlotFilename, StringComparison.Ordinal))
                {
                    CoopMod.Logger.LogWarning(
                        "[SaveTransfer] SAVE_CACHED identity did not match the exact " +
                        "advertised cache claim; requesting full transfer");
                    RequestFullTransferAfterCacheRefusal(senderID, request);
                    return;
                }

                // Parse optional info JSON (for updated real_time / metadata)
                SaveSlotData slotData = null;
                int sep = message.IndexOf('|');
                if (sep >= 0 && sep < message.Length - 1)
                {
                    try
                    {
                        slotData = SaveSlotData.FromJSON(message.Substring(sep + 1));
                    }
                    catch (Exception parseEx)
                    {
                        CoopMod.Logger.LogWarning($"[SaveTransfer] Could not parse SAVE_CACHED info JSON: {parseEx.Message}");
                    }
                }

                if (slotData == null)
                {
                    // Fall back to reading the cached .info from disk
                    try
                    {
                        if (!IsSafeReceivedSaveWriteTarget(claim.SaveFolder,
                                claim.LocalSlotFilename, ".info"))
                        {
                            RequestFullTransferAfterCacheRefusal(senderID, request);
                            return;
                        }
                        string infoPath = Path.Combine(claim.SaveFolder,
                            claim.LocalSlotFilename + ".info");
                        slotData = SaveSlotData.FromJSON(File.ReadAllText(infoPath));
                    }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogError($"[SaveTransfer] Failed to load cached slot info: {ex.Message}");
                        RequestFullTransferAfterCacheRefusal(senderID, request);
                        return;
                    }
                }

                if (slotData == null ||
                    (sep >= 0 && sep < message.Length - 1 &&
                     !string.IsNullOrEmpty(slotData.filename_no_extension) &&
                     !string.Equals(slotData.filename_no_extension,
                         claim.HostSlotFilename, StringComparison.Ordinal)) ||
                    !IsCurrentReceivedSaveCacheClaim(claim))
                {
                    RequestFullTransferAfterCacheRefusal(senderID, request);
                    return;
                }

                bool positionsReceived = pendingCoopPositionsReceived;
                string positionsJson = pendingCoopPositionsJson;
                slotData.filename_no_extension = claim.LocalSlotFilename;
                pendingSlotData = slotData;
                pendingSaveFilename = claim.LocalSlotFilename;
                if (!IsCurrentReceivedSaveCacheClaim(claim) ||
                    !ReferenceEquals(pendingSlotData, slotData))
                    return;

                var target = new ReceivedSavePayloadTarget(request, claim.Proof,
                    slotData, claim.LocalSlotFilename, claim.SaveFolder,
                    claim.HostSlotFilename, claim.WorldSeed, slotData.real_time,
                    positionsReceived, positionsJson);

                // Refresh local metadata using the exact captured cache target.
                string infoJson = slotData.ToJSON();
                if (!IsSafeReceivedSaveWriteTarget(claim.SaveFolder,
                        claim.LocalSlotFilename, ".info") ||
                    (positionsReceived &&
                     !MultiplayerSavePositions.IsSafeReceivedSidecarTarget(
                         claim.SaveFolder, claim.LocalSlotFilename)) ||
                    !IsCurrentCachedSaveTarget(target, claim))
                {
                    RequestFullTransferAfterCacheRefusal(senderID, request);
                    return;
                }
                File.WriteAllText(Path.Combine(claim.SaveFolder,
                    claim.LocalSlotFilename + ".info"), infoJson);
                if (!IsCurrentCachedSaveTarget(target, claim))
                    return;

                if (positionsReceived)
                {
                    MultiplayerSavePositions.WriteSidecarJson(
                        claim.SaveFolder, claim.LocalSlotFilename,
                        positionsJson,
                        () => IsCurrentCachedSaveTarget(target, claim));
                    if (!IsCurrentCachedSaveTarget(target, claim))
                        return;
                }

                if (!claim.Proof.MatchesFile(claim.SaveFolder,
                        claim.LocalSlotFilename) ||
                    !IsCurrentCachedSaveTarget(target, claim))
                {
                    RequestFullTransferAfterCacheRefusal(senderID, request);
                    return;
                }

                var admission = new ReceivedSaveAdmission(request, claim.Proof,
                    slotData, claim.LocalSlotFilename, claim.SaveFolder,
                    claim.HostSlotFilename, claim.WorldSeed);
                receivedSaveAdmission = admission;
                pendingHostSlotFilename = claim.HostSlotFilename;
                pendingWorldSeed = claim.WorldSeed;
                if (!IsCurrentCachedSaveTarget(target, claim) ||
                    !ReferenceEquals(receivedSaveAdmission, admission))
                    return;

                CoopMod.Logger.LogInfo(
                    $"[SaveTransfer] Using cached save slot '{claim.LocalSlotFilename}' " +
                    "(skipped download)");
                pendingSlotData = slotData;
                MarkTransferComplete();
                pendingSaveCacheClaim = null;
                saveCacheClaimFinalized = true;
                if (!IsReceivedSaveAdmissionCurrent(admission))
                    return;
                OnSaveReceived?.Invoke(slotData);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[SaveTransfer] Error handling SAVE_CACHED: {ex.Message}");
                RequestFullTransferAfterCacheRefusal(senderID, request);
            }
        }

        private static bool IsCurrentCachedSaveTarget(
            ReceivedSavePayloadTarget target, ReceivedSaveCacheClaim claim)
        {
            if (!IsCachedSaveTargetBindingCurrent(target, claim) ||
                !IsCurrentReceivedSaveCacheClaim(claim))
                return false;

            // GetSaveFolder is callback-capable in boundary integrations. Recheck
            // captured owners and target after the read so a same-folder request
            // replacement cannot make an obsolete validation pass.
            string currentFolder;
            try { currentFolder = PlatformSpecific.GetSaveFolder(); }
            catch { return false; }
            return string.Equals(currentFolder, claim.SaveFolder,
                    StringComparison.Ordinal) &&
                IsCachedSaveTargetBindingCurrent(target, claim) &&
                IsCurrentReceivedSaveCacheClaim(claim) &&
                // Claim validation performs its own callback-capable folder and
                // file reads. Finish with passive target/owner checks so those
                // reads cannot validate a same-request target replacement.
                IsCachedSaveTargetBindingCurrent(target, claim);
        }

        private static bool IsCachedSaveTargetBindingCurrent(
            ReceivedSavePayloadTarget target, ReceivedSaveCacheClaim claim)
        {
            return target != null && claim != null &&
                ReferenceEquals(target.Request, claim.Request) &&
                ReferenceEquals(receivedSaveRequestContext, claim.Request) &&
                claim.Request.Generation == receivedSaveLoadGeneration &&
                claim.Host == pendingSenderHost &&
                ReferenceEquals(pendingSaveCacheClaim, claim) &&
                saveCacheClaimFinalized &&
                ReferenceEquals(target.Proof, claim.Proof) &&
                ReferenceEquals(target.Slot, pendingSlotData) &&
                string.Equals(target.LocalSlotFilename,
                    target.Slot.filename_no_extension, StringComparison.Ordinal) &&
                string.Equals(target.LocalSlotFilename, pendingSaveFilename,
                    StringComparison.Ordinal) &&
                string.Equals(target.LocalSlotFilename, claim.LocalSlotFilename,
                    StringComparison.Ordinal) &&
                string.Equals(target.SaveFolder, claim.SaveFolder,
                    StringComparison.Ordinal) &&
                string.Equals(target.HostSlotFilename, claim.HostSlotFilename,
                    StringComparison.Ordinal) &&
                string.Equals(target.HostSlotFilename, pendingHostSlotFilename,
                    StringComparison.Ordinal) &&
                target.WorldSeed == claim.WorldSeed &&
                target.WorldSeed == pendingWorldSeed &&
                string.Equals(target.RealTime, target.Slot.real_time,
                    StringComparison.Ordinal) &&
                target.PositionsReceived == pendingCoopPositionsReceived &&
                string.Equals(target.PositionsJson, pendingCoopPositionsJson,
                    StringComparison.Ordinal);
        }

        private static SaveStringLaneOutcome HandleSaveIdentity(
            CSteamID senderID,
            string message,
            out string reason)
        {
            reason = string.Empty;
            ReceivedSaveRequestContext request = receivedSaveRequestContext;
            if (senderID == CSteamID.Nil || request == null ||
                senderID != request.Host || pendingSenderHost != senderID ||
                !IsCurrentReceivedSaveOperation(request))
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveTransfer] Ignored save identity from unexpected peer {senderID}");
                reason = "unexpected identity sender";
                return SaveStringLaneOutcome.RejectedState;
            }

            try
            {
                string[] parts = message.Split('|');
                if (parts.Length != 3 ||
                    !int.TryParse(parts[2], out int worldSeed) ||
                    worldSeed < 0)
                {
                    throw new FormatException("invalid identity fields");
                }

                string hostSlotFilename = Encoding.UTF8.GetString(
                    Convert.FromBase64String(parts[1])).Trim();
                if (string.IsNullOrEmpty(hostSlotFilename) ||
                    hostSlotFilename.Length > 256 ||
                    !IsSafeReceivedSlotName(hostSlotFilename) ||
                    hostSlotFilename.IndexOfAny(
                        new[] { '\t', '\r', '\n' }) >= 0)
                {
                    throw new FormatException("invalid host slot");
                }

                if (!string.Equals(hostSlotFilename,
                        request.Attempt.SaveSlotName, StringComparison.Ordinal))
                {
                    reason = "host save identity does not match the accepted world-entry target";
                    if (pendingSaveCacheClaim != null)
                        RequestFullTransferAfterCacheRefusal(senderID, request);
                    return SaveStringLaneOutcome.RejectedState;
                }

                ReceivedSaveCacheClaim claim = pendingSaveCacheClaim;
                if (claim != null &&
                    (!IsCurrentReceivedSaveCacheClaim(claim) ||
                     !string.Equals(claim.HostSlotFilename, hostSlotFilename,
                         StringComparison.Ordinal) || claim.WorldSeed != worldSeed))
                {
                    CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Host identity changed after the hashed cache " +
                        "request; revoking cache reuse and requesting full data");
                    RequestFullTransferAfterCacheRefusal(senderID, request);
                    if (!IsCurrentReceivedSaveOperation(request))
                        return SaveStringLaneOutcome.RejectedState;
                    claim = null;
                }

                SaveHashCache.Entry cached = claim == null
                    ? SaveHashCache.Get(senderID.m_SteamID,
                        hostSlotFilename, worldSeed)
                    : null;
                if (!IsCurrentReceivedSaveOperation(request))
                    return SaveStringLaneOutcome.RejectedState;
                pendingHostSlotFilename = hostSlotFilename;
                pendingWorldSeed = worldSeed;
                pendingSaveFilename = claim?.LocalSlotFilename ?? cached?.slotFilename;

                CoopMod.Logger.LogInfo(
                    $"[SaveTransfer] Received stable save identity: " +
                    $"host_slot='{hostSlotFilename}', world={worldSeed}, " +
                    $"local_slot='{pendingSaveFilename ?? "new"}'");
                return SaveStringLaneOutcome.Handled;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return SaveStringLaneOutcome.RejectedFormat;
            }
        }

        private static SaveHashCache.Entry GetPendingCacheEntry(CSteamID host)
        {
            if (host != CSteamID.Nil &&
                !string.IsNullOrEmpty(pendingHostSlotFilename) &&
                pendingWorldSeed >= 0)
            {
                return SaveHashCache.Get(
                    host.m_SteamID,
                    pendingHostSlotFilename,
                    pendingWorldSeed);
            }

            return host != CSteamID.Nil
                ? SaveHashCache.Get(host.m_SteamID)
                : null;
        }

        private static SaveStringLaneOutcome HandleSaveCoopPositions(
            CSteamID senderID,
            string message,
            out string reason)
        {
            reason = string.Empty;
            string payload = SaveStringLanePolicy.PayloadAfterSeparator(message);
            if (!SaveStringLanePolicy.TryValidateCoopPositionsCharacters(payload.Length, out reason))
                return SaveStringLaneOutcome.RejectedBounds;

            try
            {
                // A missing separator is an older sender's clear marker, so an
                // empty payload clears the sidecar instead of failing the shape.
                string json = string.IsNullOrEmpty(payload)
                    ? null
                    : Encoding.UTF8.GetString(Convert.FromBase64String(payload));

                pendingCoopPositionsReceived = true;
                pendingCoopPositionsJson = json;

                if (string.IsNullOrEmpty(json))
                    CoopMod.Logger.LogInfo("[SaveTransfer] Received empty multiplayer position sidecar marker");
                else
                    CoopMod.Logger.LogInfo($"[SaveTransfer] Received multiplayer position sidecar from {senderID} ({json.Length} bytes)");

                return SaveStringLaneOutcome.Handled;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return SaveStringLaneOutcome.RejectedFormat;
            }
        }

        private static void ApplyPendingCoopPositionsToSlot(string slotFilename)
        {
            if (!pendingCoopPositionsReceived || string.IsNullOrEmpty(slotFilename))
            {
                return;
            }

            try
            {
                if (string.IsNullOrEmpty(pendingCoopPositionsJson))
                {
                    MultiplayerSavePositions.DeleteSidecar(slotFilename);
                    return;
                }

                MultiplayerSavePositions.WriteSidecarJson(slotFilename, pendingCoopPositionsJson);
            }
            finally
            {
                pendingCoopPositionsReceived = false;
                pendingCoopPositionsJson = null;
            }
        }

        private static string ResolvePendingLocalSlotFilename(
            ReceivedSaveRequestContext request, string hostSlotFilename,
            int worldSeed, string existingFilename)
        {
            if (!string.IsNullOrEmpty(existingFilename))
                return existingFilename;

            // Reuse is safe only after a current host explicitly identified the
            // campaign. An older host sends no marker; selecting its most-recent
            // host-only cache could overwrite a different world.
            if (request != null && !string.IsNullOrEmpty(hostSlotFilename) &&
                worldSeed >= 0)
            {
                SaveHashCache.Entry cached = SaveHashCache.Get(
                    request.Host.m_SteamID, hostSlotFilename, worldSeed);
                if (IsCurrentReceivedSaveOperation(request) && cached != null &&
                    cached.hostId == request.Host.m_SteamID &&
                    string.Equals(cached.hostSlotFilename, hostSlotFilename,
                        StringComparison.Ordinal) && cached.worldSeed == worldSeed &&
                    IsSafeReceivedSlotName(cached.slotFilename))
                {
                    return cached.slotFilename;
                }
            }

            string saveFolder = PlatformSpecific.GetSaveFolder();
            string baseName = "coop_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string candidate = baseName;
            int suffix = 2;
            while (File.Exists(Path.Combine(saveFolder, candidate + ".dat")) ||
                   File.Exists(Path.Combine(saveFolder, candidate + ".info")))
            {
                candidate = baseName + "_" + suffix.ToString();
                suffix++;
            }
            return candidate;
        }
        
        private static SaveStringLaneOutcome HandleSaveInfo(
            string message,
            out string reason)
        {
            reason = string.Empty;
            ReceivedSaveRequestContext request = receivedSaveRequestContext;
            if (!IsCurrentReceivedSaveOperation(request))
            {
                reason = "the accepted save request is no longer current";
                return SaveStringLaneOutcome.RejectedState;
            }
            string json = SaveStringLanePolicy.PayloadAfterSeparator(message);
            if (json.Length == 0)
            {
                reason = "empty slot metadata payload";
                return SaveStringLaneOutcome.RejectedFormat;
            }

            if (!SaveStringLanePolicy.TryValidateInfoCharacters(json.Length, out reason))
                return SaveStringLaneOutcome.RejectedBounds;

            try
            {
                SaveSlotData slotData = SaveSlotData.FromJSON(json);
                if (slotData == null || !IsCurrentReceivedSaveOperation(request))
                {
                    reason = "null slot metadata";
                    return SaveStringLaneOutcome.RejectedFormat;
                }

                string hostFilename = string.IsNullOrEmpty(pendingHostSlotFilename)
                    ? slotData.filename_no_extension
                    : pendingHostSlotFilename;
                if (!IsSafeReceivedSlotName(hostFilename) ||
                    !string.Equals(hostFilename, request.Attempt.SaveSlotName,
                        StringComparison.Ordinal) ||
                    (!string.IsNullOrEmpty(slotData.filename_no_extension) &&
                     !string.Equals(slotData.filename_no_extension, hostFilename,
                         StringComparison.Ordinal)))
                {
                    reason = "slot metadata does not match the accepted host save target";
                    return SaveStringLaneOutcome.RejectedState;
                }

                string localFilename = ResolvePendingLocalSlotFilename(
                    request, hostFilename, pendingWorldSeed, pendingSaveFilename);
                if (!IsCurrentReceivedSaveOperation(request) ||
                    !IsSafeReceivedSlotName(localFilename))
                {
                    reason = "local save target changed while receiving metadata";
                    return SaveStringLaneOutcome.RejectedState;
                }

                slotData.filename_no_extension = localFilename;
                pendingSlotData = slotData;
                pendingHostSlotFilename = hostFilename;
                pendingSaveFilename = localFilename;
                RevokeReceivedSaveEvidence(revokeCacheClaim: true);
                
                // Reset transfer state
                ClearReceiveBuffer();
                lastTransferProgress = 0f;
                transferCompletionReceived = false;
                
                CoopMod.Logger.LogInfo($"[SaveTransfer] Received save info: {pendingSlotData.real_time}");
                return SaveStringLaneOutcome.Handled;
            }
            catch (Exception ex)
            {
                // The outer lane logs through its bounded throttle. A malformed
                // response is not a reason to abort an otherwise valid request.
                reason = ex.Message;
                return SaveStringLaneOutcome.RejectedFormat;
            }
        }
        
        private static SaveStringLaneOutcome HandleSaveDataChunk(
            string message,
            out string reason)
        {
            reason = string.Empty;
            if (pendingSlotData == null)
            {
                reason = "no string transfer metadata for this chunk";
                return SaveStringLaneOutcome.RejectedState;
            }
            if (!SaveStringLanePolicy.TryParseChunkHeader(
                    message,
                    out int chunkIndex,
                    out int totalChunks,
                    out string base64Data,
                    out reason))
            {
                return SaveStringLaneOutcome.RejectedFormat;
            }

            if (!SaveStringLanePolicy.TryValidateChunkBase64Characters(base64Data.Length, out reason))
                return SaveStringLaneOutcome.RejectedLength;

            // Validate the header before allocating anything: this bounds the buffer
            // and refuses a chunk that changes the transfer's declared size or
            // overruns the chunks it already received.
            if (!SaveStringLanePolicy.TryValidateChunk(
                    chunkIndex,
                    totalChunks,
                    expectedChunks,
                    receivedChunks,
                    out reason))
            {
                return SaveStringLaneOutcome.RejectedBounds;
            }

            byte[] chunkData;
            try
            {
                chunkData = Convert.FromBase64String(base64Data);
            }
            catch (FormatException)
            {
                reason = "chunk payload is not valid base64";
                return SaveStringLaneOutcome.RejectedFormat;
            }

            if (!SaveStringLanePolicy.TryValidateChunkBytes(chunkData.Length, out reason) ||
                (chunkIndex != totalChunks - 1 && chunkData.Length != CHUNK_SIZE))
            {
                reason = "non-final chunks must be full and the final chunk must be nonempty";
                return SaveStringLaneOutcome.RejectedBounds;
            }

            try
            {
                // Initialize buffer on first chunk
                if (receivedSaveData == null)
                {
                    expectedChunks = totalChunks;
                    receivedSaveData = new byte[totalChunks * CHUNK_SIZE]; // Over-allocate, trim later
                    receivedChunkLengths = new int[totalChunks];
                    lastTransferProgressAt = Time.realtimeSinceStartup;
                }

                // The header already proves this for a buffer this lane allocated;
                // restating it against the real array keeps the copy safe even if
                // the buffer ever comes from somewhere else.
                if (!SaveStringLanePolicy.TryValidateChunkCopy(
                        chunkIndex,
                        receivedSaveData.Length,
                        chunkData.Length,
                        out reason))
                {
                    return SaveStringLaneOutcome.RejectedBounds;
                }

                if (receivedChunkLengths[chunkIndex] != 0)
                {
                    reason = "duplicate chunk index";
                    return SaveStringLaneOutcome.RejectedState;
                }

                // Only distinct, correctly sized chunks count as progress.
                int offset = chunkIndex * CHUNK_SIZE;
                Array.Copy(chunkData, 0, receivedSaveData, offset, chunkData.Length);
                receivedChunkLengths[chunkIndex] = chunkData.Length;
                receivedChunks++;
                
                // Report progress
                float progress = (float)receivedChunks / expectedChunks;
                lastTransferProgress = progress;
                lastTransferProgressAt = Time.realtimeSinceStartup;
                OnTransferProgress?.Invoke(progress);

                if (receivedChunks % 10 == 0 || receivedChunks == expectedChunks)
                {
                    CoopMod.Logger.LogInfo($"[SaveTransfer] Received chunk {receivedChunks}/{expectedChunks}");
                }

                return SaveStringLaneOutcome.Handled;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[SaveTransfer] Error processing chunk: {ex.Message}");
                reason = ex.Message;
                return SaveStringLaneOutcome.FailedApply;
            }
        }
        
        private static SaveStringLaneOutcome HandleSaveComplete(
            string message,
            out string reason)
        {
            reason = string.Empty;
            if (!SaveStringLanePolicy.TryParseComplete(message, out int totalBytes, out reason))
                return SaveStringLaneOutcome.RejectedFormat;

            if (!SaveStringLanePolicy.TryValidateTotalBytes(totalBytes, out reason))
                return SaveStringLaneOutcome.RejectedBounds;

            // A completion is only meaningful for the transfer that was actually
            // received, and its metadata has to have arrived: writing here without
            // it would trim a buffer into a slot nobody described.
            if (receivedSaveData == null || transferCompletionReceived)
            {
                reason = "no transfer in progress";
                return SaveStringLaneOutcome.RejectedState;
            }

            if (pendingSlotData == null)
            {
                reason = "no slot metadata for this transfer";
                return SaveStringLaneOutcome.RejectedState;
            }

            if (!SaveStringLanePolicy.TryValidateCompleteTotals(
                    totalBytes,
                    expectedChunks,
                    receivedChunks,
                    out reason))
            {
                return SaveStringLaneOutcome.RejectedBounds;
            }

            if (receivedChunkLengths == null ||
                totalBytes != (expectedChunks - 1) * CHUNK_SIZE + receivedChunkLengths[expectedChunks - 1])
            {
                reason = "completion total does not match the received bytes";
                return SaveStringLaneOutcome.RejectedBounds;
            }

            // The window check above proves this for a buffer this lane allocated;
            // restating it against the real array keeps the trim copy safe even if
            // the buffer ever comes from somewhere else.
            if (totalBytes > receivedSaveData.Length)
            {
                reason = $"total_bytes={totalBytes} exceeds the {receivedSaveData.Length}-byte buffer";
                return SaveStringLaneOutcome.RejectedBounds;
            }

            try
            {
                CoopMod.Logger.LogInfo($"[SaveTransfer] Transfer complete! Total bytes: {totalBytes}");
                lastTransferProgress = 1f;
                
                // Trim the buffer to actual size
                byte[] finalData = new byte[totalBytes];
                Array.Copy(receivedSaveData, finalData, totalBytes);

                SaveSlotData completedSlot = pendingSlotData;
                ReceivedSaveRequestContext completionRequest =
                    receivedSaveRequestContext;
                ReceivedSavePayloadTarget target =
                    CaptureReceivedSavePayloadTarget(completedSlot, finalData,
                        completionRequest);
                if (target == null)
                {
                    reason = "the completed payload no longer belongs to the current save request";
                    RejectCurrentReceivedSave(completionRequest,
                        "The received save no longer belongs to the current accepted lobby load.");
                    return SaveStringLaneOutcome.FailedApply;
                }

                if (!CommitReceivedSavePayload(target, finalData))
                {
                    reason = "the received payload could not be admitted for loading";
                    return SaveStringLaneOutcome.FailedApply;
                }
                return SaveStringLaneOutcome.Handled;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[SaveTransfer] Error completing transfer: {ex.Message}");
                OnTransferError?.Invoke("Failed to complete save transfer");
                reason = ex.Message;
                return SaveStringLaneOutcome.FailedApply;
            }
        }
        
        private static bool CommitReceivedSavePayload(
            ReceivedSavePayloadTarget target, byte[] saveData)
        {
            if (!IsCurrentReceivedSavePayloadTarget(target) || saveData == null ||
                target.Proof == null || target.Proof.Length != saveData.LongLength)
                return false;

            // The coverage probe may call back into the world/session layer, so
            // no captured target is used until ownership is checked again.
            if (!EnsureSaveFieldCoverage() ||
                !IsCurrentReceivedSavePayloadTarget(target))
                return false;

            try
            {
                string infoJson = target.Slot.ToJSON();
                if (!IsCurrentReceivedSavePayloadTarget(target))
                    return false;

                string infoPath = Path.Combine(target.SaveFolder,
                    target.LocalSlotFilename + ".info");
                string dataPath = Path.Combine(target.SaveFolder,
                    target.LocalSlotFilename + ".dat");
                if (!IsSafeReceivedSaveWriteTarget(target.SaveFolder,
                        target.LocalSlotFilename, ".info") ||
                    !IsSafeReceivedSaveWriteTarget(target.SaveFolder,
                        target.LocalSlotFilename, ".dat") ||
                    (target.PositionsReceived &&
                     !MultiplayerSavePositions.IsSafeReceivedSidecarTarget(
                         target.SaveFolder, target.LocalSlotFilename)) ||
                    !IsCurrentReceivedSavePayloadTarget(target))
                {
                    RejectCurrentReceivedSave(target.Request,
                        "The received save targets are not safe regular files.");
                    return false;
                }
                File.WriteAllText(infoPath, infoJson);
                if (!IsCurrentReceivedSavePayloadTarget(target))
                    return false;

                File.WriteAllBytes(dataPath, saveData);
                if (!IsCurrentReceivedSavePayloadTarget(target))
                    return false;

                if (target.PositionsReceived)
                {
                    MultiplayerSavePositions.WriteSidecarJson(
                        target.SaveFolder, target.LocalSlotFilename,
                        target.PositionsJson,
                        () => IsCurrentReceivedSavePayloadTarget(target));
                    if (!IsCurrentReceivedSavePayloadTarget(target))
                        return false;
                }

                // The output path must still contain exactly the bytes whose
                // digest came from the completed receive buffer.
                if (!target.Proof.MatchesFile(target.SaveFolder,
                        target.LocalSlotFilename) ||
                    !IsCurrentReceivedSavePayloadTarget(target))
                {
                    RejectCurrentReceivedSave(
                        target.Request,
                        "The written save no longer matches the completed received payload.");
                    return false;
                }

                var admission = new ReceivedSaveAdmission(target.Request,
                    target.Proof, target.Slot, target.LocalSlotFilename,
                    target.SaveFolder, target.HostSlotFilename, target.WorldSeed);
                receivedSaveAdmission = admission;
                if (!IsCurrentReceivedSavePayloadTarget(target) ||
                    !ReferenceEquals(receivedSaveAdmission, admission))
                    return false;

                // Cache persistence is best-effort. If it reenters and starts a
                // replacement request, the captured owner guard below prevents
                // this completion from unwinding that newer request.
                try
                {
                    if (!IsCurrentReceivedSavePayloadTarget(target) ||
                        !target.Proof.MatchesFile(target.SaveFolder,
                            target.LocalSlotFilename))
                        return false;
                    SaveHashCache.Put(target.Host.m_SteamID,
                        target.HostSlotFilename, target.WorldSeed,
                        target.LocalSlotFilename, target.Proof.Digest,
                        target.RealTime);
                }
                catch (Exception cacheEx)
                {
                    CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Could not update received-save hash cache: " +
                        cacheEx.Message);
                }

                if (!IsCurrentReceivedSavePayloadTarget(target) ||
                    !ReferenceEquals(receivedSaveAdmission, admission))
                    return false;

                MarkTransferComplete();
                pendingSaveCacheClaim = null;
                saveCacheClaimFinalized = true;
                if (!IsReceivedSaveAdmissionCurrent(admission))
                    return false;

                CoopMod.Logger.LogInfo(
                    $"[SaveTransfer] Save written to disk: {target.LocalSlotFilename}");
                OnSaveReceived?.Invoke(target.Slot);
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError(
                    "[SaveTransfer] Error writing save to disk: " + ex.Message);
                RejectCurrentReceivedSave(target.Request,
                    "Failed to write the received save file.");
                return false;
            }
        }

        private static void RejectCurrentReceivedSave(
            ReceivedSaveRequestContext request, string error)
        {
            if (!IsCurrentReceivedSaveOperation(request))
                return;

            RetireCheckpointTransferRequest(request);
            receivedSaveLoadGeneration++;
            receivedSaveRequestContext = null;
            RevokeReceivedSaveEvidence(revokeCacheClaim: true);
            ClearReceiveBuffer();
            pendingSlotData = null;
            pendingSenderHost = CSteamID.Nil;
            pendingSaveFilename = null;
            pendingHostSlotFilename = null;
            pendingWorldSeed = -1;
            pendingCoopPositionsReceived = false;
            pendingCoopPositionsJson = null;
            receiveStarted = false;
            transferCompletionReceived = false;
            awaitingFullTransferAfterCacheRefusal = false;
            ClearPendingSaveRequest();
            if (!string.IsNullOrEmpty(error))
                OnTransferError?.Invoke(error);
        }
        
        /// <summary>
        /// Load the received save and start the game
        /// </summary>
        public static void LoadReceivedSave(
            SaveSlotData slotData,
            WorldEntryLoadAttempt worldEntryAttempt,
            Func<bool> isCurrentLoad,
            Action<JoinerProfileManager, object, Func<bool>, string> reportCurrentFailure,
            Func<JoinerProfileManager, object, Func<bool>, string, bool> reportNativeReadFailure = null)
        {
            int capturedReceiveGeneration = receivedSaveLoadGeneration;
            ReceivedSaveRequestContext requestAtEntry = receivedSaveRequestContext;
            ReceivedSaveAdmission capturedAdmission = receivedSaveAdmission;
            ReceivedSaveRequestContext capturedRequest =
                capturedAdmission?.Request ?? requestAtEntry;
            GameLoadSync capturedLoadSync = capturedRequest?.LoadSync ?? GameLoadSync.Instance;
            SteamP2PManager capturedTransport = capturedRequest?.Transport ?? SteamP2PManager.Instance;
            SteamLobbyManager capturedLobby = capturedRequest?.Lobby ?? SteamLobbyManager.Instance;
            CSteamID capturedActor = capturedRequest?.Actor ?? SteamUser.GetSteamID();
            CSteamID capturedLobbyId = worldEntryAttempt == null
                ? CSteamID.Nil
                : new CSteamID(worldEntryAttempt.LobbyId);
            CSteamID capturedHost = worldEntryAttempt == null
                ? CSteamID.Nil
                : new CSteamID(worldEntryAttempt.HostSteamId);
            object capturedSaveMenu = GUIElements.me?.saves;

            if (capturedAdmission == null || capturedRequest == null ||
                !ReferenceEquals(capturedAdmission.Slot, slotData) ||
                !ReferenceEquals(capturedRequest.Attempt, worldEntryAttempt) ||
                capturedRequest.Generation != capturedReceiveGeneration ||
                !IsReceivedSaveAdmissionCurrent(capturedAdmission))
            {
                Func<bool> isCapturedMissingProofTargetCurrent = () =>
                    capturedAdmission == null &&
                    IsCurrentMissingReceivedSaveRequestTarget(
                        requestAtEntry, capturedReceiveGeneration, slotData,
                        worldEntryAttempt, isCurrentLoad);
                if (reportCurrentFailure != null &&
                    isCapturedMissingProofTargetCurrent())
                {
                    CoopMod.Logger.LogError(
                        "[SaveTransfer] Refusing a received save without accepted content evidence.");
                    reportCurrentFailure(null, null,
                        isCapturedMissingProofTargetCurrent,
                        "The received save has no verified content from this host request.");
                }
                return;
            }

            bool IsCapturedWorldEntryCurrent()
            {
                try
                {
                    if (capturedReceiveGeneration != receivedSaveLoadGeneration ||
                        !ReferenceEquals(receivedSaveAdmission, capturedAdmission) ||
                        !IsReceivedSaveAdmissionCurrent(capturedAdmission) ||
                        !ReferenceEquals(capturedAdmission.Request, capturedRequest) ||
                        !ReferenceEquals(capturedRequest.Attempt, worldEntryAttempt) ||
                        !IsCurrentReceivedSaveLoad(isCurrentLoad))
                        return false;
                    if (capturedActor == CSteamID.Nil ||
                        !worldEntryAttempt.Contains(capturedActor.m_SteamID) ||
                        capturedRequest.Host != capturedHost ||
                        capturedRequest.LobbyId != capturedLobbyId ||
                        !ReferenceEquals(GameLoadSync.Instance, capturedLoadSync) ||
                        capturedLoadSync?.IsWaitingForAttempt(worldEntryAttempt) != true ||
                        !ReferenceEquals(SteamP2PManager.Instance, capturedTransport) ||
                        !ReferenceEquals(capturedTransport?.WorldEntryAdmissionSession,
                            capturedRequest.Session) ||
                        capturedTransport?.IsCurrentWorldEntryAdmissionSession(
                            capturedRequest.Session) != true ||
                        !ReferenceEquals(capturedTransport?.ActiveWorldEntryAttempt,
                            worldEntryAttempt) ||
                        capturedTransport?.IsCurrentWorldEntryAttempt(worldEntryAttempt) != true ||
                        !ReferenceEquals(SteamLobbyManager.Instance, capturedLobby) ||
                        capturedLobby?.IsInLobby != true ||
                        capturedLobby.CurrentLobbyID != capturedLobbyId ||
                        capturedLobby.GetLobbyOwner() != capturedHost ||
                        SteamUser.GetSteamID() != capturedActor)
                        return false;
                    return ReferenceEquals(GameLoadSync.Instance, capturedLoadSync) &&
                        ReferenceEquals(SteamP2PManager.Instance, capturedTransport) &&
                        ReferenceEquals(SteamLobbyManager.Instance, capturedLobby) &&
                        IsCurrentReceivedSaveLoad(isCurrentLoad) &&
                        IsReceivedSaveAdmissionCurrent(capturedAdmission) &&
                        ReferenceEquals(receivedSaveAdmission, capturedAdmission);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Received-save attempt validation failed: " +
                        ex.Message);
                    return false;
                }
            }

            LoadReceivedSaveCore(
                slotData, worldEntryAttempt, capturedAdmission,
                isCurrentLoad, reportCurrentFailure,
                capturedLoadSync, capturedSaveMenu,
                capturedRequest, capturedReceiveGeneration,
                IsCapturedWorldEntryCurrent, reportNativeReadFailure);
        }

        private static void LoadReceivedSaveCore(
            SaveSlotData slotData,
            WorldEntryLoadAttempt worldEntryAttempt,
            ReceivedSaveAdmission capturedAdmission,
            Func<bool> isCurrentLoad,
            Action<JoinerProfileManager, object, Func<bool>, string> reportCurrentFailure,
            GameLoadSync capturedLoadSync,
            object capturedSaveMenu,
            ReceivedSaveRequestContext capturedRequest,
            int capturedReceiveGeneration,
            Func<bool> isCapturedWorldEntryCurrent,
            Func<JoinerProfileManager, object, Func<bool>, string, bool> reportNativeReadFailure)
        {
            string localSlotFilename = capturedAdmission?.LocalSlotFilename;
            string localSaveFolder = capturedAdmission?.SaveFolder;
            SteamP2PManager capturedTransport = capturedRequest?.Transport;
            SteamLobbyManager capturedLobby = capturedRequest?.Lobby;
            CSteamID capturedActor = capturedRequest?.Actor ?? CSteamID.Nil;
            CSteamID capturedLobbyId = capturedRequest?.LobbyId ?? CSteamID.Nil;
            CSteamID capturedHost = capturedRequest?.Host ?? CSteamID.Nil;

            // A received campaign may be loaded only by the exact accepted
            // initial world-entry attempt. Missing authority is a recoverable
            // transfer failure; a revoked attempt is stale and has no side effects.
            if (isCurrentLoad == null || worldEntryAttempt == null ||
                reportCurrentFailure == null)
            {
                CoopMod.Logger.LogError(
                    "[SaveTransfer] Refusing campaign load without a typed accepted world-entry attempt and failure reporter");
                OnTransferError?.Invoke(
                    "The received save is not attached to an accepted lobby load.");
                return;
            }

            if (!isCapturedWorldEntryCurrent())
                return;

            if (slotData == null)
            {
                CoopMod.Logger.LogError("[SaveTransfer] No save data to load!");
                OnTransferError?.Invoke("No received save is available to load");
                return;
            }

            if (capturedAdmission == null ||
                !ReferenceEquals(capturedAdmission.Slot, slotData) ||
                !string.Equals(capturedAdmission.LocalSlotFilename,
                    localSlotFilename, StringComparison.Ordinal) ||
                !string.Equals(capturedAdmission.SaveFolder,
                    localSaveFolder, StringComparison.Ordinal) ||
                !IsReceivedSaveAdmissionCurrent(capturedAdmission))
                return;

            bool saveFieldsCovered = AreSaveFieldsCovered();
            if (!IsCurrentReceivedSaveLoadTarget(
                    slotData, localSlotFilename, localSaveFolder, isCapturedWorldEntryCurrent))
                return;
            if (!saveFieldsCovered)
            {
                RejectUncoveredSaveFields(notifyTransferError: true,
                    expectedRequest: capturedAdmission.Request,
                    expectedGeneration: capturedAdmission.Request.Generation);
                return;
            }

            if (!IsCurrentReceivedSaveLoadTarget(
                    slotData, localSlotFilename, localSaveFolder, isCapturedWorldEntryCurrent))
                return;

            if (!RequirePublishedReceivedSaveLoad(
                    slotData, localSlotFilename, localSaveFolder, isCapturedWorldEntryCurrent))
                return;
            
            CoopMod.Logger.LogInfo($"[SaveTransfer] Loading received save: {localSlotFilename}");

            string saveHash = capturedAdmission.Proof?.Digest;
            if (string.IsNullOrEmpty(saveHash))
            {
                CoopMod.Logger.LogError(
                    "[SaveTransfer] Refusing campaign load without a received payload digest.");
                return;
            }

            if (!RequirePublishedReceivedSaveLoad(
                    slotData, localSlotFilename, localSaveFolder, isCapturedWorldEntryCurrent))
                return;
            
            // Use the game's normal load flow
            if (GUIElements.me?.saves != null)
            {
                // Resolve and validate the Steam-ID character before vanilla starts
                // deserializing the downloaded campaign. Unsaved live changes are
                // intentionally not captured, and a missing/corrupt enrolled profile
                // must never fall through to the host's serialized player.
                JoinerProfileManager profiles = JoinerProfileManager.Instance;
                string profileError = string.Empty;
                if (profiles == null)
                {
                    OnTransferError?.Invoke(
                        "The Steam-ID character manager is unavailable.");
                    return;
                }

                Characters.CharacterHandleContinuation preparation = null;
                object profileAttempt = null;
                object profileAttemptBefore = profiles.PreparedCharacterLoadAttempt;
                bool prepared;
                try
                {
                    if (!RequirePublishedReceivedSaveLoad(
                            slotData, localSlotFilename, localSaveFolder,
                            isCapturedWorldEntryCurrent))
                        return;
                    prepared = profiles.TryPrepareHostSaveLoadAsJoiner(
                        capturedAdmission.HostSlotFilename,
                        saveHash,
                        capturedAdmission.WorldSeed,
                        out profileError,
                        out preparation,
                        out profileAttempt);
                    // If world entry fails before the native handoff, the
                    // pre-handoff owner cancels exactly this preparation.
                    capturedLoadSync?.TrackPreHandoffReceivedSavePreparation(
                        worldEntryAttempt, profileAttempt, preparation);
                }
                catch (Exception ex)
                {
                    if (profileAttempt == null &&
                        !ReferenceEquals(profiles.PreparedCharacterLoadAttempt,
                            profileAttemptBefore))
                        return;
                    if (!RequirePublishedReceivedSaveLoad(
                            slotData, localSlotFilename, localSaveFolder,
                            isCapturedWorldEntryCurrent,
                            profiles,
                            preparation,
                            profileAttempt,
                            "load attempt cancelled by profile preparation callback"))
                        return;

                    if (preparation != null)
                    {
                        profiles.CancelPreparedCharacterLoad(
                            "load attempt refused after profile preparation failed",
                            preparation,
                            profileAttempt);
                        if (!RequirePublishedReceivedSaveLoad(
                                slotData, localSlotFilename, localSaveFolder,
                                isCapturedWorldEntryCurrent))
                            return;
                    }

                    CoopMod.Logger.LogError(
                        "[SaveTransfer] Refusing campaign load: profile preparation failed: " +
                        ex.Message);
                    OnTransferError?.Invoke(
                        "The Steam-ID character profile could not be prepared.");
                    return;
                }

                if (!prepared)
                {
                    if (profileAttempt == null &&
                        !ReferenceEquals(profiles.PreparedCharacterLoadAttempt,
                            profileAttemptBefore))
                        return;
                    if (!RequirePublishedReceivedSaveLoad(
                            slotData, localSlotFilename, localSaveFolder,
                            isCapturedWorldEntryCurrent,
                            profiles,
                            preparation,
                            profileAttempt,
                            "load attempt cancelled by failed profile callback"))
                        return;

                    if (preparation != null)
                    {
                        profiles.CancelPreparedCharacterLoad(
                            "load attempt refused after profile preparation was incomplete",
                            preparation,
                            profileAttempt);
                        if (!RequirePublishedReceivedSaveLoad(
                                slotData, localSlotFilename, localSaveFolder,
                                isCapturedWorldEntryCurrent))
                            return;
                    }

                    string error = string.IsNullOrEmpty(profileError)
                        ? "The Steam-ID character manager is unavailable."
                        : profileError;
                    CoopMod.Logger.LogError(
                        $"[SaveTransfer] Refusing campaign load: {error}");
                    OnTransferError?.Invoke(error);
                    return;
                }

                if (!RequirePublishedReceivedSaveLoad(
                        slotData, localSlotFilename, localSaveFolder,
                        isCapturedWorldEntryCurrent,
                        profiles,
                        preparation,
                        profileAttempt,
                        "load attempt cancelled before native handoff"))
                    return;

                if (!profiles.OwnsPreparedCharacterLoad(preparation, profileAttempt) ||
                    !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                    !isCapturedWorldEntryCurrent())
                {
                    CancelCapturedPreparedCharacterLoad(
                        profiles, preparation, profileAttempt,
                        "received-save attempt changed before native handoff");
                    return;
                }

                ReceivedSaveLoadCallbackBinding callbackBinding = null;
                if (capturedSaveMenu != null)
                {
                    object expectedProfileAttempt = profileAttempt;
                    string expectedFilename = localSlotFilename;
                    string expectedFolder = localSaveFolder;
                    Func<bool> IsProfileAttemptCurrent = () =>
                        ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                        ReferenceEquals(profiles.PreparedCharacterLoadAttempt,
                            expectedProfileAttempt);
                    Func<bool> OwnsPreparation = () =>
                        ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                        profiles.OwnsPreparedCharacterLoad(
                            preparation, expectedProfileAttempt);
                    Func<bool> IsTargetCurrent = () =>
                    {
                        string currentFolder = PlatformSpecific.GetSaveFolder();
                        return ReferenceEquals(GUIElements.me?.saves, capturedSaveMenu) &&
                            string.Equals(slotData?.filename_no_extension,
                                expectedFilename, StringComparison.Ordinal) &&
                            string.Equals(currentFolder, expectedFolder,
                                StringComparison.Ordinal);
                    };
                    Func<bool> IsOwnerCurrent = () =>
                        isCapturedWorldEntryCurrent() && IsProfileAttemptCurrent();
                    object expectedWorldEntryCycle =
                        capturedLoadSync?.CurrentWorldEntryCycle;
                    Func<bool> IsNativeReadRecoveryOwnerCurrent = () =>
                    {
                        try
                        {
                            ReceivedSaveRequestContext request = capturedAdmission.Request;
                            ActorOperationSessionBinding session = capturedRequest.Session;
                            bool exactTransportRecoveryOwner =
                                ReferenceEquals(capturedTransport, SteamP2PManager.Instance) &&
                                ReferenceEquals(capturedTransport?.WorldEntryAdmissionSession,
                                    session) &&
                                capturedTransport?.IsCurrentWorldEntryAdmissionSession(session) == true &&
                                capturedTransport.IsWorldEntryNativeReadRecoveryOwner(
                                    worldEntryAttempt, session);
                            if (capturedReceiveGeneration != receivedSaveLoadGeneration ||
                                !ReferenceEquals(receivedSaveRequestContext, capturedRequest) ||
                                !ReferenceEquals(receivedSaveAdmission, capturedAdmission) ||
                                !ReferenceEquals(capturedAdmission.Request, request) ||
                                !ReferenceEquals(request.Attempt, worldEntryAttempt) ||
                                request.Generation != capturedReceiveGeneration ||
                                !ReferenceEquals(request.LoadSync, capturedLoadSync) ||
                                !ReferenceEquals(request.Transport, capturedTransport) ||
                                !ReferenceEquals(request.Lobby, capturedLobby) ||
                                !ReferenceEquals(request.Session, session) ||
                                !ReferenceEquals(capturedAdmission.Slot, slotData) ||
                                !ReferenceEquals(pendingSlotData, slotData) ||
                                !ReferenceEquals(GameLoadSync.Instance, capturedLoadSync) ||
                                !capturedLoadSync.IsCurrentNativeReadOwner(
                                    expectedWorldEntryCycle, worldEntryAttempt) ||
                                !ReferenceEquals(SteamLobbyManager.Instance, capturedLobby) ||
                                capturedLobby?.IsInLobby != true ||
                                capturedLobby.CurrentLobbyID != capturedLobbyId ||
                                capturedLobby.GetLobbyOwner() != capturedHost ||
                                SteamUser.GetSteamID() != capturedActor ||
                                capturedActor == CSteamID.Nil ||
                                !worldEntryAttempt.Contains(capturedActor.m_SteamID) ||
                                capturedHost.m_SteamID != worldEntryAttempt.HostSteamId ||
                                !exactTransportRecoveryOwner ||
                                !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                                !ReferenceEquals(profiles.PreparedCharacterLoadAttempt,
                                    expectedProfileAttempt) ||
                                MainGame.game_started)
                                return false;

                            // Recheck passive identities after Steam/transport
                            // queries so a newer same-target attempt cannot
                            // inherit this local recovery authority.
                            return capturedReceiveGeneration == receivedSaveLoadGeneration &&
                                ReferenceEquals(receivedSaveRequestContext, capturedRequest) &&
                                ReferenceEquals(receivedSaveAdmission, capturedAdmission) &&
                                ReferenceEquals(pendingSlotData, slotData) &&
                                ReferenceEquals(GameLoadSync.Instance, capturedLoadSync) &&
                                capturedLoadSync.IsCurrentNativeReadOwner(
                                    expectedWorldEntryCycle, worldEntryAttempt) &&
                                ReferenceEquals(SteamP2PManager.Instance, capturedTransport) &&
                                ReferenceEquals(capturedTransport.WorldEntryAdmissionSession,
                                    session) &&
                                capturedTransport.IsWorldEntryNativeReadRecoveryOwner(
                                    worldEntryAttempt, session) &&
                                ReferenceEquals(SteamLobbyManager.Instance, capturedLobby) &&
                                capturedLobby.IsInLobby &&
                                capturedLobby.CurrentLobbyID == capturedLobbyId &&
                                SteamUser.GetSteamID() == capturedActor &&
                                ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                                ReferenceEquals(profiles.PreparedCharacterLoadAttempt,
                                    expectedProfileAttempt) &&
                                !MainGame.game_started;
                        }
                        catch { return false; }
                    };
                    callbackBinding = new ReceivedSaveLoadCallbackBinding(
                        capturedSaveMenu,
                        slotData,
                        expectedFilename,
                        expectedFolder,
                        IsOwnerCurrent,
                        OwnsPreparation,
                        IsTargetCurrent,
                        () => IsReceivedSaveAdmissionCurrent(capturedAdmission) &&
                            IsTargetCurrent() && capturedAdmission.Proof.MatchesFile(
                                expectedFolder, expectedFilename) &&
                            IsReceivedSaveAdmissionCurrent(capturedAdmission),
                        () => profiles.CancelPreparedCharacterLoad(
                            "received-save load attempt cancelled",
                            preparation,
                            expectedProfileAttempt),
                        (isTargetCurrent, error) => reportCurrentFailure(
                            profiles, expectedProfileAttempt, isTargetCurrent, error),
                        capturedAdmission.Proof,
                        capturedLoadSync,
                        worldEntryAttempt,
                        expectedWorldEntryCycle,
                        IsNativeReadRecoveryOwnerCurrent,
                        (isTargetCurrent, error) => reportNativeReadFailure != null &&
                            reportNativeReadFailure(profiles, expectedProfileAttempt,
                                isTargetCurrent, error));
                }
                try
                {
                    capturedLoadSync?.PrepareForReceivedSaveLoad();
                    if (!RequirePublishedReceivedSaveLoad(
                            slotData, localSlotFilename, localSaveFolder,
                            isCapturedWorldEntryCurrent,
                            profiles,
                            preparation,
                            profileAttempt,
                            "load attempt cancelled before native handoff"))
                        return;
                    if (!ReferenceEquals(GUIElements.me?.saves, capturedSaveMenu) ||
                        !isCapturedWorldEntryCurrent())
                    {
                        CancelCapturedPreparedCharacterLoad(
                            profiles, preparation, profileAttempt,
                            "received-save target changed before native handoff");
                        return;
                    }

                    if (callbackBinding == null)
                    {
                        using (ReceivedSaveLoadCallbackBinding.EnterDispatch(null))
                            GUIElements.me.saves.OnSelectSlotPressed(slotData);
                    }
                    else
                    {
                        using (ReceivedSaveLoadCallbackBinding.EnterDispatch(callbackBinding))
                            GUIElements.me.saves.OnSelectSlotPressed(slotData);
                    }

                    if (callbackBinding != null && !callbackBinding.NativeLoadAdmitted)
                    {
                        if (callbackBinding.CallbackBindings == 0)
                            callbackBinding.FailIfCurrent(
                                "The game did not schedule the received campaign load callback.");
                        else if (!callbackBinding.IsCurrentAndPublished())
                            callbackBinding.FailIfCurrent(
                                "The received save slot is no longer fully published for loading.");
                    }
                }
                catch (Exception ex)
                {
                    if (callbackBinding != null)
                    {
                        callbackBinding.FailIfCurrent(
                            "The game could not start the received campaign load.");
                        return;
                    }
                    if (!isCapturedWorldEntryCurrent())
                    {
                        CancelCapturedPreparedCharacterLoad(
                            profiles, preparation, profileAttempt,
                            "load attempt cancelled after native handoff failure");
                        return;
                    }
                    CancelCapturedPreparedCharacterLoad(
                        profiles, preparation, profileAttempt,
                        "load attempt cancelled after native handoff failure");
                    CoopMod.Logger.LogError(
                        "[SaveTransfer] Campaign load handoff failed: " + ex.Message);
                    if (isCapturedWorldEntryCurrent())
                    {
                        if (reportCurrentFailure != null)
                            reportCurrentFailure(
                                profiles, profileAttempt,
                                () => ReferenceEquals(GUIElements.me?.saves,
                                    capturedSaveMenu) &&
                                    string.Equals(PlatformSpecific.GetSaveFolder(),
                                        localSaveFolder, StringComparison.Ordinal),
                                "The game could not start the received campaign load.");
                        else
                            OnTransferError?.Invoke(
                                "The game could not start the received campaign load.");
                    }
                }
            }
            else
            {
                CoopMod.Logger.LogError("[SaveTransfer] SaveSlotsMenuGUI not available!");
                OnTransferError?.Invoke("The game save loader is unavailable");
            }
        }

        private static bool IsCurrentReceivedSaveLoad(Func<bool> isCurrentLoad)
        {
            try
            {
                return isCurrentLoad != null && isCurrentLoad();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[SaveTransfer] Received-save attempt validation failed: " +
                    ex.Message);
                return false;
            }
        }

        private static bool IsCurrentMissingReceivedSaveRequestTarget(
            ReceivedSaveRequestContext request, int generation,
            SaveSlotData slotData, WorldEntryLoadAttempt worldEntryAttempt,
            Func<bool> isCurrentLoad)
        {
            if (request == null || slotData == null || worldEntryAttempt == null ||
                generation != receivedSaveLoadGeneration ||
                request.Generation != generation ||
                !ReferenceEquals(receivedSaveRequestContext, request) ||
                !ReferenceEquals(receivedSaveAdmission, null) ||
                !ReferenceEquals(pendingSlotData, slotData) ||
                !ReferenceEquals(request.Attempt, worldEntryAttempt) ||
                !string.Equals(pendingSaveFilename,
                    slotData.filename_no_extension, StringComparison.Ordinal))
                return false;

            if (!IsReceivedSaveRequestContextCurrent(request) ||
                !IsCurrentReceivedSaveLoad(isCurrentLoad))
                return false;

            // Owner/session helpers can invoke user or game callbacks. Recheck
            // only passive captured identities after those reads so an obsolete
            // event never reports through the replacement attempt's UI sink.
            return generation == receivedSaveLoadGeneration &&
                ReferenceEquals(receivedSaveRequestContext, request) &&
                ReferenceEquals(receivedSaveAdmission, null) &&
                ReferenceEquals(pendingSlotData, slotData) &&
                ReferenceEquals(request.Attempt, worldEntryAttempt) &&
                string.Equals(pendingSaveFilename,
                    slotData.filename_no_extension, StringComparison.Ordinal);
        }

        private static bool IsReceivedSaveLoadTargetCurrent(
            SaveSlotData slotData, string capturedFilename, string capturedFolder)
        {
            if (slotData == null || !string.Equals(capturedFilename,
                    slotData.filename_no_extension, StringComparison.Ordinal))
                return false;

            string currentFolder = PlatformSpecific.GetSaveFolder();
            return string.Equals(capturedFolder, currentFolder,
                    StringComparison.Ordinal) &&
                string.Equals(capturedFilename,
                    slotData.filename_no_extension, StringComparison.Ordinal);
        }

        private static bool IsCurrentReceivedSaveLoadTarget(
            SaveSlotData slotData,
            string capturedFilename,
            string capturedFolder,
            Func<bool> isCurrentLoad)
        {
            return IsCurrentReceivedSaveLoad(isCurrentLoad) &&
                IsReceivedSaveLoadTargetCurrent(
                    slotData, capturedFilename, capturedFolder);
        }

        private static ReceivedSaveLoadStatus GetReceivedSaveLoadStatus(
            SaveSlotData slotData,
            string capturedFilename,
            string capturedFolder,
            Func<bool> isCurrentLoad)
        {
            if (!IsCurrentReceivedSaveLoadTarget(
                    slotData, capturedFilename, capturedFolder, isCurrentLoad))
                return ReceivedSaveLoadStatus.Stale;

            ReceivedSaveAdmission admission = receivedSaveAdmission;
            if (!IsReceivedSaveAdmissionCurrent(admission) ||
                !ReferenceEquals(admission.Slot, slotData) ||
                !string.Equals(admission.LocalSlotFilename, capturedFilename,
                    StringComparison.Ordinal) ||
                !string.Equals(admission.SaveFolder, capturedFolder,
                    StringComparison.Ordinal))
                return ReceivedSaveLoadStatus.Stale;

            if (admission.Proof == null ||
                !admission.Proof.MatchesFile(capturedFolder, capturedFilename))
                return ReceivedSaveLoadStatus.Unpublished;

            return IsReceivedSaveLoadTargetCurrent(
                    slotData, capturedFilename, capturedFolder) &&
                IsReceivedSaveAdmissionCurrent(admission) &&
                ReferenceEquals(receivedSaveAdmission, admission)
                ? ReceivedSaveLoadStatus.Published
                : ReceivedSaveLoadStatus.Stale;
        }

        private static bool RequirePublishedReceivedSaveLoad(
            SaveSlotData slotData,
            string capturedFilename,
            string capturedFolder,
            Func<bool> isCurrentLoad,
            JoinerProfileManager profiles = null,
            Characters.CharacterHandleContinuation preparation = null,
            object profileAttempt = null,
            string cancellationReason = null)
        {
            if (profiles != null && profileAttempt != null &&
                !ReferenceEquals(profiles.PreparedCharacterLoadAttempt, profileAttempt))
                return false;
            if (preparation != null && profiles != null &&
                (profileAttempt == null ||
                 !profiles.OwnsPreparedCharacterLoad(preparation, profileAttempt)))
                return false;

            ReceivedSaveLoadStatus status = GetReceivedSaveLoadStatus(
                slotData, capturedFilename, capturedFolder, isCurrentLoad);
            if (status == ReceivedSaveLoadStatus.Published)
                return true;

            if (preparation != null && profiles != null)
            {
                if (profileAttempt != null)
                    profiles.CancelPreparedCharacterLoad(
                        cancellationReason ?? "load attempt cancelled after admission changed",
                        preparation, profileAttempt);
                else
                    profiles.CancelPreparedCharacterLoad(
                        cancellationReason ?? "load attempt cancelled after admission changed",
                        preparation);
            }

            if (status == ReceivedSaveLoadStatus.Unpublished &&
                IsReceivedSaveAdmissionCurrent(receivedSaveAdmission) &&
                IsCurrentReceivedSaveLoadTarget(
                    slotData, capturedFilename, capturedFolder, isCurrentLoad))
            {
                CoopMod.Logger.LogError(
                    $"[SaveTransfer] Refusing to load a received save that no longer " +
                    $"passes load-admission and readable-data checks: {capturedFilename}");
                OnTransferError?.Invoke(
                    "The received save no longer passes load admission or has no " +
                    "readable save data.");
            }

            return false;
        }

        private static void CancelCapturedPreparedCharacterLoad(
            JoinerProfileManager profiles,
            Characters.CharacterHandleContinuation preparation,
            object profileAttempt,
            string reason)
        {
            if (profiles == null || preparation == null || profileAttempt == null ||
                !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                !profiles.OwnsPreparedCharacterLoad(preparation, profileAttempt))
                return;
            profiles.CancelPreparedCharacterLoad(reason, preparation, profileAttempt);
        }

        private static bool EnsureSaveFieldCoverage(
            GameSave save = null,
            bool notifyTransferError = true)
        {
            int generation = receivedSaveLoadGeneration;
            ReceivedSaveRequestContext request = receivedSaveRequestContext;
            bool covered = AreSaveFieldsCovered(save);
            if (generation != receivedSaveLoadGeneration ||
                !ReferenceEquals(request, receivedSaveRequestContext))
                return false;
            if (covered)
                return true;

            RejectUncoveredSaveFields(notifyTransferError, request, generation);
            return false;
        }

        private static bool AreSaveFieldsCovered(GameSave save = null) =>
            save == null ? CampaignSaveFieldBoundary.EnsureCoverage() :
                CampaignSaveFieldBoundary.EnsureCoverage(save);

        private static void RejectUncoveredSaveFields(bool notifyTransferError = true,
            ReceivedSaveRequestContext expectedRequest = null,
            int? expectedGeneration = null)
        {
            if ((expectedGeneration.HasValue &&
                 expectedGeneration.Value != receivedSaveLoadGeneration) ||
                !ReferenceEquals(expectedRequest, receivedSaveRequestContext))
                return;

            // Revoke the receive before callbacks, just like a terminal timeout.
            // A callback may start another attempt; old completion packets must
            // never write or dispatch a load after this refusal.
            RetireCheckpointTransferRequest(expectedRequest);
            receivedSaveLoadGeneration++;
            receivedSaveRequestContext = null;
            RevokeReceivedSaveEvidence(revokeCacheClaim: true);
            ClearReceiveBuffer();
            ClearPendingSaveRequest();
            pendingSenderHost = CSteamID.Nil;
            pendingSlotData = null;
            pendingSaveFilename = null;
            pendingHostSlotFilename = null;
            pendingWorldSeed = -1;
            pendingCoopPositionsReceived = false;
            pendingCoopPositionsJson = null;
            receiveStarted = false;
            transferCompletionReceived = false;
            awaitingFullTransferAfterCacheRefusal = false;
            const string error = "Save transfer stopped: native campaign save fields are not fully classified.";
            CoopMod.Logger.LogError("[SaveTransfer] " + error);
            if (notifyTransferError)
                OnTransferError?.Invoke(error);
        }

        /// <summary>
        /// Compatibility hook for a transport that has explicitly abandoned accepted reliable
        /// messages while realigning its channel. RNET v2 retains its window and therefore does
        /// not call this during ordinary degradation/recovery. A future transport that discards
        /// delivery state must invoke this once for the affected peer.
        /// </summary>
        public static void OnReliableChannelResynced(CSteamID peer)
        {
            if (peer == CSteamID.Nil || pendingSenderHost == CSteamID.Nil ||
                peer != pendingSenderHost || transferCompletionReceived)
            {
                return;
            }

            ReceivedSaveRequestContext request = receivedSaveRequestContext;
            int requestGeneration = receivedSaveLoadGeneration;
            if (!IsCurrentReceivedSaveOperation(request))
                return;

            float now = Time.realtimeSinceStartup;
            if (lastInvalidatedPeer == peer && now - lastInvalidationRestartAt < 1f)
                return;

            lastInvalidatedPeer = peer;
            lastInvalidationRestartAt = now;

            CoopMod.Logger.LogWarning(
                $"[SaveTransfer] Reliable delivery state was abandoned during transfer " +
                $"({receivedChunks}/{expectedChunks} chunks) - restarting from the host");

            pendingSaveFilename = null;
            // This restarts delivery inside the same local request, so retain
            // its one advertised cache claim. Only content admission is revoked.
            RevokeReceivedSaveEvidence(revokeCacheClaim: false);
            pendingHostSlotFilename = null;
            pendingWorldSeed = -1;
            ClearReceiveBuffer();
            receiveStarted = false;
            pendingSlotData = null;
            pendingCoopPositionsReceived = false;
            pendingCoopPositionsJson = null;
            lastTransferProgress = 0f;
            OnTransferProgress?.Invoke(0f);
            if (requestGeneration != receivedSaveLoadGeneration ||
                !ReferenceEquals(receivedSaveRequestContext, request) ||
                !IsCurrentReceivedSaveOperation(request))
                return;

            // A direct one-off send, as used by the public v1 implementation, leaves the
            // retry state disarmed after the first host response. Rearm it before sending.
            TrackPendingSaveRequest(peer);
            SendSaveRequest(peer, retry: true);
        }

        /// <summary>
        /// Abort client receive state when the host is no longer available. Unlike a transport
        /// delivery invalidation, a departed peer cannot service an immediate restart request.
        /// </summary>
        public static void OnPeerUnavailable(CSteamID peer, string reason)
        {
            // A client this host was sending a save to gets nothing more.
            ForgetOutgoingSaveTransfer(peer);
            if (peer == CSteamID.Nil || transferCompletionReceived ||
                (peer != pendingSenderHost && peer != pendingRequestHost))
            {
                return;
            }

            string error = string.IsNullOrEmpty(reason)
                ? "The host became unavailable during save transfer"
                : reason;
            CoopMod.Logger.LogWarning($"[SaveTransfer] {error}");
            INativeBootstrapEntrantH2Binding bootstrap = receivedSaveRequestContext?.Bootstrap;
            Reset();
            if (bootstrap != null)
            {
                // The entrant route, not the lobby UI, owns this load's failure.
                bootstrap.ReportTransferFailure(error);
                return;
            }
            OnTransferError?.Invoke(error);
        }
        
        /// <summary>
        /// Reset transfer state
        /// </summary>
        public static void Reset()
        {
            // Only a host has outgoing transfers and only a client has receive
            // state, so one reset clears both roles.
            ClearOutgoingSaveTransfers();
            RetireCheckpointTransferRequest(null);
            refusedLateSaveRequestWarnings = 0;
            refusedBinarySaveFrameWarnings = 0;
            receivedSaveLoadGeneration++;
            receivedSaveRequestContext = null;
            RevokeReceivedSaveEvidence(revokeCacheClaim: true);
            pendingSaveFilename = null;
            pendingHostSlotFilename = null;
            pendingWorldSeed = -1;
            ClearReceiveBuffer();
            receiveStarted = false;
            stalledTransferRestarts = 0;
            pendingSlotData = null;
            pendingSenderHost = CSteamID.Nil;
            hostSaveSlotToSend = null;
            hostSavePreparationGeneration++;
            hostSavePreparationInFlight = false;
            hostSavePreparationSlot = string.Empty;
            hostSavePreparationGame = null;
            hostSavePreparationSave = null;
            hostSavePreparationSlotData = null;
            hostSavePreparationFilename = string.Empty;
            hostSavePreparationTarget = null;
            hostSavePreparationWaiters.Clear();
            transferCompletionReceived = false;
            awaitingFullTransferAfterCacheRefusal = false;
            lastInvalidatedPeer = CSteamID.Nil;
            lastInvalidationRestartAt = 0f;
            pendingCoopPositionsReceived = false;
            pendingCoopPositionsJson = null;
            lastTransferProgress = 0f;
            ClearPendingSaveRequest();
        }
    }
}
