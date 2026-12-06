using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Stores multiplayer-only player positions next to the game's normal save files.
    /// The base game only has one GameSave.player_position, so each peer needs a
    /// SteamID-keyed position before PlayerComponent.SpawnPlayer resets the local player.
    /// </summary>
    public static class MultiplayerSavePositions
    {
        private const int CurrentVersion = 1;
        private const string SidecarExtension = ".coop_positions.json";
        private const string SidecarStageSuffix = ".new";
        private const float PositionZRepairEpsilon = 0.001f;
        private static readonly UTF8Encoding SidecarEncoding = new UTF8Encoding(false);

        /// <summary>
        /// The file operations of the atomic sidecar writer. The default is the
        /// local file system with the checkpoint store's durable flush and rename;
        /// a test replaces it to inject stage, write, flush and promotion faults.
        /// </summary>
        internal interface IPositionSidecarFiles
        {
            Stream CreateStage(string path);
            void FlushStage(Stream stage);
            void Promote(string stagePath, string sidecarPath, bool replaceExisting);
        }

        private sealed class LocalPositionSidecarFiles : IPositionSidecarFiles
        {
            public Stream CreateStage(string path) => new FileStream(path,
                FileMode.CreateNew, FileAccess.Write, FileShare.None);

            public void FlushStage(Stream stage)
                => CheckpointPublicationDurability.FlushFile(stage);

            public void Promote(string stagePath, string sidecarPath, bool replaceExisting)
            {
                if (replaceExisting)
                    CheckpointPublicationDurability.Replace(stagePath, sidecarPath);
                else
                    CheckpointPublicationDurability.MoveNoReplace(stagePath, sidecarPath);
            }
        }

        internal static IPositionSidecarFiles SidecarFiles { get; set; } =
            new LocalPositionSidecarFiles();

        [Serializable]
        public class PositionFile
        {
            public int version;
            public string slot;
            public string savedAtUtc;
            public PlayerPositionEntry[] players = new PlayerPositionEntry[0];
        }

        [Serializable]
        public class PlayerPositionEntry
        {
            public string steamId;
            public bool isHost;
            public float x;
            public float y;
            public float z;

            public Vector3 ToVector3()
            {
                return new Vector3(x, y, z);
            }
        }

        public static bool CaptureCurrentSession(SaveSlotData slot)
        {
            return CaptureCurrentSession(slot?.filename_no_extension, null);
        }

        public static bool CaptureCurrentSession(SaveSlotData slot,
            Func<bool> isCurrent)
        {
            return CaptureCurrentSession(slot?.filename_no_extension, isCurrent);
        }

        public static bool CaptureCurrentSession(string slotFilename)
        {
            return CaptureCurrentSession(slotFilename, null);
        }

        public static bool CaptureCurrentSession(string slotFilename,
            Func<bool> isCurrent)
        {
            if (string.IsNullOrEmpty(slotFilename))
            {
                CoopMod.Logger.LogWarning("[MultiplayerSavePositions] Cannot capture positions without a slot filename");
                return false;
            }

            // A campaign checkpoint slot's position sidecar is written by its own
            // materialization, from the positions the checkpoint carries, and its receipt
            // names those exact bytes. A capture here would replace them and unbind the slot.
            if (CheckpointNativeMaterializationCodec.IsReservedBasename(slotFilename))
            {
                CoopMod.Logger.LogInfo(
                    $"[MultiplayerSavePositions] Not writing positions for campaign checkpoint slot '{slotFilename}': its checkpoint carries them");
                return false;
            }

            if (!IsInMultiplayerLobby())
            {
                return false;
            }
            if (isCurrent != null && !isCurrent())
                return false;

            try
            {
                var lobby = SteamLobbyManager.Instance;
                var data = new PositionFile
                {
                    version = CurrentVersion,
                    slot = slotFilename,
                    savedAtUtc = DateTime.UtcNow.ToString("o")
                };
                var capturedPlayers = new List<PlayerPositionEntry>();
                var capturedSteamIds = new HashSet<string>();

                CSteamID localSteamId = SteamUser.GetSteamID();
                if (TryGetLocalPlayerPosition(out Vector3 localPosition))
                {
                    AddCapturedEntry(capturedPlayers, capturedSteamIds, CreateEntry(localSteamId, lobby.IsHost, localPosition));
                    CoopMod.Logger.LogInfo($"[MultiplayerSavePositions] Captured local player {localSteamId.m_SteamID} at {localPosition}");
                }
                else
                {
                    CoopMod.Logger.LogWarning("[MultiplayerSavePositions] Could not capture local player position");
                }

                OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
                List<KeyValuePair<CSteamID, PlayerComponent>> remotePlayers =
                    onlineCoop?.GetRemotePlayersSnapshot();
                CSteamID lobbyOwner = SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID);
                if (remotePlayers != null)
                {
                    for (int i = 0; i < remotePlayers.Count; i++)
                    {
                        CSteamID remoteSteamId = remotePlayers[i].Key;
                        if (onlineCoop.TryGetRemotePlayerSavePosition(
                                remoteSteamId,
                                out Vector3 remotePosition))
                        {
                            AddCapturedEntry(
                                capturedPlayers,
                                capturedSteamIds,
                                CreateEntry(
                                    remoteSteamId,
                                    remoteSteamId == lobbyOwner,
                                    remotePosition));
                            CoopMod.Logger.LogInfo(
                                $"[MultiplayerSavePositions] Captured remote player " +
                                $"{remoteSteamId.m_SteamID} at {remotePosition}");
                        }
                    }
                }

                if (remotePlayers == null || remotePlayers.Count == 0)
                {
                    CoopMod.Logger.LogInfo(
                        "[MultiplayerSavePositions] No remote player positions available to capture");
                }

                PreservePreviousEntries(slotFilename, capturedPlayers, capturedSteamIds);
                data.players = capturedPlayers.ToArray();

                if (data.players.Length == 0)
                {
                    CoopMod.Logger.LogWarning("[MultiplayerSavePositions] No player positions captured; sidecar not written");
                    return false;
                }

                string json = SerializePositionFile(data);
                if (!TryDeserializePositionFile(json, out PositionFile serializedData) ||
                    serializedData.players == null ||
                    serializedData.players.Length != data.players.Length)
                {
                    CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Refusing to write invalid serialized sidecar for '{slotFilename}'");
                    return false;
                }

                if (isCurrent != null && !isCurrent())
                {
                    CoopMod.Logger.LogWarning(
                        $"[MultiplayerSavePositions] Session changed before writing positions for '{slotFilename}'");
                    return false;
                }
                if (!TryPublishSidecar(GetSidecarPath(slotFilename), json,
                        out string publishError))
                {
                    CoopMod.Logger.LogWarning(
                        $"[MultiplayerSavePositions] Could not publish the positions of '{slotFilename}': {publishError}");
                    return false;
                }
                CoopMod.Logger.LogInfo($"[MultiplayerSavePositions] Wrote {data.players.Length} player position(s) for slot '{slotFilename}' ({json.Length} bytes)");
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Failed to capture positions for '{slotFilename}': {ex.Message}");
                return false;
            }
        }

        public static bool TryApplyLocalPositionForCurrentSlot()
        {
            if (!IsInMultiplayerLobby())
            {
                return false;
            }

            SaveSlotData slot = MainGame.me?.save_slot;
            if (slot == null || string.IsNullOrEmpty(slot.filename_no_extension) || MainGame.me?.save == null)
            {
                CoopMod.Logger.LogDebug("[MultiplayerSavePositions] No loaded save slot available while applying local position");
                return false;
            }

            try
            {
                if (!TryReadPositionFile(slot.filename_no_extension, out PositionFile data))
                {
                    CoopMod.Logger.LogInfo($"[MultiplayerSavePositions] No multiplayer position sidecar for slot '{slot.filename_no_extension}'");
                    return false;
                }

                CSteamID localSteamId = SteamUser.GetSteamID();
                PlayerPositionEntry entry = FindEntry(data, localSteamId);
                if (entry == null)
                {
                    CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Sidecar for '{slot.filename_no_extension}' has no entry for local SteamID {localSteamId.m_SteamID}");
                    return false;
                }

                Vector3 oldPosition = MainGame.me.save.player_position;
                Vector3 newPosition = GetEntryPosition(data, entry, "local apply");
                MainGame.me.save.player_position = newPosition;
                CoopMod.Logger.LogInfo($"[MultiplayerSavePositions] Applied local saved position for {localSteamId.m_SteamID}: {oldPosition} -> {newPosition}");
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Failed to apply local position: {ex.Message}");
                return false;
            }
        }

        public static bool TryGetSavedPositionForSteam(CSteamID steamId, out Vector3 position)
        {
            position = Vector3.zero;

            if (steamId == CSteamID.Nil || !IsInMultiplayerLobby())
            {
                return false;
            }

            SaveSlotData slot = MainGame.me?.save_slot;
            if (slot == null || string.IsNullOrEmpty(slot.filename_no_extension))
            {
                return false;
            }

            if (!TryReadPositionFile(slot.filename_no_extension, out PositionFile data))
            {
                return false;
            }

            PlayerPositionEntry entry = FindEntry(data, steamId);
            if (entry == null)
            {
                return false;
            }

            position = GetEntryPosition(data, entry, "remote spawn");
            return true;
        }

        public static string ReadSidecarJson(string slotFilename)
        {
            if (string.IsNullOrEmpty(slotFilename))
            {
                return null;
            }

            try
            {
                string path = GetSidecarPath(slotFilename);
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Failed to read sidecar for '{slotFilename}': {ex.Message}");
                return null;
            }
        }

        public static bool WriteSidecarJson(string slotFilename, string json)
        {
            try
            {
                return WriteSidecarJson(PlatformSpecific.GetSaveFolder(),
                    slotFilename, json, null);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[MultiplayerSavePositions] Failed to resolve save folder for '{slotFilename}': {ex.Message}");
                return false;
            }
        }

        internal static bool WriteSidecarJson(string saveFolder,
            string slotFilename, string json, Func<bool> isCurrent)
        {
            if (string.IsNullOrEmpty(slotFilename))
            {
                return false;
            }

            try
            {
                if (isCurrent != null && !isCurrent())
                    return false;

                if (string.IsNullOrEmpty(json))
                {
                    DeleteSidecar(saveFolder, slotFilename, isCurrent);
                    return true;
                }

                // Validate before writing so corrupted transfer data does not poison a cached slot.
                if (!TryGetJsonArray(json, "players", out string playersJson) ||
                    !TryDeserializePositionFile(json, out PositionFile data) ||
                    data.players == null)
                {
                    CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Refusing invalid sidecar JSON for '{slotFilename}'");
                    return false;
                }

                if (data.players.Length == 0)
                {
                    if (!string.IsNullOrWhiteSpace(playersJson))
                    {
                        CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Refusing unrecognized sidecar player entries for '{slotFilename}'");
                        return false;
                    }
                    CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Refusing empty sidecar JSON for '{slotFilename}'");
                    DeleteSidecar(saveFolder, slotFilename, isCurrent);
                    return false;
                }

                string normalizedJson = SerializePositionFile(data);
                string path = GetSidecarPath(saveFolder, slotFilename);
                if ((isCurrent != null && !isCurrent()) ||
                    !IsSafeSidecarTarget(saveFolder, slotFilename, path))
                    return false;
                if (!TryPublishSidecar(path, normalizedJson, out string publishError))
                {
                    CoopMod.Logger.LogWarning(
                        $"[MultiplayerSavePositions] Could not publish the transferred sidecar of '{slotFilename}': {publishError}");
                    return false;
                }
                CoopMod.Logger.LogInfo($"[MultiplayerSavePositions] Wrote transferred position sidecar for slot '{slotFilename}' ({data.players.Length} player(s), {normalizedJson.Length} bytes)");
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Failed to write sidecar for '{slotFilename}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Publishes one sidecar as a unit. The bytes are written and flushed to a
        /// stage beside it, promoted over the previous sidecar with one rename, and
        /// read back; the previous sidecar is never truncated or half-written, so a
        /// failure at any step leaves it exactly as it was. A stage that exists when
        /// a step fails is kept: after an interrupted promotion it is the only copy
        /// of the new bytes. The bytes are the ones <c>File.WriteAllText</c> wrote.
        /// </summary>
        private static bool TryPublishSidecar(string path, string json, out string error)
        {
            error = null;
            byte[] bytes = SidecarEncoding.GetBytes(json);
            string stagePath = path + "." + Guid.NewGuid().ToString("N").Substring(0, 12) +
                SidecarStageSuffix;
            IPositionSidecarFiles files = SidecarFiles;
            try
            {
                bool replaceExisting = File.Exists(path);
                using (Stream stage = files.CreateStage(stagePath))
                {
                    stage.Write(bytes, 0, bytes.Length);
                    files.FlushStage(stage);
                }
                files.Promote(stagePath, path, replaceExisting);
            }
            catch (Exception exception)
            {
                error = "the sidecar was not replaced (" + exception.GetType().Name + ")";
                return false;
            }

            // A completed rename is not proof of the bytes: read them back.
            try
            {
                byte[] published = File.ReadAllBytes(path);
                if (published.Length != bytes.Length)
                {
                    error = "the published sidecar has a different length";
                    return false;
                }
                for (int index = 0; index < bytes.Length; index++)
                {
                    if (published[index] != bytes[index])
                    {
                        error = "the published sidecar differs from the bytes written";
                        return false;
                    }
                }
            }
            catch (Exception exception)
            {
                error = "the published sidecar could not be read back (" +
                    exception.GetType().Name + ")";
                return false;
            }
            return true;
        }

        public static void DeleteSidecar(string slotFilename)
        {
            try
            {
                DeleteSidecar(PlatformSpecific.GetSaveFolder(), slotFilename, null);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[MultiplayerSavePositions] Failed to resolve save folder for '{slotFilename}': {ex.Message}");
            }
        }

        internal static void DeleteSidecar(string saveFolder, string slotFilename,
            Func<bool> isCurrent)
        {
            if (string.IsNullOrEmpty(slotFilename))
            {
                return;
            }

            try
            {
                if (isCurrent != null && !isCurrent())
                    return;
                string path = GetSidecarPath(saveFolder, slotFilename);
                if (File.Exists(path))
                {
                    if (!IsSafeSidecarTarget(saveFolder, slotFilename, path) ||
                        (isCurrent != null && !isCurrent()))
                        return;
                    File.Delete(path);
                    CoopMod.Logger.LogInfo($"[MultiplayerSavePositions] Deleted stale position sidecar for slot '{slotFilename}'");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Failed to delete sidecar for '{slotFilename}': {ex.Message}");
            }
        }

        private static string GetSidecarPath(string slotFilename)
        {
            return PlatformSpecific.GetSaveFolder() + slotFilename + SidecarExtension;
        }

        private static string GetSidecarPath(string saveFolder, string slotFilename)
        {
            return Path.Combine(saveFolder ?? string.Empty,
                slotFilename + SidecarExtension);
        }

        private static bool IsSafeSidecarTarget(string saveFolder,
            string slotFilename, string path)
        {
            if (string.IsNullOrWhiteSpace(saveFolder) ||
                string.IsNullOrWhiteSpace(slotFilename) || slotFilename == "." ||
                slotFilename == ".." || slotFilename.IndexOfAny(new[]
                    { '/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0' }) >= 0)
                return false;

            try
            {
                string folder = Path.GetFullPath(saveFolder);
                if (!Path.IsPathRooted(saveFolder) || !Directory.Exists(folder))
                    return false;
                FileAttributes folderAttributes = File.GetAttributes(folder);
                if ((folderAttributes & FileAttributes.Directory) == 0 ||
                    (folderAttributes & (FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0)
                    return false;

                string fullPath = Path.GetFullPath(path);
                string expectedParent = folder.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                string actualParent = (Path.GetDirectoryName(fullPath) ?? string.Empty)
                    .TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar);
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!string.Equals(expectedParent, actualParent, comparison))
                    return false;

                try
                {
                    FileAttributes attributes = File.GetAttributes(fullPath);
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

        internal static bool IsSafeReceivedSidecarTarget(string saveFolder,
            string slotFilename)
        {
            try
            {
                return IsSafeSidecarTarget(saveFolder, slotFilename,
                    GetSidecarPath(saveFolder, slotFilename));
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadPositionFile(string slotFilename, out PositionFile data)
        {
            data = null;
            string json = ReadSidecarJson(slotFilename);
            if (string.IsNullOrEmpty(json))
            {
                return false;
            }

            return TryDeserializePositionFile(json, out data) && data != null && data.players != null;
        }

        private static string SerializePositionFile(PositionFile data)
        {
            var validPlayers = new List<PlayerPositionEntry>();
            if (data.players != null)
            {
                for (int i = 0; i < data.players.Length; i++)
                {
                    if (data.players[i] != null)
                    {
                        validPlayers.Add(data.players[i]);
                    }
                }
            }

            var builder = new StringBuilder();
            builder.AppendLine("{");
            builder.Append("  \"version\": ").Append(data.version).AppendLine(",");
            builder.Append("  \"slot\": \"").Append(EscapeJson(data.slot)).AppendLine("\",");
            builder.Append("  \"savedAtUtc\": \"").Append(EscapeJson(data.savedAtUtc)).AppendLine("\",");
            builder.AppendLine("  \"players\": [");

            for (int i = 0; i < validPlayers.Count; i++)
            {
                PlayerPositionEntry entry = validPlayers[i];
                builder.Append("    { ");
                builder.Append("\"steamId\": \"").Append(EscapeJson(entry.steamId)).Append("\", ");
                builder.Append("\"isHost\": ").Append(entry.isHost ? "true" : "false").Append(", ");
                builder.Append("\"x\": ").Append(FormatFloat(entry.x)).Append(", ");
                builder.Append("\"y\": ").Append(FormatFloat(entry.y)).Append(", ");
                builder.Append("\"z\": ").Append(FormatFloat(entry.z));
                builder.Append(" }");

                if (i < validPlayers.Count - 1)
                {
                    builder.Append(",");
                }

                builder.AppendLine();
            }

            builder.AppendLine("  ]");
            builder.AppendLine("}");
            return builder.ToString();
        }

        private static bool TryDeserializePositionFile(string json, out PositionFile data)
        {
            data = null;
            if (string.IsNullOrEmpty(json))
            {
                return false;
            }

            try
            {
                // A sidecar without a version key is the first beta's file and reads as version
                // 1. A sidecar that names a version has to name the one this build writes: a
                // newer build's file (or any value no build wrote, or one that is not an
                // integer) may mean something this build cannot read, so it is refused and
                // stays on disk as it is. A refused sidecar reads as absent.
                int version = CurrentVersion;
                if (TryFindVersionKey(json, out int versionIndex))
                {
                    int versionEnd = ReadJsonTokenEnd(json, versionIndex);
                    if (!int.TryParse(json.Substring(versionIndex, versionEnd - versionIndex), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out version) || version != CurrentVersion)
                    {
                        CoopMod.Logger.LogWarning(
                            "[MultiplayerSavePositions] Ignoring a position sidecar whose version is not " + CurrentVersion);
                        return false;
                    }
                }

                TryGetJsonString(json, "slot", out string slot);
                TryGetJsonString(json, "savedAtUtc", out string savedAtUtc);

                var players = new List<PlayerPositionEntry>();
                if (TryGetJsonArray(json, "players", out string playersJson))
                {
                    int index = 0;
                    while (TryGetNextJsonObject(playersJson, ref index, out string playerJson))
                    {
                        if (TryDeserializePlayerEntry(playerJson, out PlayerPositionEntry entry))
                        {
                            players.Add(entry);
                        }
                    }
                }

                data = new PositionFile
                {
                    version = version,
                    slot = slot,
                    savedAtUtc = savedAtUtc,
                    players = players.ToArray()
                };
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Failed to parse sidecar JSON: {ex.Message}");
                return false;
            }
        }

        private static bool TryDeserializePlayerEntry(string json, out PlayerPositionEntry entry)
        {
            entry = null;
            if (!TryGetJsonString(json, "steamId", out string steamId) ||
                !TryGetJsonFloat(json, "x", out float x) ||
                !TryGetJsonFloat(json, "y", out float y) ||
                !TryGetJsonFloat(json, "z", out float z))
            {
                return false;
            }

            TryGetJsonBool(json, "isHost", out bool isHost);
            entry = new PlayerPositionEntry
            {
                steamId = steamId,
                isHost = isHost,
                x = x,
                y = y,
                z = z
            };
            return true;
        }

        private static bool TryGetJsonInt(string json, string fieldName, out int value)
        {
            value = 0;
            if (!TryFindJsonValue(json, fieldName, out int valueIndex))
            {
                return false;
            }

            int endIndex = ReadJsonTokenEnd(json, valueIndex);
            return int.TryParse(json.Substring(valueIndex, endIndex - valueIndex), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryGetJsonFloat(string json, string fieldName, out float value)
        {
            value = 0f;
            if (!TryFindJsonValue(json, fieldName, out int valueIndex))
            {
                return false;
            }

            int endIndex = ReadJsonTokenEnd(json, valueIndex);
            return float.TryParse(json.Substring(valueIndex, endIndex - valueIndex), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryGetJsonBool(string json, string fieldName, out bool value)
        {
            value = false;
            if (!TryFindJsonValue(json, fieldName, out int valueIndex))
            {
                return false;
            }

            if (valueIndex + 4 <= json.Length && string.Compare(json, valueIndex, "true", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
            {
                value = true;
                return true;
            }

            if (valueIndex + 5 <= json.Length && string.Compare(json, valueIndex, "false", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
            {
                value = false;
                return true;
            }

            return false;
        }

        private static bool TryGetJsonString(string json, string fieldName, out string value)
        {
            value = null;
            if (!TryFindJsonValue(json, fieldName, out int valueIndex) || valueIndex >= json.Length || json[valueIndex] != '"')
            {
                return false;
            }

            var builder = new StringBuilder();
            bool isEscaped = false;
            for (int i = valueIndex + 1; i < json.Length; i++)
            {
                char c = json[i];
                if (isEscaped)
                {
                    switch (c)
                    {
                        case '"':
                        case '\\':
                        case '/':
                            builder.Append(c);
                            break;
                        case 'b':
                            builder.Append('\b');
                            break;
                        case 'f':
                            builder.Append('\f');
                            break;
                        case 'n':
                            builder.Append('\n');
                            break;
                        case 'r':
                            builder.Append('\r');
                            break;
                        case 't':
                            builder.Append('\t');
                            break;
                        case 'u':
                            if (i + 4 < json.Length &&
                                int.TryParse(json.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int codePoint))
                            {
                                builder.Append((char)codePoint);
                                i += 4;
                            }
                            break;
                        default:
                            builder.Append(c);
                            break;
                    }

                    isEscaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    isEscaped = true;
                    continue;
                }

                if (c == '"')
                {
                    value = builder.ToString();
                    return true;
                }

                builder.Append(c);
            }

            return false;
        }

        private static bool TryGetJsonArray(string json, string fieldName, out string arrayJson)
        {
            arrayJson = null;
            if (!TryFindJsonValue(json, fieldName, out int valueIndex) || valueIndex >= json.Length || json[valueIndex] != '[')
            {
                return false;
            }

            bool inString = false;
            bool isEscaped = false;
            int depth = 0;
            int contentStart = valueIndex + 1;

            for (int i = valueIndex; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    if (isEscaped)
                    {
                        isEscaped = false;
                    }
                    else if (c == '\\')
                    {
                        isEscaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }

                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                }
                else if (c == '[')
                {
                    depth++;
                }
                else if (c == ']')
                {
                    depth--;
                    if (depth == 0)
                    {
                        arrayJson = json.Substring(contentStart, i - contentStart);
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryGetNextJsonObject(string json, ref int index, out string objectJson)
        {
            objectJson = null;

            while (index < json.Length && json[index] != '{')
            {
                index++;
            }

            if (index >= json.Length)
            {
                return false;
            }

            bool inString = false;
            bool isEscaped = false;
            int depth = 0;
            int objectStart = index;

            for (; index < json.Length; index++)
            {
                char c = json[index];
                if (inString)
                {
                    if (isEscaped)
                    {
                        isEscaped = false;
                    }
                    else if (c == '\\')
                    {
                        isEscaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }

                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                }
                else if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        objectJson = json.Substring(objectStart, index - objectStart + 1);
                        index++;
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Finds the value of the top-level "version" key: a key token that follows "{" or ",", not a
        /// string value that happens to read "version". False when the sidecar names no version.
        /// </summary>
        private static bool TryFindVersionKey(string json, out int valueIndex)
        {
            valueIndex = -1;
            const string token = "\"version\"";
            for (int at = json.IndexOf(token, StringComparison.Ordinal); at >= 0;
                 at = json.IndexOf(token, at + token.Length, StringComparison.Ordinal))
            {
                int before = at - 1;
                while (before >= 0 && char.IsWhiteSpace(json[before])) before--;
                if (before >= 0 && json[before] != '{' && json[before] != ',') continue;
                int index = at + token.Length;
                while (index < json.Length && char.IsWhiteSpace(json[index])) index++;
                if (index >= json.Length || json[index] != ':') continue;
                index++;
                while (index < json.Length && char.IsWhiteSpace(json[index])) index++;
                valueIndex = index;
                return index < json.Length;
            }

            return false;
        }

        private static bool TryFindJsonValue(string json, string fieldName, out int valueIndex)
        {
            valueIndex = -1;
            string fieldToken = "\"" + fieldName + "\"";
            int fieldIndex = json.IndexOf(fieldToken, StringComparison.Ordinal);
            if (fieldIndex < 0)
            {
                return false;
            }

            int colonIndex = json.IndexOf(':', fieldIndex + fieldToken.Length);
            if (colonIndex < 0)
            {
                return false;
            }

            valueIndex = colonIndex + 1;
            while (valueIndex < json.Length && char.IsWhiteSpace(json[valueIndex]))
            {
                valueIndex++;
            }

            return valueIndex < json.Length;
        }

        private static int ReadJsonTokenEnd(string json, int startIndex)
        {
            int endIndex = startIndex;
            while (endIndex < json.Length)
            {
                char c = json[endIndex];
                if (char.IsWhiteSpace(c) || c == ',' || c == '}' || c == ']')
                {
                    break;
                }

                endIndex++;
            }

            return endIndex;
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '\b':
                        builder.Append("\\b");
                        break;
                    case '\f':
                        builder.Append("\\f");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (c < ' ')
                        {
                            builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(c);
                        }

                        break;
                }
            }

            return builder.ToString();
        }

        private static string FormatFloat(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                return "0";
            }

            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static void AddCapturedEntry(List<PlayerPositionEntry> players, HashSet<string> capturedSteamIds, PlayerPositionEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.steamId))
            {
                return;
            }

            for (int i = players.Count - 1; i >= 0; i--)
            {
                if (players[i] != null && players[i].steamId == entry.steamId)
                {
                    players.RemoveAt(i);
                }
            }

            players.Add(entry);
            capturedSteamIds.Add(entry.steamId);
        }

        private static void PreservePreviousEntries(string slotFilename, List<PlayerPositionEntry> players, HashSet<string> capturedSteamIds)
        {
            if (!TryReadPositionFile(slotFilename, out PositionFile existing) || existing.players == null)
            {
                return;
            }

            for (int i = 0; i < existing.players.Length; i++)
            {
                PlayerPositionEntry entry = existing.players[i];
                if (entry == null || string.IsNullOrEmpty(entry.steamId) || capturedSteamIds.Contains(entry.steamId))
                {
                    continue;
                }

                players.Add(entry);
                capturedSteamIds.Add(entry.steamId);
                CoopMod.Logger.LogInfo($"[MultiplayerSavePositions] Preserved previous position for disconnected player {entry.steamId}");
            }
        }

        private static PlayerPositionEntry CreateEntry(CSteamID steamId, bool isHost, Vector3 position)
        {
            return new PlayerPositionEntry
            {
                steamId = steamId.m_SteamID.ToString(),
                isHost = isHost,
                x = position.x,
                y = position.y,
                z = position.z
            };
        }

        private static PlayerPositionEntry FindEntry(PositionFile data, CSteamID steamId)
        {
            if (data?.players == null)
            {
                return null;
            }

            string steamIdText = steamId.m_SteamID.ToString();
            for (int i = 0; i < data.players.Length; i++)
            {
                PlayerPositionEntry entry = data.players[i];
                if (entry != null && entry.steamId == steamIdText)
                {
                    return entry;
                }
            }

            return null;
        }

        private static Vector3 GetEntryPosition(PositionFile data, PlayerPositionEntry entry, string reason)
        {
            Vector3 position = entry.ToVector3();
            if (Mathf.Abs(position.z) <= PositionZRepairEpsilon &&
                TryGetFallbackZ(data, entry, out float fallbackZ))
            {
                CoopMod.Logger.LogWarning($"[MultiplayerSavePositions] Repaired zero-Z saved position for {entry.steamId} during {reason}: z={position.z:F1} -> z={fallbackZ:F1}");
                position.z = fallbackZ;
            }

            return position;
        }

        private static bool TryGetFallbackZ(PositionFile data, PlayerPositionEntry sourceEntry, out float z)
        {
            z = 0f;
            if (data?.players == null)
            {
                return false;
            }

            for (int i = 0; i < data.players.Length; i++)
            {
                PlayerPositionEntry entry = data.players[i];
                if (entry == null || entry == sourceEntry || Mathf.Abs(entry.z) <= PositionZRepairEpsilon)
                {
                    continue;
                }

                z = entry.z;
                return true;
            }

            return false;
        }

        private static bool TryGetLocalPlayerPosition(out Vector3 position)
        {
            position = Vector3.zero;

            if (MainGame.me?.player != null)
            {
                position = MainGame.me.player.transform.localPosition;
                return true;
            }

            if (MainGame.me?.save != null)
            {
                position = MainGame.me.save.player_position;
                return true;
            }

            return false;
        }

        private static bool IsInMultiplayerLobby()
        {
            var lobby = SteamLobbyManager.Instance;
            return lobby != null && lobby.IsInLobby && lobby.CurrentLobbyID != CSteamID.Nil;
        }
    }
}
