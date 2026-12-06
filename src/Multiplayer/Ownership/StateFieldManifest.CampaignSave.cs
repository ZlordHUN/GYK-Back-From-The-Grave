using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The campaign save root as this mod touches it. Every GameSave member the
    /// mod reads or writes at a boundary is classified here; the members it
    /// never touches are declared ignored with a reason so a game update that
    /// adds a member fails the coverage audit instead of silently acquiring no
    /// owner.
    /// </summary>
    public static partial class StateFieldManifest
    {
        private const string TechSnapshotFile =
            "Multiplayer/Progression/TechSnapshotState.cs";

        private const string GameSaveReferenceFile =
            "Graveyard Keeper Decompiled/Assembly-CSharp/GameSave.cs";

        private static PayloadDefinition[] CreateCampaignSavePayload()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = CampaignSavePayloadId,
                    PrimaryFile = TechSnapshotFile,
                    CaptureSiteToken = "TryCapture(",
                    MemberTypeName = "GameSave",
                    RequiresMemberCoverage = false,
                    RequiresScopedChildSplit = false,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.SharedCampaign,
                        StateFieldLane.CharacterRecord
                    },
                    ItemContext = ItemOwnershipContext.Unspecified,
                    IgnoredMembers = CreateCampaignSaveIgnoredMembers(),
                    BuildRules = BuildCampaignSaveRules
                }
            };
        }

        private static StateFieldRule[] BuildCampaignSaveRules()
        {
            return Rules(
                // Campaign progression lists replaced atomically from an
                // authoritative checkpoint or an ordered shared operation.
                SaveMutation("unlocked_techs"),
                SaveMutation("unlocked_crafts"),
                SaveMutation("locked_crafts"),
                SaveMutation("unlocked_works"),
                SaveMutation("unlocked_phrases"),
                SaveMutation("unlocked_perks"),
                SaveMutation("black_list_of_phrases"),
                SaveMutation("completed_one_time_crafts"),
                // Shared campaign progression: the host carries it in the
                // technology snapshot (frame version 4) and members install it
                // only from the host.
                SaveMutation("has_global_craft_control", "public bool has_global_craft_control;"),
                SaveMutation("revealed_techs"),
                SaveMutation("visible_techs"),
                SaveMutation("unlocked_tech_branches", "public List<int> unlocked_tech_branches"),

                // The shared worker registry is replaced whole.
                SaveMutationIn(
                    "Multiplayer/World/WorkerSync.cs",
                    "workers",
                    "save.workers =",
                    "public SavedWorkersList workers"),

                SaveRow(SavedWorldPatchFile, "drops", StateOwnershipKind.Campaign,
                    StateFieldDisposition.InstallAuthoritative, "CaptureDrops_Prefix(",
                    "RestoreDrops_Prefix(", "public List<GameSave.SavedDropItem> drops"),
                SaveRow(SavedWorldPatchFile, "gd_points", StateOwnershipKind.Campaign,
                    StateFieldDisposition.InstallAuthoritative, "PrepareForSave_Prefix(",
                    "InstallGDPoint(", "public List<GameSave.SavedGDPoint> gd_points"),

                // Known-zone discovery is an append-only shared record.
                SaveMutationIn(
                    "Multiplayer/World/ZoneNavSync.Events.cs",
                    "known_world_zones",
                    "save.known_world_zones.Add("),

                // Fish discoveries are shared campaign records: every player's new
                // species is added to the host's lists and spread to the others.
                SaveMutationIn(
                    "Multiplayer/Gameplay/FishingSync.cs",
                    "known_fishes",
                    "save.known_fishes.Add("),
                SaveMutationIn(
                    "Multiplayer/Gameplay/FishingSync.cs",
                    "known_fishes_clear",
                    "save.known_fishes_clear.Add("),

                // The shared clock: captured where the day is read, installed by
                // the local clock catch-up target.
                Rule(
                    "day",
                    StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign,
                    serialized: true,
                    StateFieldDisposition.InstallAuthoritative,
                    StateFieldAnchor.CampaignSaveField,
                    "day",
                    "save.day",
                    "public int day",
                    "save.day =",
                    "Multiplayer/Environment/GameTimeSync.Clock.cs",
                    GameSaveReferenceFile,
                    "Multiplayer/Environment/NativeClockCatchUpTarget.cs"),

                // Steam-ID character state written back into the save only after
                // the admitted character's record has been installed.
                SaveCharacter("max_hp", "max_hp"),
                SaveCharacter("max_energy", "max_energy"),
                SaveCharacter("max_sanity", "max_sanity"),
                SaveCharacter("equipped_items", "equipped_items"),
                SaveCharacter("buffs", "buffs"),
                Rule(
                    "player_position",
                    StateOwnershipKind.Character,
                    StateFieldLane.CharacterRecord,
                    serialized: true,
                    StateFieldDisposition.InstallAdmittedOwner,
                    StateFieldAnchor.PlayerRootField,
                    "position",
                    "save.player_position",
                    "public Vector3 player_position",
                    "save.player_position =",
                    "Multiplayer/Players/MultiplayerSavePositions.cs",
                    GameSaveReferenceFile,
                    "Multiplayer/Players/JoinerProfileManager.ReceivedCharacterProfile.cs"),

                // Read-only sources: the authority reads them to build a shared
                // checkpoint or a readiness decision and never installs a peer
                // value into its own save.
                SaveReadOnly(
                    "Network/Session/OnlineCoopManager.StateReadiness.cs",
                    "quests"),
                SaveReadOnly(
                    "Network/Session/OnlineCoopManager.StateReadiness.cs",
                    "map"),
                SaveReadOnly(
                    "Network/Session/OnlineCoopManager.StateReadiness.cs",
                    "game_logics"),
                SaveReadOnly(
                    "Multiplayer/Gameplay/PlayerDeathTransition.cs",
                    "dungeons"),
                SaveReadOnly(
                    "Multiplayer/Progression/DLCSync.Sending.cs",
                    "players_tavern_engine"),
                SaveReadOnly(
                    "Multiplayer/Progression/DLCSync.Sending.cs",
                    "refugees_camp_data"),
                SaveReadOnly(
                    "Multiplayer/Players/PlayerIdentificationColorSync.cs",
                    "dungeon_seed"),
                SaveReadOnly(
                    "Patches/Online/World/NpcInteractionSyncPatches.cs",
                    "known_npcs"),
                SaveReadOnly(
                    ProfileCaptureFile,
                    "game_version"),

                // The last bait chosen at each reservoir stays each player's own
                // (slice S13e): no frame carries it, so the host's checkpoint
                // reads the lists and no peer value is installed into them.
                SaveReadOnly(
                    "Multiplayer/Ownership/NativeFullSaveGraphBoundary.cs",
                    "last_bait_reservoirs"),
                SaveReadOnly(
                    "Multiplayer/Ownership/NativeFullSaveGraphBoundary.cs",
                    "last_bait_baits"));
        }

        private static StateFieldRule SaveMutation(
            string fieldName,
            string codecToken = null)
        {
            return SaveMutationIn(
                TechSnapshotFile,
                fieldName,
                "save." + fieldName + " =",
                codecToken);
        }

        private static StateFieldRule SaveMutationIn(
            string file,
            string fieldName,
            string installToken,
            string codecToken = null)
        {
            return SaveRow(
                file,
                fieldName,
                StateOwnershipKind.Campaign,
                StateFieldDisposition.InstallAuthoritative,
                "save." + fieldName,
                installToken,
                codecToken ?? "public List<string> " + fieldName);
        }

        /// <summary>
        /// A Steam-ID character field written back into the save. Every one of
        /// these is corroborated by the player-root policy, so a save field
        /// cannot claim character ownership the root vocabulary denies it.
        /// </summary>
        private static StateFieldRule SaveCharacter(
            string fieldName,
            string rootAnchor)
        {
            bool buffs = string.Equals(fieldName, "buffs", StringComparison.Ordinal);
            string installFile = buffs
                ? "Multiplayer/Players/PersonalBuffState.cs"
                : "Multiplayer/Players/JoinerProfileManager.ReceivedCharacterProfile.cs";
            return Rule(
                fieldName,
                StateOwnershipKind.Character,
                StateFieldLane.CharacterRecord,
                serialized: true,
                StateFieldDisposition.InstallAdmittedOwner,
                StateFieldAnchor.PlayerRootField,
                rootAnchor,
                "save." + fieldName,
                "public " + (fieldName == "equipped_items"
                    ? "string[]"
                    : fieldName == "buffs"
                        ? "List<PlayerBuff>"
                        : "int") +
                " " + fieldName,
                buffs ? "save.buffs = newBuffs;" : "save." + fieldName + " =",
                ProfileCaptureFile,
                GameSaveReferenceFile,
                installFile);
        }

        private static StateFieldRule SaveReadOnly(
            string file,
            string fieldName)
        {
            return SaveRow(
                file,
                fieldName,
                StateOwnershipKind.Campaign,
                StateFieldDisposition.ReadOnlySource,
                "save." + fieldName,
                string.Empty,
                "public " + (fieldName == "quests"
                    ? "QuestSystem"
                    : fieldName == "map"
                        ? "SerializableGameMap"
                        : fieldName == "game_logics"
                            ? "GameLogics"
                            : fieldName == "dungeons"
                                ? "SavedDungeonsList"
                                : fieldName == "players_tavern_engine"
                                    ? "PlayersTavernEngine"
                                    : fieldName == "refugees_camp_data"
                                        ? "RefugeeCampData"
                                        : fieldName == "dungeon_seed"
                                            ? "int"
                                            : fieldName == "known_npcs"
                                                ? "KnownNPCList"
                                                : fieldName == "last_bait_reservoirs" ||
                                                  fieldName == "last_bait_baits"
                                                    ? "List<string>"
                                                    : "float") +
                " " + fieldName);
        }

        /// <summary>
        /// One save-root row. The codec site is the game's own save declaration,
        /// so a renamed or removed member is a manifest failure even though the
        /// mod never encodes the save itself.
        /// </summary>
        private static StateFieldRule SaveRow(
            string modFile,
            string fieldName,
            StateOwnershipKind ownership,
            StateFieldDisposition disposition,
            string captureToken,
            string installToken,
            string codecToken)
        {
            return Rule(
                fieldName,
                ownership,
                ownership == StateOwnershipKind.Character
                    ? StateFieldLane.CharacterRecord
                    : StateFieldLane.SharedCampaign,
                serialized: true,
                disposition,
                StateFieldAnchor.CampaignSaveField,
                fieldName,
                captureToken,
                codecToken,
                installToken,
                modFile,
                GameSaveReferenceFile,
                modFile);
        }

        /// <summary>
        /// The GameSave members this mod never reads or writes. Each reason
        /// states why ignoring the member cannot lose or misapply state.
        /// </summary>
        private static StateFieldIgnoredMember[] CreateCampaignSaveIgnoredMembers()
        {
            return new[]
            {
                new StateFieldIgnoredMember(
                    "_environment_engine_data",
                    "environment state is replicated by the weather stream"),
                new StateFieldIgnoredMember(
                    "_environment_preset",
                    "environment preset is owned by the weather stream"),
                new StateFieldIgnoredMember(
                    "_serialized_time_of_day",
                    "time of day is owned by the clock stream"),
                new StateFieldIgnoredMember(
                    "_stored_environment_preset",
                    "stored preset is owned by the weather stream"),
                new StateFieldIgnoredMember(
                    "_inventory",
                    "the player bag travels in the character record"),
                new StateFieldIgnoredMember(
                    "achievements",
                    "achievements are local profile state"),
                new StateFieldIgnoredMember(
                    "crafts",
                    "craft containers are replicated by the craft snapshots"),
                new StateFieldIgnoredMember(
                    "max_version",
                    "save format ceiling is local compatibility state"),
                new StateFieldIgnoredMember(
                    "obj_crafts",
                    "object craft containers are replicated by craft snapshots"),
                new StateFieldIgnoredMember(
                    "unique_id_iterator",
                    "the identity allocator is owned by the worker registry")
            };
        }
    }
}
