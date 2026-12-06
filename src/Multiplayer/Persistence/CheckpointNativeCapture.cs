using System;
using System.Reflection;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Synchronously captures the host's native serializer output into detached
    /// bytes. The result is byte custody only: it is not a checkpoint manifest,
    /// staged candidate, or publication claim.
    /// </summary>
    internal sealed class CheckpointNativeCapture
    {
        internal const int MaxInfoBytes = 64 * 1024;
        internal const int MaxNativeDataBytes = 128 * 1024 * 1024;

        private static readonly UTF8Encoding Utf8NoBom =
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false,
                throwOnInvalidBytes: true);

        private readonly byte[] infoBytes;
        private readonly byte[] nativeDataBytes;

        private CheckpointNativeCapture(byte[] infoBytes, byte[] nativeDataBytes,
            string diagnosticBasename, ulong hostSteamId, ulong lobbyId,
            ulong sessionEpoch)
        {
            this.infoBytes = infoBytes;
            this.nativeDataBytes = nativeDataBytes;
            DiagnosticBasename = diagnosticBasename;
            HostSteamId = hostSteamId;
            LobbyId = lobbyId;
            SessionEpoch = sessionEpoch;
        }

        internal string DiagnosticBasename { get; }
        internal ulong HostSteamId { get; }
        internal ulong LobbyId { get; }
        internal ulong SessionEpoch { get; }
        internal int InfoByteLength => infoBytes.Length;
        internal int NativeDataByteLength => nativeDataBytes.Length;
        internal byte[] CopyInfoBytes() => Clone(infoBytes);
        internal byte[] CopyNativeDataBytes() => Clone(nativeDataBytes);

        internal static bool TryCaptureHost(
            ActorOperationSessionBinding expectedSession,
            CharacterActorContext expectedActor,
            out CheckpointNativeCapture capture,
            out string error)
        {
            capture = null;
            error = null;

            // Phase D d-save1b2: the capture reads Unity objects, so it runs only on the recorded Unity main thread (fail closed).
            if (!CheckpointNativeCaptureGate.TryRequireUnityMainThread(out error))
                return false;

            // Acquire before actor/session admission because those checks call
            // Steam and can re-enter native save code.
            if (!CheckpointNativeCaptureGate.TryAcquireCheckpointLease(
                    out CheckpointNativeCaptureGate.NativeCaptureLease lease,
                    out error))
                return false;

            using (lease)
            {
                try
                {
                    if (expectedSession == null || expectedActor == null)
                        return Refuse("The host session or actor context is missing.", out error);

                    if (!TryCaptureRoots(expectedSession, expectedActor,
                            out CaptureRoots roots, out error))
                        return false;

                    bool nativeSchemaAdmitted =
                        CampaignSaveManifestPatches.CanUseSave(roots.Save);
                    if (!RequireCurrent(roots, null, null, out error))
                        return false;
                    if (!nativeSchemaAdmitted)
                        return Refuse("The active native campaign schema is not admitted.", out error);

                    if (!expectedActor.TryEnter(out CharacterActorScope actorScope,
                            out CharacterHandleFailure actorFailure))
                    {
                        return Refuse("The host character admission could not be resumed: " +
                            actorFailure + ".", out error);
                    }

                    using (actorScope)
                    {
                        SteamIdCharacterHandle scopedActor = actorScope.Handle;
                        if (scopedActor == null ||
                            scopedActor.SteamId != expectedSession.LocalActorSteamId ||
                            !CharacterActorScope.IsCurrentActor(scopedActor) ||
                            !roots.IsReferenceStateCurrent())
                            return Refuse("The entered character does not match the pinned host.", out error);

                        bool localActorResolved = SteamIdCharacterResolver.TryResolveLocal(
                            out SteamIdCharacterHandle resolvedActor,
                            out CharacterHandleFailure resolveFailure);
                        if (!RequireCurrent(roots, actorScope, scopedActor, out error))
                            return false;
                        if (!localActorResolved || !ReferenceEquals(resolvedActor, scopedActor))
                        {
                            return Refuse("The local host character admission changed: " +
                                resolveFailure + ".", out error);
                        }

                        bool playerResolved =
                            SteamIdCharacterResolver.TryResolveLocalWorldObject(
                                scopedActor, out WorldGameObject resolvedPlayer,
                                out CharacterHandleFailure worldObjectFailure);
                        if (!RequireCurrent(roots, actorScope, scopedActor, out error))
                            return false;
                        if (!playerResolved || !ReferenceEquals(resolvedPlayer, roots.Player))
                        {
                            return Refuse("The admitted host no longer owns the live player object: " +
                                worldObjectFailure + ".", out error);
                        }

                        OnlineCoopManager online = roots.Online;
                        object readinessProofCandidate = null;
                        bool readinessCaptured = online != null &&
                            (roots.Mode == HostWorldMode.Online
                                ? online.TryCaptureCurrentNativeHostReadinessProof(
                                    expectedSession, out readinessProofCandidate)
                                : online.TryCaptureCurrentSoloNativeHostReadinessProof(
                                    expectedSession, out readinessProofCandidate));
                        object readinessProof = readinessCaptured
                            ? readinessProofCandidate : null;
                        if (!RequireCurrent(roots, actorScope, scopedActor,
                                readinessProof, out error))
                            return false;
                        if (!readinessCaptured)
                        {
                            return Refuse("The native host world is not ready for capture.", out error);
                        }

                        if (!SaveSlotDataSchemaIsExact(out error))
                            return false;

                        // This private slot is only the native serializer's
                        // metadata receiver. Its basename is diagnostic data;
                        // no native save-path or file API is called here.
                        var slot = new SaveSlotData
                        {
                            filename_no_extension = roots.DiagnosticBasename,
                            linked_save = roots.Save
                        };

                        if (!RunSlotPrepare(lease, slot, roots, actorScope,
                                scopedActor, readinessProof, out error))
                            return false;

                        if (!RunSlotToJson(lease, slot, roots, actorScope,
                                scopedActor, readinessProof, out byte[] infoBytes,
                                out error))
                            return false;

                        if (!RunGameSavePrepare(lease, roots, actorScope,
                                scopedActor, readinessProof, out error))
                            return false;

                        if (!RunGameSaveToBinary(lease, roots, actorScope,
                                scopedActor, readinessProof, out byte[] dataBytes,
                                out error))
                            return false;

                        // The ToBinary invocation has returned only after its
                        // postfix/finalizer chain, including overhead-item
                        // cleanup. A final passive tail precedes exposure.
                        if (!RequireCurrent(roots, actorScope, scopedActor,
                                readinessProof, out error))
                            return false;
                        if (!IsPrivateSlotCurrent(slot, roots))
                            return Refuse("The private native slot descriptor changed before custody.", out error);
                        if (!IsNativeDataLengthWithinBound(
                                dataBytes == null ? -1 : dataBytes.Length, out error))
                            return false;

                        capture = new CheckpointNativeCapture(infoBytes, dataBytes,
                            roots.DiagnosticBasename, expectedSession.HostSteamId,
                            expectedSession.LobbyId, expectedSession.Epoch);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    capture = null;
                    error = "Native checkpoint capture failed: " + ex.Message;
                    return false;
                }
            }
        }

        private static bool TryCaptureRoots(
            ActorOperationSessionBinding expectedSession,
            CharacterActorContext expectedActor,
            out CaptureRoots roots,
            out string error)
        {
            roots = null;
            error = null;

            SteamP2PManager transport = SteamP2PManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            WorldGameObject player = game?.player;
            Item playerData = player?.data;
            GameRes playerParameters = playerData?.GetParams();
            SaveSlotData nativeSlot = game?.save_slot;
            string diagnosticBasename = nativeSlot?.filename_no_extension;

            if (expectedSession.Role != ActorOperationSessionRole.Host ||
                expectedSession.LocalActorSteamId == 0UL ||
                expectedSession.HostSteamId == 0UL ||
                expectedSession.LocalActorSteamId != expectedSession.HostSteamId)
                return Refuse("Only the local host actor can capture a native checkpoint.", out error);

            // The mode is pinned here and every later currentness check holds the capture
            // to it: the online host world, or the committed solo-host projection of a
            // host alone in its lobby. A host that is neither is refused.
            HostWorldMode mode = HostWorldMode.None;
            if (online != null && online.IsHost)
            {
                if (online.IsOnlineCoopEnabled) mode = HostWorldMode.Online;
                else if (online.IsSoloHostProjectionActive) mode = HostWorldMode.SoloProjection;
            }

            if (transport == null || lobby == null || online == null || game == null ||
                save == null || player == null || playerData == null ||
                playerParameters == null || game.world == null ||
                game.world_root == null || save.map == null || nativeSlot == null ||
                string.IsNullOrWhiteSpace(diagnosticBasename) ||
                !IsDiagnosticBasename(diagnosticBasename) ||
                TimeOfDay.me == null || EnvironmentEngine.me == null ||
                WorldMap.objs == null || WorldMap.gd_points == null ||
                !MainGame.game_started || mode == HostWorldMode.None)
                return Refuse("The active native host roots are incomplete.", out error);

            if (!ReferenceEquals(transport.WorldEntryAdmissionSession, expectedSession) ||
                !ActorOperationSession.TryGetCurrent(expectedSession.LobbyId,
                    expectedSession.LocalActorSteamId, expectedSession.HostSteamId,
                    out ActorOperationSessionBinding currentSession,
                    out ActorOperationSessionFailure _ ) ||
                !ReferenceEquals(currentSession, expectedSession))
                return Refuse("The exact host transport or actor session is not current.", out error);

            roots = new CaptureRoots(expectedSession, expectedActor, transport,
                lobby, online, game, save, player, playerData, playerParameters,
                game.world, game.world_root, nativeSlot, diagnosticBasename,
                save.map, save.quests, save.game_logics, TimeOfDay.me,
                EnvironmentEngine.me, WorldMap.objs, WorldMap.gd_points, mode);

            if (!roots.IsReferenceStateCurrent())
            {
                roots = null;
                return Refuse("The pinned native host roots changed during admission.", out error);
            }

            return true;
        }

        private static bool RunSlotPrepare(
            CheckpointNativeCaptureGate.NativeCaptureLease lease,
            SaveSlotData slot,
            CaptureRoots roots,
            CharacterActorScope actorScope,
            SteamIdCharacterHandle actor,
            object readinessProof,
            out string error)
        {
            error = null;
            using (CheckpointNativeCaptureGate.NativeCapturePermit permit =
                CheckpointNativeCaptureGate.MintPermit(lease,
                    CheckpointNativeCaptureGate.NativeStage.SlotPrepareForSave,
                    slot, roots.Save))
            {
                slot.PrepareForSave();
                if (!permit.IsConsumed)
                    return Refuse("The native slot preparation did not enter its checkpoint permit.", out error);
            }

            if (!RequireCurrent(roots, actorScope, actor, readinessProof, out error))
                return false;
            return IsPrivateSlotCurrent(slot, roots) ||
                Refuse("The private native slot descriptor changed during preparation.", out error);
        }

        private static bool RunSlotToJson(
            CheckpointNativeCaptureGate.NativeCaptureLease lease,
            SaveSlotData slot,
            CaptureRoots roots,
            CharacterActorScope actorScope,
            SteamIdCharacterHandle actor,
            object readinessProof,
            out byte[] infoBytes,
            out string error)
        {
            infoBytes = null;
            error = null;
            string json;
            using (CheckpointNativeCaptureGate.NativeCapturePermit permit =
                CheckpointNativeCaptureGate.MintPermit(lease,
                    CheckpointNativeCaptureGate.NativeStage.SlotToJson,
                    slot, roots.Save))
            {
                json = slot.ToJSON();
                if (!permit.IsConsumed)
                    return Refuse("The native slot metadata serializer did not enter its checkpoint permit.", out error);
            }

            if (!RequireCurrent(roots, actorScope, actor, readinessProof, out error))
                return false;
            if (!IsPrivateSlotCurrent(slot, roots))
                return Refuse("The private native slot descriptor changed after metadata serialization.", out error);
            if (json == null)
                return Refuse("The native slot metadata serializer returned null.", out error);

            try
            {
                if (Utf8NoBom.GetByteCount(json) > MaxInfoBytes)
                    return Refuse("Native slot metadata exceeded its 64 KiB bound.", out error);
                infoBytes = Utf8NoBom.GetBytes(json);
            }
            catch (Exception ex)
            {
                return Refuse("The native slot metadata is not valid UTF-8 text: " +
                    ex.Message, out error);
            }

            if (infoBytes.Length == 0 || infoBytes.Length > MaxInfoBytes)
                return Refuse("Native slot metadata exceeded its 64 KiB bound.", out error);

            SaveSlotData roundTrip;
            try
            {
                roundTrip = SaveSlotData.FromJSON(json);
            }
            catch (Exception ex)
            {
                return Refuse("Native slot metadata did not round-trip: " + ex.Message, out error);
            }

            if (!MetadataMatches(roundTrip, slot))
                return Refuse("Native slot metadata did not preserve its exact four-field schema.", out error);

            // RunGameSavePrepare performs the immediate admission check at the
            // next native mutation sink. Keep one boundary there instead of
            // repeating this same callback-capable host/session proof here.
            return true;
        }

        private static bool RunGameSavePrepare(
            CheckpointNativeCaptureGate.NativeCaptureLease lease,
            CaptureRoots roots,
            CharacterActorScope actorScope,
            SteamIdCharacterHandle actor,
            object readinessProof,
            out string error)
        {
            error = null;
            // Slot serialization and its round-trip checks can invoke callbacks.
            // Re-admit the exact actor, session, roots, readiness proof, slot and
            // mode after those callbacks and immediately before minting the one-shot
            // GameSave.PrepareForSave permit.
            if (!RequireCurrent(roots, actorScope, actor, readinessProof, out error))
                return false;

            using (CheckpointNativeCaptureGate.NativeCapturePermit permit =
                CheckpointNativeCaptureGate.MintPermit(lease,
                    CheckpointNativeCaptureGate.NativeStage.GameSavePrepareForSave,
                    null, roots.Save))
            {
                roots.Save.PrepareForSave();
                if (!permit.IsConsumed)
                    return Refuse("The native campaign preparation did not enter its checkpoint permit.", out error);
            }

            return RequireCurrent(roots, actorScope, actor, readinessProof, out error);
        }

        private static bool RunGameSaveToBinary(
            CheckpointNativeCaptureGate.NativeCaptureLease lease,
            CaptureRoots roots,
            CharacterActorScope actorScope,
            SteamIdCharacterHandle actor,
            object readinessProof,
            out byte[] dataBytes,
            out string error)
        {
            dataBytes = null;
            error = null;
            using (CheckpointNativeCaptureGate.NativeCapturePermit permit =
                CheckpointNativeCaptureGate.MintPermit(lease,
                    CheckpointNativeCaptureGate.NativeStage.GameSaveToBinary,
                    null, roots.Save))
            {
                dataBytes = roots.Save.ToBinary();
                if (!permit.IsConsumed)
                    return Refuse("The native campaign serializer did not enter its checkpoint permit.", out error);
            }

            if (!IsNativeDataLengthWithinBound(
                    dataBytes == null ? -1 : dataBytes.Length, out error))
                return false;

            // The serializer returns an allocated native array. This check is
            // post-allocation; it does not claim a preallocation memory bound.
            dataBytes = Clone(dataBytes);
            return RequireCurrent(roots, actorScope, actor, readinessProof, out error);
        }

        private static bool RequireCurrent(
            CaptureRoots roots,
            CharacterActorScope actorScope,
            SteamIdCharacterHandle actor,
            object readinessProof,
            out string error)
        {
            error = null;
            if (roots == null || !roots.IsReferenceStateCurrent())
                return Refuse("A pinned game, save, actor, slot, or world root changed.", out error);

            // This checks the exact transport admission and performs native
            // account/owner reads. Roots are checked immediately after each
            // callback-capable step, then a passive tail closes the boundary.
            if (!roots.Transport.IsCurrentWorldEntryAdmissionSession(roots.Session) ||
                !roots.IsReferenceStateCurrent())
                return Refuse("The exact world-entry session or pinned roots changed.", out error);

            CSteamID localActor = SteamUser.GetSteamID();
            if (!roots.IsReferenceStateCurrent())
                return Refuse("The pinned roots changed while reading the local account.", out error);

            CSteamID currentOwner = SteamMatchmaking.GetLobbyOwner(
                new CSteamID(roots.Session.LobbyId));
            if (!roots.IsReferenceStateCurrent())
                return Refuse("The pinned roots changed while reading the lobby owner.", out error);

            if (localActor == CSteamID.Nil || currentOwner == CSteamID.Nil ||
                localActor.m_SteamID != roots.Session.LocalActorSteamId ||
                currentOwner.m_SteamID != roots.Session.HostSteamId ||
                !roots.IsReferenceStateCurrent())
                return Refuse("The authenticated host account or pinned roots changed.", out error);

            CSteamID finalActor = SteamUser.GetSteamID();
            if (!roots.IsReferenceStateCurrent())
                return Refuse("The pinned roots changed during final account validation.", out error);
            CSteamID finalOwner = SteamMatchmaking.GetLobbyOwner(
                new CSteamID(roots.Session.LobbyId));
            if (!roots.IsReferenceStateCurrent())
                return Refuse("The pinned roots changed during final owner validation.", out error);

            if (finalActor == CSteamID.Nil || finalOwner == CSteamID.Nil ||
                finalActor.m_SteamID != roots.Session.LocalActorSteamId ||
                finalOwner.m_SteamID != roots.Session.HostSteamId ||
                !ActorOperationSession.TryGetCurrent(roots.Session.LobbyId,
                    finalActor.m_SteamID, finalOwner.m_SteamID,
                    out ActorOperationSessionBinding currentSession,
                    out ActorOperationSessionFailure _ ) ||
                !ReferenceEquals(currentSession, roots.Session))
                return Refuse("The authenticated host account or session was replaced.", out error);

            if (roots.Mode == HostWorldMode.SoloProjection && !IsSoloRosterCurrent(roots))
                return Refuse("The host is no longer alone in its lobby, so the solo " +
                    "host world is not current.", out error);

            if (actorScope != null && (actor == null ||
                    !ReferenceEquals(actorScope.Handle, actor) ||
                    !CharacterActorScope.IsCurrentActor(actor) ||
                    !roots.Actor.TryResume(out SteamIdCharacterHandle resumed,
                        out CharacterHandleFailure _) || !ReferenceEquals(resumed, actor)))
                return Refuse("The exact host character admission changed.", out error);

            if (readinessProof != null &&
                !(roots.Mode == HostWorldMode.Online
                    ? roots.Online.IsCurrentNativeHostReadinessProof(
                        roots.Session, readinessProof)
                    : roots.Online.IsCurrentSoloNativeHostReadinessProof(
                        roots.Session, readinessProof)))
                return Refuse("The captured native host readiness proof is stale.", out error);

            // Passive tail: no Steam, character resolution, or logging accessors
            // follow this direct identity comparison.
            if (!roots.IsReferenceStateCurrent())
                return Refuse("A pinned host root changed during the passive tail.", out error);
            return true;
        }

        private static bool RequireCurrent(CaptureRoots roots,
            CharacterActorScope actorScope, SteamIdCharacterHandle actor,
            out string error) => RequireCurrent(roots, actorScope, actor, null, out error);

        // The roster part of the solo-host proof, modelled on the startup entry's solo
        // authorization: the lobby is this host's and holds exactly the host, and no peer
        // has completed admission. A peer who joins while the world is captured fails the
        // next call of this check.
        private static bool IsSoloRosterCurrent(CaptureRoots roots)
        {
            SteamLobbyManager lobby = roots.Lobby;
            if (!lobby.IsHost || lobby.GetLobbyMemberCount() != 1 ||
                roots.Transport.CompletedLobbyPeerAdmissionCount != 0 ||
                SteamMatchmaking.GetLobbyMemberByIndex(
                    new CSteamID(roots.Session.LobbyId), 0).m_SteamID !=
                    roots.Session.LocalActorSteamId)
                return false;
            return roots.IsReferenceStateCurrent() && lobby.IsHost &&
                roots.Transport.CompletedLobbyPeerAdmissionCount == 0;
        }

        private static bool IsPrivateSlotCurrent(SaveSlotData slot,
            CaptureRoots roots) => slot != null && roots != null &&
            ReferenceEquals(slot.linked_save, roots.Save) &&
            string.Equals(slot.filename_no_extension, roots.DiagnosticBasename,
                StringComparison.Ordinal);

        internal static bool IsNativeDataLengthWithinBound(int length, out string error)
        {
            if (length <= 0 || length > MaxNativeDataBytes)
                return Refuse("The native campaign serializer returned an empty or oversized result.", out error);
            error = null;
            return true;
        }

        internal static bool SaveSlotDataSchemaIsExact(out string error)
        {
            error = null;
            FieldInfo[] fields = typeof(SaveSlotData).GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fields.Length != 6 || typeof(SaveSlotData).BaseType != typeof(object))
                return Refuse("The native save-slot metadata schema changed.", out error);

            string[] serialized = { "stats", "real_time", "game_time", "version" };
            for (int i = 0; i < serialized.Length; i++)
            {
                FieldInfo field = FindField(fields, serialized[i]);
                Type expectedType = i < 2 ? typeof(string) : typeof(float);
                if (field == null || field.DeclaringType != typeof(SaveSlotData) ||
                    !field.IsPublic || field.FieldType != expectedType ||
                    field.IsDefined(typeof(NonSerializedAttribute), inherit: false))
                    return Refuse("The serialized save-slot metadata schema changed.", out error);
            }

            string[] localOnly = { "filename_no_extension", "linked_save" };
            for (int i = 0; i < localOnly.Length; i++)
            {
                FieldInfo field = FindField(fields, localOnly[i]);
                Type expectedType = i == 0 ? typeof(string) : typeof(GameSave);
                if (field == null || field.DeclaringType != typeof(SaveSlotData) ||
                    !field.IsPublic || field.FieldType != expectedType ||
                    !field.IsDefined(typeof(NonSerializedAttribute), inherit: false))
                    return Refuse("The nonserialized save-slot metadata schema changed.", out error);
            }

            return true;
        }

        private static FieldInfo FindField(FieldInfo[] fields, string name)
        {
            for (int i = 0; i < fields.Length; i++)
                if (string.Equals(fields[i].Name, name, StringComparison.Ordinal))
                    return fields[i];
            return null;
        }

        private static bool MetadataMatches(SaveSlotData candidate, SaveSlotData source)
        {
            return candidate != null && source != null &&
                string.Equals(candidate.stats, source.stats, StringComparison.Ordinal) &&
                string.Equals(candidate.real_time, source.real_time, StringComparison.Ordinal) &&
                candidate.game_time.Equals(source.game_time) &&
                candidate.version.Equals(source.version) &&
                !float.IsNaN(candidate.game_time) && !float.IsInfinity(candidate.game_time) &&
                !float.IsNaN(candidate.version) && !float.IsInfinity(candidate.version) &&
                candidate.stats != null && candidate.real_time != null;
        }

        private static bool IsDiagnosticBasename(string basename)
        {
            if (basename.Length > 128 || basename == "." || basename == "..")
                return false;
            for (int i = 0; i < basename.Length; i++)
            {
                char c = basename[i];
                if (char.IsControl(c) || c == '/' || c == '\\' || c == ':')
                    return false;
            }
            return true;
        }

        private static bool Refuse(string message, out string error)
        {
            error = message;
            return false;
        }

        private static byte[] Clone(byte[] bytes)
        {
            if (bytes == null)
                return null;
            var copy = new byte[bytes.Length];
            Buffer.BlockCopy(bytes, 0, copy, 0, bytes.Length);
            return copy;
        }

        /// <summary>The host world a capture is pinned to for its whole length.</summary>
        private enum HostWorldMode : byte
        {
            None = 0,

            /// <summary>Online co-op is enabled and this peer is its host.</summary>
            Online = 1,

            /// <summary>A host alone in its lobby: online co-op disabled, solo projection committed.</summary>
            SoloProjection = 2
        }

        private sealed class CaptureRoots
        {
            internal readonly HostWorldMode Mode;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly CharacterActorContext Actor;
            internal readonly SteamP2PManager Transport;
            internal readonly SteamLobbyManager Lobby;
            internal readonly OnlineCoopManager Online;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly WorldGameObject Player;
            internal readonly Item PlayerData;
            internal readonly GameRes PlayerParameters;
            internal readonly World World;
            internal readonly object WorldRoot;
            internal readonly SaveSlotData NativeSlot;
            internal readonly string DiagnosticBasename;
            internal readonly SerializableGameMap Map;
            internal readonly object Quests;
            internal readonly object GameLogics;
            internal readonly TimeOfDay Time;
            internal readonly EnvironmentEngine Environment;
            internal readonly object WorldObjects;
            internal readonly object WorldPoints;

            internal CaptureRoots(ActorOperationSessionBinding session,
                CharacterActorContext actor, SteamP2PManager transport,
                SteamLobbyManager lobby, OnlineCoopManager online, MainGame game,
                GameSave save, WorldGameObject player, Item playerData,
                GameRes playerParameters, World world, object worldRoot,
                SaveSlotData nativeSlot, string diagnosticBasename,
                SerializableGameMap map, object quests, object gameLogics,
                TimeOfDay time, EnvironmentEngine environment,
                object worldObjects, object worldPoints, HostWorldMode mode)
            {
                Mode = mode;
                Session = session;
                Actor = actor;
                Transport = transport;
                Lobby = lobby;
                Online = online;
                Game = game;
                Save = save;
                Player = player;
                PlayerData = playerData;
                PlayerParameters = playerParameters;
                World = world;
                WorldRoot = worldRoot;
                NativeSlot = nativeSlot;
                DiagnosticBasename = diagnosticBasename;
                Map = map;
                Quests = quests;
                GameLogics = gameLogics;
                Time = time;
                Environment = environment;
                WorldObjects = worldObjects;
                WorldPoints = worldPoints;
            }

            internal bool IsReferenceStateCurrent()
            {
                return ReferenceEquals(Transport, SteamP2PManager.Instance) &&
                    ReferenceEquals(Transport.WorldEntryAdmissionSession, Session) &&
                    ReferenceEquals(Lobby, SteamLobbyManager.Instance) &&
                    Lobby.IsInLobby && Lobby.CurrentLobbyID.m_SteamID == Session.LobbyId &&
                    ReferenceEquals(Online, OnlineCoopManager.Instance) &&
                    (Mode == HostWorldMode.Online
                        ? Online.IsOnlineCoopEnabled && Online.IsHost
                        : Mode == HostWorldMode.SoloProjection &&
                          !Online.IsOnlineCoopEnabled && Online.IsHost &&
                          Online.IsSoloHostProjectionActive) &&
                    ReferenceEquals(MainGame.me, Game) && MainGame.game_started &&
                    ReferenceEquals(Game.save, Save) && ReferenceEquals(Game.player, Player) &&
                    ReferenceEquals(Player.data, PlayerData) &&
                    ReferenceEquals(PlayerData.GetParams(), PlayerParameters) &&
                    ReferenceEquals(Game.world, World) &&
                    ReferenceEquals(Game.world_root, WorldRoot) &&
                    ReferenceEquals(Game.save_slot, NativeSlot) &&
                    string.Equals(NativeSlot.filename_no_extension,
                        DiagnosticBasename, StringComparison.Ordinal) &&
                    ReferenceEquals(Save.map, Map) &&
                    ReferenceEquals(Save.quests, Quests) &&
                    ReferenceEquals(Save.game_logics, GameLogics) &&
                    ReferenceEquals(TimeOfDay.me, Time) &&
                    ReferenceEquals(EnvironmentEngine.me, Environment) &&
                    ReferenceEquals(WorldMap.objs, WorldObjects) &&
                    ReferenceEquals(WorldMap.gd_points, WorldPoints);
            }
        }
    }
}
