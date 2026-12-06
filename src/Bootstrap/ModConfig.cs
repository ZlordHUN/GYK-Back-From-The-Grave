using BepInEx.Configuration;
using GraveyardKeeperCoop.Multiplayer;
using System;

namespace GraveyardKeeperCoop
{
    public class ModConfig
    {
        // Singleton for easy access
        public static ModConfig Instance { get; private set; }

        // ===== Network Settings =====
        public static ConfigEntry<string> ServerIP;
        public static ConfigEntry<int> ServerPort;
        public static ConfigEntry<bool> IsHost;
        public static ConfigEntry<int> MaxPlayers;
        public static ConfigEntry<SessionVisibility> HostedSessionVisibility;
        public static ConfigEntry<string> FavoriteServerHostIds;
        public static ConfigEntry<string> FavoriteServerNames;
        public static ConfigEntry<int> NetworkTickRate;
        public static ConfigEntry<bool> EnableLiveWGOStateSync;
        public static ConfigEntry<bool> EnablePlayerVisualSync;
        public static ConfigEntry<bool> EnableNpcVisualSync;
        public static ConfigEntry<bool> EnableLiveWGOTransformSync;
        public static ConfigEntry<bool> EnableHostAuthorityInteractions;
        public static ConfigEntry<string> HostAuthorityObjectIds;
        public static ConfigEntry<bool> EnableJoinerProfilePersistence;
        public static ConfigEntry<bool> StrictJoinChecks;
        public static ConfigEntry<bool> EnableTypedHostSave;
        public static ConfigEntry<int> KeepCheckpointRevisions;
        public static ConfigEntry<bool> EnableLegacyConversion;
        public static ConfigEntry<bool> EnableMultiplayerTypedSave;
        public static ConfigEntry<bool> EnableNetworkDebugOverlay;
        public static ConfigEntry<bool> EnableSaveDiagnostics;
        public static ConfigEntry<bool> EnableHostCheckpoint;
        public static ConfigEntry<bool> EnablePerformanceProfiling;
        public static ConfigEntry<string> TestFixtureId;
        public static ConfigEntry<float> ReliableChannelChaosDropRate;
        public static ConfigEntry<bool> ForceNativeReliableRoute;
        public static ConfigEntry<string> NetworkFaultUnreliable;
        public static ConfigEntry<string> NetworkFaultReliable;
        public static ConfigEntry<string> NetworkFaultBulk;
        public static ConfigEntry<int> NetworkFaultSeed;
        public static ConfigEntry<bool> EnableLocalMotionSmoothing;
        public static ConfigEntry<bool> OverrideFramePacing;
        public static ConfigEntry<int> TargetFrameRate;

        // ===== Local Co-op Settings =====
        public static ConfigEntry<bool> EnableLocalCoop;
        public static ConfigEntry<CameraMode> LocalCoopCameraMode;

        // ===== Dialogue to Chat Settings =====
        public static ConfigEntry<bool> EnableDialogueToChat;
        public static ConfigEntry<bool> ShowNPCDialogue;
        public static ConfigEntry<bool> ShowPlayerChoices;

        // ===== Chat Settings =====
        public static ConfigEntry<ChatMode> InGameChatMode;
        public static ConfigEntry<bool> ShowChatBubbles;
        public static ConfigEntry<float> ChatBubbleDuration;

        // ===== DLC Settings =====
        public static ConfigEntry<bool> EnableDLCStories;
        public static ConfigEntry<bool> EnableDLCRefugees;
        public static ConfigEntry<bool> EnableDLCSouls;
        public static ConfigEntry<bool> EnableCheats;

        // ===== Player Cosmetics =====
        public ConfigEntry<int> PlayerPantsColor;
        public ConfigEntry<int> PlayerShirtColor;
        public ConfigEntry<int> PlayerHairColor;
        public ConfigEntry<int> PlayerSkinTone;
        public ConfigEntry<int> PlayerEyeColor;
        public ConfigEntry<int> PlayerPantsTone;
        public ConfigEntry<int> PlayerShirtTone;
        public ConfigEntry<int> PlayerHairTone;
        public ConfigEntry<int> PlayerSkinShade;
        public ConfigEntry<int> PlayerEyeTone;
        public ConfigEntry<string> PlayerRecentCosmeticColors;
        public ConfigEntry<string> PlayerCosmeticPresets;

        public enum CameraMode
        {
            Shared,      // Single camera following midpoint between players (WORKING)
            SplitScreen  // Split screen mode (NOT IMPLEMENTED - for future)
        }

        public enum ChatMode
        {
            Overlay,     // In-game chat overlay (GYK style) - always visible, press Enter to type
            Button       // Chat button in multiplayer menu - opens chat panel
        }

        public enum SessionVisibility
        {
            Public,
            Friends,
            Private
        }

        public static string GetDLCRequirementsString()
        {
            var parts = new System.Collections.Generic.List<string>();
            if (EnableDLCStories.Value) parts.Add("stories");
            if (EnableDLCRefugees.Value) parts.Add("refugees");
            if (EnableDLCSouls.Value) parts.Add("souls");
            return string.Join(",", parts);
        }

        public static bool CheckDLCAvailability(out string missingDLCs)
        {
            var missing = new System.Collections.Generic.List<string>();
            if (EnableDLCStories.Value && !DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Stories))
                missing.Add("Stranger Sins");
            if (EnableDLCRefugees.Value && !DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Refugees))
                missing.Add("Game of Crone");
            if (EnableDLCSouls.Value && !DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Souls))
                missing.Add("Better Save Soul");
            missingDLCs = string.Join(", ", missing);
            return missing.Count == 0;
        }

        public static bool IsDLCRequired(string dlcId)
        {
            switch (dlcId)
            {
                case "stories": return EnableDLCStories.Value;
                case "refugees": return EnableDLCRefugees.Value;
                case "souls": return EnableDLCSouls.Value;
                default: return false;
            }
        }

        public static bool HasRequiredDLCs(string hostRequirements, out string missingDLCs)
        {
            var missing = new System.Collections.Generic.List<string>();
            if (string.IsNullOrEmpty(hostRequirements)) { missingDLCs = ""; return true; }
            var required = hostRequirements.Split(',');
            foreach (var req in required)
            {
                string dlc = req.Trim();
                switch (dlc)
                {
                    case "stories":
                        if (!DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Stories))
                            missing.Add("Stranger Sins");
                        break;
                    case "refugees":
                        if (!DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Refugees))
                            missing.Add("Game of Crone");
                        break;
                    case "souls":
                        if (!DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Souls))
                            missing.Add("Better Save Soul");
                        break;
                }
            }
            missingDLCs = string.Join(", ", missing);
            return missing.Count == 0;
        }

        public static void InitConfig(ConfigFile config)
        {
            // ===== Network Settings =====
            IsHost = config.Bind("Network",
                "IsHost",
                false,
                "Legacy setting that no connection logic uses: multiplayer runs through Steam " +
                "lobbies, and whoever creates the lobby hosts it.");

            ServerIP = config.Bind("Network",
                "ServerIP",
                "",
                "Legacy setting that no connection logic uses: there is no direct-IP connection. " +
                "Join through the server browser, a Steam invite or a lobby code.");

            ServerPort = config.Bind("Network",
                "ServerPort",
                7777,
                "Legacy setting that no connection logic uses: multiplayer uses Steam networking, " +
                "and local-network discovery uses its own fixed port.");

            MaxPlayers = config.Bind("Network",
                "MaxPlayers",
                4,
                "Maximum lobby size (2-4). Three and four player gameplay is experimental.");
            MaxPlayers.Value = Math.Max(2, Math.Min(4, MaxPlayers.Value));

            HostedSessionVisibility = config.Bind("Network",
                "HostedSessionVisibility",
                SessionVisibility.Friends,
                "Hosted session visibility: Public (visible to everyone), Friends (visible to Steam friends), or Private (invite only)");

            FavoriteServerHostIds = config.Bind("Network",
                "FavoriteServerHostIds",
                "",
                "Comma-separated Steam host IDs saved from the server browser Favorites action.");

            FavoriteServerNames = config.Bind("Network",
                "FavoriteServerNames",
                "",
                "Semicolon-separated favorite server display names keyed by Steam host ID.");

            NetworkTickRate = config.Bind("Network",
                "NetworkTickRate",
                30,
                "Network update rate in Hz (10-60, default 30)");

            EnableLiveWGOStateSync = config.Bind("Performance",
                "EnableLiveWGOStateSyncOptimized",
                true,
                "Enable live full-world WGO state reconciliation after the initial save transfer. Disable if it causes performance issues while this sync path is optimized.");

            EnablePlayerVisualSync = config.Bind("Network",
                "EnablePlayerVisualSync",
                true,
                "Enable high-frequency player sprite/child-transform visual deltas for tools, carried items, and animation presentation.");

            EnableNpcVisualSync = config.Bind("Network",
                "EnableNpcVisualSync",
                true,
                "Enable host-driven NPC position and sprite visual sync. Disable if it fights local NPC AI/pathing on clients.");

            EnableLiveWGOTransformSync = config.Bind("Network",
                "EnableLiveWGOTransformSync",
                true,
                "Enable live transform smoothing for non-player physics-backed world objects between full WGO snapshots.");

            EnableHostAuthorityInteractions = config.Bind("Network",
                "EnableHostAuthorityInteractions",
                true,
                "Relay high-risk world interactions to the host instead of letting clients mutate those objects locally first.");

            HostAuthorityObjectIds = config.Bind("Network",
                "HostAuthorityObjectIds",
                "graved_skull",
                "Comma-separated WorldGameObject obj_id values that should be host-authoritative.");
            CombatSync.StrictDropAttribution = config.Bind("Network", "StrictDropAttribution", false, "Local to your game and not compared when joining. When a world drop your game made cannot be tied to the operation that produced it: Off (default) still shows it to the other players, and counts and logs the case (a few lines, then rarely); On keeps it from them, shows you a short notice, and you can still pick it up yourself. Turn it on to test drop attribution.");

            EnableJoinerProfilePersistence = config.Bind("Network",
                "EnableJoinerProfilePersistence",
                true,
                "Preserve a joiner's personal inventory and loadout after loading the host's save. Shared campaign progression remains host-authoritative.");

            StrictJoinChecks = config.Bind("Network",
                "StrictJoinChecks",
                true,
                "Fail a join that cannot finish loading the shared world. On (default): the host asks a joining player to leave, with a message, when a required starting-data lane still does not apply after its resends, and a joining player whose own wait for that data runs out leaves the same way; the player can rejoin. Off: such failures are only logged and the player plays on. Either way the joining player waits on the loading overlay until its data is applied, or for at most two minutes, and nothing can target or hurt that player meanwhile. Each player's setting governs only their own side, so it is not compared when joining.");

            KeepCheckpointRevisions = config.Bind("Saves",
                "KeepCheckpointRevisions",
                5,
                new ConfigDescription(
                    "Host only: how many of the newest campaign checkpoints the game keeps when it " +
                    "tidies old ones automatically (after a save, and once when the game starts). " +
                    "Older checkpoints are deleted, except any that a player has not yet confirmed " +
                    "moving past, that a fork or an interrupted save still needs, or that the " +
                    "campaign's start depends on. The newest checkpoint always carries every " +
                    "character, including players who are away. The smallest allowed value is 2 " +
                    "(the latest save and the one before it) and the largest is 4096; a value " +
                    "outside that range (0, 1, a negative number, or above 4096) is refused and " +
                    "5 is used instead. Local to the host and not compared when players join; " +
                    "the default is 5."));

            EnableLegacyConversion = config.Bind("Saves",
                "EnableLegacyConversion",
                false,
                "Host only: when starting an eligible original co-op save from before mod " +
                "version 1.3.0 in a lobby, asks you to confirm it is your own save. If you " +
                "confirm, the source is converted privately while the lobby stays Ready; " +
                "only its verified managed campaign is then started. Declining leaves the " +
                "save and lobby unchanged. Off (default): older co-op saves start as before. " +
                "Local to the host and not compared when players join.");
            Multiplayer.Persistence.LegacyConversionSwitch.BindSetting(() => EnableLegacyConversion.Value);

            EnableTypedHostSave = config.Bind("Network",
                "EnableTypedHostSave",
                true,
                "Host only: while you are the only player admitted, a plain save of a campaign " +
                "(manual overwrite, sleep autosave) is saved as the campaign's own checkpoint " +
                "and refreshes the campaign's save slot. If that cannot be done the save is " +
                "written to a separate co-op save instead, and you are told. Turn this off to " +
                "always use the separate co-op save. While another player is admitted the " +
                "separate co-op save is always used. This setting is local to the host and is " +
                "not compared when players join.");

            EnableMultiplayerTypedSave = config.Bind("Network",
                "EnableMultiplayerTypedSave",
                true,
                "While other players are admitted, a save asked for by the host or by any admitted " +
                "player is saved as the campaign's own checkpoint: for a moment everyone freezes " +
                "with the saving icon, each player sends its own character to the host, and the " +
                "host saves them together. If a player does not answer in time the save is " +
                "cancelled, everyone is released and the host is told who did not answer. The HOST's " +
                "setting decides: turn it off on the host to keep the older behaviour (the host's " +
                "save goes to a separate co-op save, and another player who asks for a save is " +
                "told that saving with other players is turned off on the host). A player always " +
                "answers the host's ask and may always ask for a save, whatever this setting is " +
                "on that player's machine. It is not compared when joining.");

            EnableNetworkDebugOverlay = config.Bind("Debug",
                "EnableNetworkDebugOverlay",
                true,
                "Allow the F4 network diagnostics overlay. The window starts hidden; press F4 to show or hide it. Disable this setting to turn F4 off entirely.");

            EnableSaveDiagnostics = config.Bind("Debug",
                "EnableSaveDiagnostics",
                false,
                "Enable verbose save/load diagnostic logging. This is intended for debugging only and is off by default.");

            EnableHostCheckpoint = config.Bind("Debug",
                "EnableHostCheckpoint",
                false,
                "TESTING ONLY, host only: turns on the /checkpoint chat command, which saves one " +
                "campaign checkpoint of a solo host (no other player admitted) and refreshes the " +
                "campaign's save slot. It refuses while another player is admitted. While a " +
                "checkpoint runs or is unfinished, manual saves and autosaves are refused. This " +
                "setting is local to the host and is not compared when players join. Leave it off " +
                "for normal play; test on a throwaway copy of a save and reopen it to check.");

            EnablePerformanceProfiling = config.Bind("Debug",
                "EnablePerformanceProfiling",
                true,
                "Enable five-second internal frame and subsystem timing reports. Disable after diagnostic testing for normal play.");

            TestFixtureId = config.Bind("Debug",
                "TestFixtureId",
                "manual",
                "Testing label written to every multiplayer session log. Use the installed fixture ID, or leave as 'manual' for ordinary play.");

            ReliableChannelChaosDropRate = config.Bind("Debug",
                "ReliableChannelChaosDropRate",
                0f,
                "TESTING ONLY: fraction (0.0-0.95) of outgoing RNET datagrams to drop. " +
                "Higher values make delivery progressively slower. Leave at 0 for normal play.");
            float ClampDropRate(float value) => value < 0f ? 0f : (value > 0.95f ? 0.95f : value);
            Network.ReliableTransport.ChaosDropRate = ClampDropRate(ReliableChannelChaosDropRate.Value);
            ReliableChannelChaosDropRate.SettingChanged += (sender, args) =>
                Network.ReliableTransport.ChaosDropRate = ClampDropRate(ReliableChannelChaosDropRate.Value);

            ForceNativeReliableRoute = config.Bind("Debug",
                "ForceNativeReliableRoute",
                false,
                "TESTING ONLY: send every reliable message over Steam's plain reliable " +
                "connection (the fallback route) instead of the mod's own reliable channel, so " +
                "that route can be measured. It only takes effect while EVERY player in the lobby " +
                "has it on (each advertises it); if anyone has it off, nothing changes for anyone. " +
                "A lobby reads it when it is hosted or joined, so change it before that. It is " +
                "not compared when joining. Leave it off for normal play.");
            Network.ReliableTransport.ForceNativeRoute = ForceNativeReliableRoute.Value;
            ForceNativeReliableRoute.SettingChanged += (sender, args) =>
                Network.ReliableTransport.ForceNativeRoute = ForceNativeReliableRoute.Value;

            const string faultProfileHelp =
                " Keys: loss, dup, reorder, corrupt and fail are rates from 0 to 0.95 (four " +
                "decimals at most), delay is milliseconds or a min-max range up to 5000, bw is " +
                "bytes per second, for example loss=0.1,delay=20-250. Empty injects nothing. " +
                "Faults apply only to traffic to lobby members during a session, and native " +
                "reliable sends are only refused or delayed, in order. Every player must use the " +
                "same fault settings: they are compared when joining. Use a throwaway campaign " +
                "and profile: corrupted data can reach saves.";
            NetworkFaultUnreliable = config.Bind("Debug",
                "NetworkFaultUnreliable",
                "",
                "TESTING ONLY: faults injected into outgoing native unreliable datagrams " +
                "(movement, presentation, time)." + faultProfileHelp);
            NetworkFaultReliable = config.Bind("Debug",
                "NetworkFaultReliable",
                "",
                "TESTING ONLY: faults injected into outgoing reliable control and gameplay " +
                "traffic, including RNET datagrams and acknowledgements." + faultProfileHelp);
            NetworkFaultBulk = config.Bind("Debug",
                "NetworkFaultBulk",
                "",
                "TESTING ONLY: faults injected into outgoing save transfers and baseline " +
                "snapshots." + faultProfileHelp);
            NetworkFaultSeed = config.Bind("Debug",
                "NetworkFaultSeed",
                0,
                "TESTING ONLY: seed for the fault injection above, so a run can be repeated. " +
                "Every player must use the same seed.");

            EnableLocalMotionSmoothing = config.Bind("Performance",
                "EnableLocalMotionSmoothing",
                true,
                "Experimental: use Rigidbody2D Interpolate for the local player instead of the game's Extrapolate setting to reduce microstutter from physics/camera frame pacing.");

            OverrideFramePacing = config.Bind("Performance",
                "OverrideFramePacing",
                false,
                "Use the mod's FPS limit instead of the game's default frame pacing. This is controlled by the FPS limit row in Options.");

            TargetFrameRate = config.Bind("Performance",
                "TargetFrameRate",
                60,
                "FPS cap selected in the game's Options menu when OverrideFramePacing is enabled.");

            // ===== Local Co-op Settings =====
            EnableLocalCoop = config.Bind("LocalCoop",
                "EnableLocalCoop",
                false,
                "Enable local co-op (second player joins on same PC)");

            LocalCoopCameraMode = config.Bind("LocalCoop",
                "CameraMode",
                CameraMode.Shared,
                "Camera mode: Shared (single camera follows both players - WORKING) or SplitScreen (not implemented yet)");

            // ===== Dialogue to Chat Settings =====
            EnableDialogueToChat = config.Bind("DialogueToChat",
                "EnableDialogueToChat",
                true,
                "Enable capturing and broadcasting dialogue to multiplayer chat");

            ShowNPCDialogue = config.Bind("DialogueToChat",
                "ShowNPCDialogue",
                true,
                "Show NPC dialogue in chat");

            ShowPlayerChoices = config.Bind("DialogueToChat",
                "ShowPlayerChoices",
                true,
                "Show player dialogue choices in chat");

            // ===== Chat Settings =====
            InGameChatMode = config.Bind("Chat",
                "InGameChatMode",
                ChatMode.Overlay,
                "Chat mode: Overlay (always visible in-game, press Enter to type) or Button (chat button in multiplayer menu)");

            ShowChatBubbles = config.Bind("Chat",
                "ShowChatBubbles",
                true,
                "Show chat messages as speech bubbles above players' heads");

            ChatBubbleDuration = config.Bind("Chat",
                "ChatBubbleDuration",
                5f,
                "How long chat bubbles stay visible (in seconds)");

            // ===== DLC Settings =====
            EnableDLCStories = config.Bind("DLC",
                "EnableDLCStories",
                true,
                "Enable Stranger Sins DLC sync (tavern visitors, idle points). Requires the DLC to be installed. Disable if the host or client doesn't have this DLC.");

            EnableDLCRefugees = config.Bind("DLC",
                "EnableDLCRefugees",
                true,
                "Enable Game of Crone DLC sync (refugee camp state). Requires the DLC to be installed. Disable if the host or client doesn't have this DLC.");

            EnableCheats = config.Bind("Cheats",
                "EnableCheats",
                false,
                "Enable debug commands (/give, /spawn, /time, /tp, /weather, /test) for all players in multiplayer.");

            EnableDLCSouls = config.Bind("DLC",
                "EnableDLCSouls",
                true,
                "Enable Better Save Soul DLC sync (soul zone WGOs handled by WGOStateSync). Requires the DLC to be installed. Disable if the host or client doesn't have this DLC.");

            // ===== Player Cosmetics =====
            Instance = new ModConfig();

            Instance.PlayerPantsColor = config.Bind("Cosmetics",
                "PantsColor",
                0,
                "Pants color index (0-7)");

            Instance.PlayerShirtColor = config.Bind("Cosmetics",
                "ShirtColor",
                0,
                "Shirt color index (0-7)");

            Instance.PlayerHairColor = config.Bind("Cosmetics",
                "HairColor",
                0,
                "Hair color index (0-7)");

            Instance.PlayerSkinTone = config.Bind("Cosmetics",
                "SkinTone",
                0,
                "Skin tone index (0-5)");

            Instance.PlayerEyeColor = config.Bind("Cosmetics",
                "EyeColor",
                0,
                "Eye color index (0-7)");

            Instance.PlayerPantsTone = config.Bind("Cosmetics",
                "PantsTone",
                PlayerCosmetics.DEFAULT_TONE,
                "Pants saturation/brightness index (0-7)");

            Instance.PlayerShirtTone = config.Bind("Cosmetics",
                "ShirtTone",
                PlayerCosmetics.DEFAULT_TONE,
                "Shirt saturation/brightness index (0-7)");

            Instance.PlayerHairTone = config.Bind("Cosmetics",
                "HairTone",
                PlayerCosmetics.DEFAULT_TONE,
                "Hair saturation/brightness index (0-7)");

            Instance.PlayerSkinShade = config.Bind("Cosmetics",
                "SkinShade",
                PlayerCosmetics.DEFAULT_TONE,
                "Skin saturation/brightness index (0-7)");

            Instance.PlayerEyeTone = config.Bind("Cosmetics",
                "EyeTone",
                PlayerCosmetics.DEFAULT_TONE,
                "Eye saturation/brightness index (0-7)");

            Instance.PlayerRecentCosmeticColors = config.Bind("Cosmetics",
                "RecentColors",
                "",
                "Recently applied hue/tone selections per wardrobe category");

            Instance.PlayerCosmeticPresets = config.Bind("Cosmetics",
                "SavedPresets",
                "",
                "Recently applied complete wardrobe appearances");
        }
    }
}
