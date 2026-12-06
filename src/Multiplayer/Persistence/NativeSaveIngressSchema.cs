using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Fixed literal native schema metadata. Reflection checks this table and never expands it.</summary>
    internal static class NativeSaveIngressSchema
    {
        [Flags]
        internal enum FieldFlags
        {
            None = 0, Public = 1, Private = 2, Protected = 4, Internal = 8, Static = 16,
            ReadOnly = 32, NonSerialized = 64, UnitySerializeField = 128, SmartSerialize = 256,
            SmartDontSerialize = 512, BinaryIncluded = 1024, UnityJsonIncluded = 2048,
            UnityObjectOmitted = 4096, BinaryNullOnly = 8192
        }

        internal sealed class TypeContract
        {
            internal string Name;
            internal string Kind;
            internal string BaseOrUnderlying;
            internal readonly Dictionary<string, FieldContract> Fields =
                new Dictionary<string, FieldContract>(StringComparer.Ordinal);
            internal readonly Dictionary<string, long> EnumValues =
                new Dictionary<string, long>(StringComparer.Ordinal);
        }

        internal sealed class FieldContract
        {
            internal string Owner;
            internal string Name;
            internal string ClrTypeName;
            internal int Hash;
            internal FieldFlags Flags;
        }

        private const string LiteralSchema = @"
T|AchievementsSystem|class|System.Object
T|BalanceBaseObject|class|System.Object
T|BaseCharacterIdle.IdleState|enum|System.Int32
T|BaseCharacterIdle.SerializableCharacterIdle|class|System.Object
T|CraftComponent.CraftQueueItem|class|System.Object
T|CraftDefinition|class|BalanceBaseObject
T|CraftDefinition.CraftSubType|enum|System.Int32
T|CraftDefinition.CraftType|enum|System.Int32
T|CraftDefinition.EnqueueType|enum|System.Int32
T|CraftDefinition.MultiqualityCraftResult|class|System.Object
T|CraftsInventory|class|System.Object
T|DLCRefugees.Refugee|class|System.Object
T|DLCRefugees.RefugeeCampData|class|System.Object
T|DLCRefugees.RefugeeCampMusic|enum|System.Int32
T|DLCRefugees.RefugeeCampMusicAlarich|enum|System.Int32
T|DLCRefugees.RefugeeInfo|class|System.Object
T|DungeonGenerator.IntVector2|class|System.Object
T|DungeonGenerator.SavedDungeon|class|System.Object
T|DungeonGenerator.SavedDungeonObject|class|System.Object
T|DungeonGenerator.SavedDungeonObject.SavedDungeonObjectType|enum|System.Int32
T|EnvironmentEngine.EnvironmentEngineData|class|System.Object
T|EnvironmentEngine.State|enum|System.Int32
T|ForcedWeatherState|class|WeatherStateBase
T|GameLogics|class|System.Object
T|GameRes|class|System.Object
T|GameSave|class|System.Object
T|GameSave.SavedDropItem|struct|System.ValueType
T|GameSave.SavedGDPoint|class|System.Object
T|Item|class|System.Object
T|ItemDefinition.EquipmentType|enum|System.Int32
T|ItemDefinition.ItemType|enum|System.Int32
T|KnownNPC|class|System.Object
T|KnownNPC.TaskState|class|System.Object
T|KnownNPC.TaskState.State|enum|System.Int32
T|KnownNPCList|class|System.Object
T|LUTAtom|class|System.Object
T|LogicData|class|System.Object
T|MobSpawner.SerializableSpawner|struct|System.ValueType
T|MovementComponent.MovementState|enum|System.Int32
T|ObjectCraftDefinition|class|CraftDefinition
T|ObjectCraftDefinition.BuildType|enum|System.Int32
T|PlayerBuff|class|System.Object
T|PlayersTavernEngine|class|System.Object
T|PlayersTavernEngine.GDPointLock|class|System.Object
T|PorterStation.PorterState|enum|System.Int32
T|QuestDefinition|class|BalanceBaseObject
T|QuestState|class|System.Object
T|QuestState.State|enum|System.Int32
T|QuestSystem|class|System.Object
T|SavedDungeonsList|class|System.Object
T|SavedWorkersList|class|System.Object
T|SerializableGameMap|class|System.Object
T|SerializableWGO|struct|System.ValueType
T|SerializableWGO.SerializableChunk|struct|System.ValueType
T|SerializableWGO.SerializableCraft|struct|System.ValueType
T|SerializableWGO.SerializebleMovementComponent|struct|System.ValueType
T|SerializableWGO.SerializeblePorterStation|struct|System.ValueType
T|SerializedTechPointDrop|class|System.Object
T|SmartExpression|class|System.Object
T|SmartWeatherState.SerializedWeatherState|struct|System.ValueType
T|SmartWeatherState.WeatherType|enum|System.Int32
T|SwitchableWeatherState|class|WeatherStateBase
T|TechPointsSpawner.Type|enum|System.Int32
T|TimeOfDay.SerializedTimeOfDay|class|System.Object
T|ToolActions|class|System.Object
T|WeatherStateBase|class|System.Object
T|Worker|class|System.Object
T|WorldGameObject.SerializableEvents|class|System.Object
F|AchievementsSystem|_completed|System.Collections.Generic.List<System.String>|296048728|3202
F|AchievementsSystem|_completed_fully|System.Collections.Generic.List<System.String>|698389079|3202
F|AchievementsSystem|_completed_n|System.Collections.Generic.List<System.Int32>|37076951|3202
F|BalanceBaseObject|id|System.String|287061489|3073
F|BaseCharacterIdle.SerializableCharacterIdle|delay|System.Single|-374486311|3073
F|BaseCharacterIdle.SerializableCharacterIdle|has_spawner|System.Boolean|735102125|3073
F|BaseCharacterIdle.SerializableCharacterIdle|spawner_coords|UnityEngine.Vector2|950545937|3073
F|BaseCharacterIdle.SerializableCharacterIdle|start_pos|UnityEngine.Vector2|-249718945|3073
F|BaseCharacterIdle.SerializableCharacterIdle|state|BaseCharacterIdle.IdleState|1695925803|3073
F|CraftComponent.CraftQueueItem|_craft|CraftDefinition|445328589|2
F|CraftComponent.CraftQueueItem|id|System.String|287061489|3073
F|CraftComponent.CraftQueueItem|infinite|System.Boolean|-1482855914|3073
F|CraftComponent.CraftQueueItem|is_gratitude_points_craft|System.Boolean|132612489|3073
F|CraftComponent.CraftQueueItem|n|System.Int32|372029380|3073
F|CraftDefinition|DONT_REALLY_CRAFT_OUTPUT|System.Int32|-2110025044|17
F|CraftDefinition|_cached_name|System.String|-1184035973|66
F|CraftDefinition|alchemy_goos|System.String[]|-462693634|17
F|CraftDefinition|ach_key|System.String|2003135338|3073
F|CraftDefinition|buff|System.String|937055119|3073
F|CraftDefinition|can_craft_always|System.Boolean|-1464855849|3073
F|CraftDefinition|change_wgo|System.String|1224265134|3073
F|CraftDefinition|condition|SmartExpression|-1358969777|3073
F|CraftDefinition|craft_after_finish|System.String|-155167471|3073
F|CraftDefinition|craft_in|System.Collections.Generic.List<System.String>|968958586|3073
F|CraftDefinition|craft_time|SmartExpression|-656656268|3073
F|CraftDefinition|craft_time_is_zero|System.Boolean|-982260252|3073
F|CraftDefinition|craft_type|CraftDefinition.CraftType|1601943761|3073
F|CraftDefinition|custom_name|System.String|-1618949133|3073
F|CraftDefinition|difficulty|System.Single|-1045947909|3073
F|CraftDefinition|disable_multi_craft|System.Boolean|-994640305|3073
F|CraftDefinition|dont_close_window_on_craft|System.Boolean|-1146214164|3073
F|CraftDefinition|dont_show_in_hint|System.Boolean|1313174285|3073
F|CraftDefinition|dur_needs_item|System.Single|-313359857|3073
F|CraftDefinition|dur_needs_item_index|System.Int32|-1909560348|3073
F|CraftDefinition|dur_parameter|System.Single|1735455877|3073
F|CraftDefinition|end_event|System.String|-892767284|3073
F|CraftDefinition|end_script|System.String|-2046351961|3073
F|CraftDefinition|energy|SmartExpression|97231906|3073
F|CraftDefinition|enqueue_type|CraftDefinition.EnqueueType|-1904815395|3073
F|CraftDefinition|flag|System.Int32|1232676424|3073
F|CraftDefinition|force_multi_craft|System.Boolean|904734134|3073
F|CraftDefinition|game_res_to_mirror_max|System.Single|-960522210|3073
F|CraftDefinition|game_res_to_mirror_name|System.String|523756563|3073
F|CraftDefinition|gratitude_points_craft_cost|SmartExpression|379716400|3073
F|CraftDefinition|hidden|System.Boolean|2025689578|3073
F|CraftDefinition|hide_quality_icon|System.Boolean|153332852|3073
F|CraftDefinition|icon|System.String|446310571|3073
F|CraftDefinition|is_auto|System.Boolean|988978680|3073
F|CraftDefinition|is_item_crating_craft|System.Boolean|529818350|3073
F|CraftDefinition|item_needs|System.Collections.Generic.List<Item>|853942987|3073
F|CraftDefinition|item_needs_leave|System.Boolean|-230943945|3073
F|CraftDefinition|item_output|System.Collections.Generic.List<Item>|991968545|3073
F|CraftDefinition|itempars_add|GameRes|-581474105|3073
F|CraftDefinition|itempars_set|GameRes|-782987202|3073
F|CraftDefinition|k_faith|System.Single|1830966132|3073
F|CraftDefinition|k_money|System.Single|466392452|3073
F|CraftDefinition|linked_buffs|System.Collections.Generic.List<System.String>|1582122226|3073
F|CraftDefinition|linked_perks|System.Collections.Generic.List<System.String>|-996298195|3073
F|CraftDefinition|linked_sub_id|System.String|-1122812774|3073
F|CraftDefinition|needs|System.Collections.Generic.List<Item>|28813105|3073
F|CraftDefinition|needs_from_wgo|System.Collections.Generic.List<Item>|1267654776|3073
F|CraftDefinition|needs_quality|System.Single|88161035|3073
F|CraftDefinition|needs_unlock|System.Boolean|-169098340|3073
F|CraftDefinition|not_hide_gui|System.Boolean|-956527636|3073
F|CraftDefinition|one_time_craft|System.Boolean|1678456963|3073
F|CraftDefinition|out_items_expressions|System.Collections.Generic.List<SmartExpression>|1451675537|3073
F|CraftDefinition|output|System.Collections.Generic.List<Item>|1879432687|3073
F|CraftDefinition|output_res_wgo|GameRes|-1045269302|3073
F|CraftDefinition|output_set_res_wgo|GameRes|-1342544315|3073
F|CraftDefinition|output_to_wgo|System.Collections.Generic.List<Item>|-179993605|3073
F|CraftDefinition|output_to_wgo_on_start|System.Collections.Generic.List<Item>|-248740512|3073
F|CraftDefinition|puff_when_replaced|System.Boolean|460988373|3073
F|CraftDefinition|sanity|SmartExpression|718385552|3073
F|CraftDefinition|set_out_wgo_params_on_start|System.Boolean|-888456671|3073
F|CraftDefinition|set_when_cancelled|GameRes|-1884128447|3073
F|CraftDefinition|store_last_craft_slot|System.Int32|1411649598|3073
F|CraftDefinition|sub_type|CraftDefinition.CraftSubType|-1693018609|3073
F|CraftDefinition|tab_id|System.String|624007125|3073
F|CraftDefinition|tool_actions|ToolActions|713562032|3073
F|CraftDefinition|transfer_needs_to_wgo|System.Boolean|-1268932627|3073
F|CraftDefinition|use_variations|System.Boolean|-2115955292|3073
F|CraftDefinition|variation_index|System.Int32|-326128420|3073
F|CraftDefinition.MultiqualityCraftResult|qp_1|System.Single|-17324321|3073
F|CraftDefinition.MultiqualityCraftResult|qp_2|System.Single|385960206|3073
F|CraftDefinition.MultiqualityCraftResult|qp_3|System.Single|-1180123735|3073
F|CraftDefinition.MultiqualityCraftResult|value_difficulty|System.Single|3714243|3073
F|CraftDefinition.MultiqualityCraftResult|value_items|System.Single|1821745432|3073
F|CraftDefinition.MultiqualityCraftResult|value_perks|System.Single|100936971|3073
F|CraftsInventory|_craft_ids|System.Collections.Generic.List<System.String>|-992182014|3202
F|CraftsInventory|additional_crafts|System.Collections.Generic.List<ObjectCraftDefinition>|-1534530133|3073
F|CraftsInventory|craft_type|CraftDefinition.CraftType|1601943761|3073
F|CraftsInventory|is_building|System.Boolean|-1689153513|3073
F|DLCRefugees.Refugee|_home_gd_point_tag|System.String|-1138490096|3202
F|DLCRefugees.Refugee|_unique_id|System.Int64|1147072380|3202
F|DLCRefugees.Refugee|_world_game_object|WorldGameObject|-10793426|4162
F|DLCRefugees.RefugeeCampData|active_refugee_list|System.Collections.Generic.List<DLCRefugees.Refugee>|-150989827|3073
F|DLCRefugees.RefugeeCampData|camp_music|DLCRefugees.RefugeeCampMusic|1089302805|3073
F|DLCRefugees.RefugeeCampData|camp_music_alarich|DLCRefugees.RefugeeCampMusicAlarich|220263986|3073
F|DLCRefugees.RefugeeCampData|camp_was_started_at_once|System.Boolean|753420721|3073
F|DLCRefugees.RefugeeCampData|is_camp_living|System.Boolean|-899244650|3073
F|DLCRefugees.RefugeeCampData|refugee_already_spawned_list|System.Collections.Generic.List<DLCRefugees.RefugeeInfo>|1452149360|3073
F|DLCRefugees.RefugeeCampData|refugee_to_spawn_ordered_list|System.Collections.Generic.List<DLCRefugees.RefugeeInfo>|313142246|3073
F|DLCRefugees.RefugeeInfo|custom_tag|System.String|-2106114458|3073
F|DLCRefugees.RefugeeInfo|obj_id|System.String|1756147093|3073
F|DungeonGenerator.IntVector2|x|System.Int32|372029398|3201
F|DungeonGenerator.IntVector2|y|System.Int32|372029397|3201
F|DungeonGenerator.SavedDungeon|dungeon_preset_name|System.String|-1231494588|3201
F|DungeonGenerator.SavedDungeon|is_completed|System.Boolean|64889312|3201
F|DungeonGenerator.SavedDungeon|is_empty|System.Boolean|977597516|3201
F|DungeonGenerator.SavedDungeon|objects|System.Collections.Generic.List<DungeonGenerator.SavedDungeonObject>|-349241698|3201
F|DungeonGenerator.SavedDungeon|random_calls_count|System.Int32|333466745|3201
F|DungeonGenerator.SavedDungeon|seed|System.Int32|-158744921|3201
F|DungeonGenerator.SavedDungeonObject|_mob_is_alive|System.Boolean|-308972878|3202
F|DungeonGenerator.SavedDungeonObject|local_position|UnityEngine.Vector2|-125889017|3201
F|DungeonGenerator.SavedDungeonObject|name|System.String|-1966748341|3201
F|DungeonGenerator.SavedDungeonObject|type|DungeonGenerator.SavedDungeonObject.SavedDungeonObjectType|1421151742|3201
F|EnvironmentEngine.EnvironmentEngineData|forced_weather_line|System.Collections.Generic.List<ForcedWeatherState>|-338611781|3073
F|EnvironmentEngine.EnvironmentEngineData|local_weather_line|System.Collections.Generic.List<SwitchableWeatherState>|-1430146297|3073
F|EnvironmentEngine.EnvironmentEngineData|lut_controller|LUTController|-655637628|6657
F|EnvironmentEngine.EnvironmentEngineData|lut_line|System.Collections.Generic.List<LUTAtom>|342700654|3073
F|EnvironmentEngine.EnvironmentEngineData|nature_weather_line|System.Collections.Generic.List<SwitchableWeatherState>|708935863|3073
F|EnvironmentEngine.EnvironmentEngineData|prev_state|EnvironmentEngine.State|1947114845|3073
F|EnvironmentEngine.EnvironmentEngineData|serialized_states|System.Collections.Generic.List<SmartWeatherState.SerializedWeatherState>|1109736545|3073
F|EnvironmentEngine.EnvironmentEngineData|state|EnvironmentEngine.State|1695925803|3073
F|EnvironmentEngine.EnvironmentEngineData|stored_state|System.Nullable<EnvironmentEngine.State>|-49895725|1025
F|ForcedWeatherState|t_dec|System.Single|-1657453103|3073
F|ForcedWeatherState|t_flat|System.Single|1031888576|3073
F|GameLogics|_black_list|System.Collections.Generic.List<System.String>|-409529807|3202
F|GameLogics|_initialized|System.Boolean|-740373821|3202
F|GameLogics|_logics|System.Collections.Generic.List<LogicData>|-516369360|3202
F|GameRes|_durability|System.Single|-425770204|3202
F|GameRes|_hp|System.Single|1905884715|3202
F|GameRes|_money|System.Single|1593798603|3202
F|GameRes|_progress|System.Single|-1823983936|3202
F|GameRes|_res_type|System.Collections.Generic.List<System.String>|786093212|3202
F|GameRes|_res_v|System.Collections.Generic.List<System.Single>|-2102433766|3202
F|GameSave|_environment_engine_data|EnvironmentEngine.EnvironmentEngineData|2101092292|3202
F|GameSave|_environment_preset|System.String|-155304782|3202
F|GameSave|_inventory|Item|1387816353|3202
F|GameSave|_serialized_time_of_day|TimeOfDay.SerializedTimeOfDay|650530576|3202
F|GameSave|_stored_environment_preset|System.String|-1192919008|2
F|GameSave|achievements|AchievementsSystem|538051562|3073
F|GameSave|black_list_of_phrases|System.Collections.Generic.List<System.String>|-2127056499|3073
F|GameSave|buffs|System.Collections.Generic.List<PlayerBuff>|1124608864|3073
F|GameSave|completed_one_time_crafts|System.Collections.Generic.List<System.String>|-236966110|3073
F|GameSave|crafts|CraftsInventory|115705597|3073
F|GameSave|day|System.Int32|696029164|3073
F|GameSave|drops|System.Collections.Generic.List<GameSave.SavedDropItem>|-831214912|3073
F|GameSave|dungeon_seed|System.Int32|-1538453392|3073
F|GameSave|dungeons|SavedDungeonsList|517269755|3073
F|GameSave|equipped_items|System.String[]|661681556|3073
F|GameSave|game_logics|GameLogics|-749368942|3073
F|GameSave|game_version|System.Single|1115841171|3073
F|GameSave|gd_points|System.Collections.Generic.List<GameSave.SavedGDPoint>|-283587285|3073
F|GameSave|has_global_craft_control|System.Boolean|542929539|3073
F|GameSave|known_fishes|System.Collections.Generic.List<System.String>|464971092|3073
F|GameSave|known_fishes_clear|System.Collections.Generic.List<System.String>|1728115654|3073
F|GameSave|known_npcs|KnownNPCList|773086370|3073
F|GameSave|known_world_zones|System.Collections.Generic.List<System.String>|-1111683246|3073
F|GameSave|last_bait_baits|System.Collections.Generic.List<System.String>|-1022288963|3073
F|GameSave|last_bait_reservoirs|System.Collections.Generic.List<System.String>|-811864090|3073
F|GameSave|locked_crafts|System.Collections.Generic.List<System.String>|-981082442|3073
F|GameSave|map|SerializableGameMap|696029452|3073
F|GameSave|max_energy|System.Int32|73146125|3073
F|GameSave|max_hp|System.Int32|-632907985|3073
F|GameSave|max_sanity|System.Int32|1008857835|3073
F|GameSave|max_version|System.Single|622785853|3073
F|GameSave|obj_crafts|CraftsInventory|1558542769|3073
F|GameSave|player_position|UnityEngine.Vector3|-1684905487|3073
F|GameSave|players_tavern_engine|PlayersTavernEngine|1634826230|3073
F|GameSave|quests|QuestSystem|1375397461|3073
F|GameSave|refugees_camp_data|DLCRefugees.RefugeeCampData|1431277223|3073
F|GameSave|revealed_techs|System.Collections.Generic.List<System.String>|1300937796|3073
F|GameSave|unique_id_iterator|System.Int64|-373703902|3073
F|GameSave|unlocked_crafts|System.Collections.Generic.List<System.String>|-1971702989|3073
F|GameSave|unlocked_perks|System.Collections.Generic.List<System.String>|-707463795|3073
F|GameSave|unlocked_phrases|System.Collections.Generic.List<System.String>|144965494|3073
F|GameSave|unlocked_tech_branches|System.Collections.Generic.List<System.Int32>|412129665|3073
F|GameSave|unlocked_techs|System.Collections.Generic.List<System.String>|-1209696557|3073
F|GameSave|unlocked_works|System.Collections.Generic.List<System.String>|938915570|3073
F|GameSave|visible_techs|System.Collections.Generic.List<System.String>|441102826|3073
F|GameSave|workers|SavedWorkersList|1783837877|3073
F|GameSave.SavedDropItem|pos|UnityEngine.Vector3|1502598840|3073
F|GameSave.SavedDropItem|res|Item|-1273338492|3073
F|GameSave.SavedDropItem|zone_id|System.String|1535673096|3073
F|GameSave.SavedGDPoint|enabled|System.Boolean|633313253|3073
F|GameSave.SavedGDPoint|gd_tag|System.String|-594313226|3073
F|Item|ALLOW_DEFINITION_CACHE|System.Boolean|-303000076|18
F|Item|INVENTORY_SIZE|System.String|-2029990542|17
F|Item|RAT_OBEDIENCE|System.String|1707362546|17
F|Item|RAT_SPEED|System.String|-1112621513|17
F|Item|RED_SKULL_MOD_RES_NAME|System.String|-1772190049|17
F|Item|TAKEN_FROM_PLAYER_INV|System.String|259696110|17
F|Item|TOOLBELT_INVENTORY_SIZE|System.Int32|305959662|17
F|Item|WHITE_SKULL_MOD_RES_NAME|System.String|94351471|17
F|Item|_cached_drop_zone_id|System.String|-413544678|2
F|Item|_cached_world_zone|WorldZoneDefinition|1313349231|2
F|Item|_cached_zone_dur_k|System.Single|1936129374|2
F|Item|_definition|BalanceBaseObject|1215075378|66
F|Item|_definition_set|System.Boolean|-1448522329|66
F|Item|_definition_set_id|System.String|2113471349|66
F|Item|_params|GameRes|1686540507|3202
F|Item|_serialize_depth|System.Int32|-182611177|3202
F|Item|_serialized_data|System.String|-1100260286|2690
F|Item|chance_group|System.Int32|-505841774|3073
F|Item|common_chance|SmartExpression|1446163744|3073
F|Item|drop_zone_id|System.String|1068875674|3073
F|Item|equipped_as|ItemDefinition.EquipmentType|1936670324|3073
F|Item|id|System.String|287061489|3073
F|Item|inventory|System.Collections.Generic.List<Item>|15320842|1345
F|Item|is_unique|System.Boolean|1917823332|3073
F|Item|linked_id|System.Int32|-189991957|3073
F|Item|max_value|SmartExpression|-2123671846|3073
F|Item|min_value|SmartExpression|2098524156|3073
F|Item|multiquality_items|System.Collections.Generic.List<System.String>|-85996531|3073
F|Item|secondary_inventory|System.Collections.Generic.List<Item>|1739710971|1345
F|Item|self_chance|SmartExpression|108641033|3073
F|Item|sub_name|System.String|1472649390|3073
F|Item|value|System.Int32|1803325615|3073
F|Item|worker_unique_id|System.Int64|-108579474|3073
F|KnownNPC|npc_id|System.String|2002198695|3073
F|KnownNPC|tasks|System.Collections.Generic.List<KnownNPC.TaskState>|-1328849604|3073
F|KnownNPC.TaskState|id|System.String|287061489|3073
F|KnownNPC.TaskState|state|KnownNPC.TaskState.State|1695925803|3073
F|KnownNPCList|npcs|System.Collections.Generic.List<KnownNPC>|1669718950|3073
F|LUTAtom|lut_name|System.String|1472000853|3073
F|LUTAtom|lut_texture|UnityEngine.Texture2D|1961631197|11265
F|LUTAtom|value|System.Single|1803325615|3073
F|LogicData|_definition|LogicDefinition|1215075378|2
F|LogicData|_executing|System.Boolean|-281158063|2
F|LogicData|_next_execution_time|System.Single|-854616709|3202
F|LogicData|_running_scripts|System.Collections.Generic.List<System.String>|191093367|2
F|LogicData|_started|System.Boolean|-2117519300|3202
F|LogicData|_waiting_finish_scripts|System.Collections.Generic.List<System.String>|-996512673|2
F|LogicData|id|System.String|287061489|3073
F|MobSpawner.SerializableSpawner|chance_to_spawn|System.Single|-627240070|3073
F|MobSpawner.SerializableSpawner|coords|DungeonGenerator.IntVector2|1791451076|3073
F|MobSpawner.SerializableSpawner|custom_tag|System.String|-2106114458|3073
F|MobSpawner.SerializableSpawner|mobs|System.Collections.Generic.List<System.Int64>|-104784793|3073
F|MobSpawner.SerializableSpawner|spawner_id|System.String|-284448754|3073
F|MobSpawner.SerializableSpawner|unique_id|System.Int64|-1137686907|3073
F|ObjectCraftDefinition|build_type|ObjectCraftDefinition.BuildType|581924905|3073
F|ObjectCraftDefinition|builder_ids|System.Collections.Generic.List<System.String>|-486715796|3073
F|ObjectCraftDefinition|enabled|System.Boolean|633313253|3073
F|ObjectCraftDefinition|has_variations|System.Boolean|448005123|3073
F|ObjectCraftDefinition|is_destroy_worker_on_remove|System.Boolean|-517675051|3073
F|ObjectCraftDefinition|is_remove_without_hp_work|System.Boolean|-1024559123|3073
F|ObjectCraftDefinition|locked_builders_ids|System.Collections.Generic.List<System.String>|1858458804|3073
F|ObjectCraftDefinition|out_obj|System.String|-1610177988|3073
F|ObjectCraftDefinition|sub_zone_id|System.String|-1656710825|3073
F|ObjectCraftDefinition|wait_script_callback|System.Boolean|1481302705|3073
F|PlayerBuff|_tick_time|System.Single|918823366|3202
F|PlayerBuff|buff_id|System.String|-352961195|3073
F|PlayerBuff|end_time|System.Single|-25424907|3073
F|PlayersTavernEngine|DO_ROLL_ANIIM|System.String|-344863532|17
F|PlayersTavernEngine|FORCE_SHUFFLE_FLAG|System.String|311727894|17
F|PlayersTavernEngine|IDLE_POINT_PREFIX|System.String|423139862|17
F|PlayersTavernEngine|MONEY_TO_REPUTATION|System.Single|1849705436|17
F|PlayersTavernEngine|TAVERN_SELLING_COEFF|System.Single|-112078639|17
F|PlayersTavernEngine|TAVERN_VISITOR_TAG|System.String|-1509788906|17
F|PlayersTavernEngine|TAVERN_VISITORS|System.String[]|181657746|3073
F|PlayersTavernEngine|ITEMS_SELLING_IN_TAVERN|System.String[]|272490384|3073
F|PlayersTavernEngine|VISITORS_RATIO|System.Single|1536508577|17
F|PlayersTavernEngine|available_idle_points|System.Collections.Generic.List<System.Int32>|-1399874438|3202
F|PlayersTavernEngine|locks|System.Collections.Generic.List<PlayersTavernEngine.GDPointLock>|1151458302|3201
F|PlayersTavernEngine|visitors|System.Collections.Generic.List<WorldGameObject>|-421677533|65
F|PlayersTavernEngine|visitors_temporarily_removed|System.Boolean|-781076305|3201
F|PlayersTavernEngine|visitors_unique_ids|System.Collections.Generic.List<System.Int64>|9184592|3202
F|PlayersTavernEngine.GDPointLock|_locker|WorldGameObject|-274450377|4098
F|PlayersTavernEngine.GDPointLock|locker_unique_id|System.Int64|971157448|3073
F|PlayersTavernEngine.GDPointLock|num|System.Int32|-1985799594|3073
F|QuestDefinition|arrow_wgo_custom_tag|System.String|1634024856|3073
F|QuestDefinition|arrow_wgo_obj_id|System.String|-738569325|3073
F|QuestDefinition|fail_expressions|System.Collections.Generic.List<SmartExpression>|921052350|3073
F|QuestDefinition|fail_script|System.String|763318088|3073
F|QuestDefinition|fail_trigger|SmartExpression|-49911323|3073
F|QuestDefinition|one_time_quest|System.Boolean|-1960662073|3073
F|QuestDefinition|quest_visible|System.Boolean|-130949065|3073
F|QuestDefinition|rew_on_fail_params|GameRes|-1736364180|3073
F|QuestDefinition|rew_on_success_params|GameRes|-352829007|3073
F|QuestDefinition|start_key|System.Collections.Generic.List<System.String>|556849710|3073
F|QuestDefinition|start_script|System.String|219043036|3073
F|QuestDefinition|start_trigger|SmartExpression|1501541607|3073
F|QuestDefinition|success_expressions|System.Collections.Generic.List<SmartExpression>|1992720801|3073
F|QuestDefinition|success_script|System.String|-395461385|3073
F|QuestDefinition|success_trigger|SmartExpression|-1603458474|3073
F|QuestState|definition|QuestDefinition|-679577643|3073
F|QuestState|start_time|System.Int64|-596434678|3073
F|QuestState|state|QuestState.State|1695925803|3073
F|QuestSystem|_currnet_quests|System.Collections.Generic.List<QuestState>|-859724264|3202
F|QuestSystem|_ending_quests|System.Collections.Generic.List<QuestState>|1683588058|2
F|QuestSystem|_executed_quests|System.Collections.Generic.List<System.String>|1745267180|3202
F|QuestSystem|_failed_quests|System.Collections.Generic.List<System.String>|-589803668|3202
F|QuestSystem|_quest_ready_to_start|System.Collections.Generic.List<QuestDefinition>|-1507035170|2
F|QuestSystem|_quests_by_staring_key|System.Collections.Generic.Dictionary<System.String,System.Collections.Generic.List<QuestDefinition>>|315507137|2
F|QuestSystem|_succed_quests|System.Collections.Generic.List<System.String>|50032810|3202
F|QuestSystem|ending_quests_in_progress|System.Boolean|-250361273|3073
F|QuestSystem|starting_quests_in_progress|System.Boolean|-177701572|3073
F|SavedDungeonsList|_global_seed|System.Int32|-633220984|3202
F|SavedDungeonsList|_saved_dungeons|System.Collections.Generic.List<DungeonGenerator.SavedDungeon>|1315785768|3202
F|SavedWorkersList|_workers|System.Collections.Generic.List<Worker>|-631896678|3202
F|SavedWorkersList|last_unique_id|System.Int64|967287904|3202
F|SerializableGameMap|_spawners|System.Collections.Generic.List<MobSpawner.SerializableSpawner>|-1880827902|3202
F|SerializableGameMap|_tech_drops|System.Collections.Generic.List<SerializedTechPointDrop>|1968591194|3202
F|SerializableGameMap|_wgos|System.Collections.Generic.List<SerializableWGO>|-757243681|3202
F|SerializableWGO|anim_state_json|System.String|1940637204|3073
F|SerializableWGO|auto_craft_time_spent|System.Single|-1285366881|3073
F|SerializableWGO|chunk|SerializableWGO.SerializableChunk|-31540633|3073
F|SerializableWGO|craft|SerializableWGO.SerializableCraft|1944733992|3073
F|SerializableWGO|cur_gd_point|System.String|-1829781173|3073
F|SerializableWGO|cur_zone|System.String|2029834873|3073
F|SerializableWGO|custom_tag|System.String|-2106114458|3073
F|SerializableWGO|events_as_class|WorldGameObject.SerializableEvents|-757709129|3073
F|SerializableWGO|events_json|System.String|-2060165302|3073
F|SerializableWGO|fine_tune_z|System.Int32|-1998562764|3073
F|SerializableWGO|floor_line|System.Single|-602502875|3073
F|SerializableWGO|has_spawner|System.Boolean|735102125|3073
F|SerializableWGO|idle|BaseCharacterIdle.SerializableCharacterIdle|1266176052|3073
F|SerializableWGO|idle_serialized|System.Boolean|1098995945|3073
F|SerializableWGO|interaction_events|System.String|-568750086|3073
F|SerializableWGO|is_current_craft_gratitude|System.Boolean|-375914669|3073
F|SerializableWGO|item|Item|-1126421579|3329
F|SerializableWGO|item_data|System.String|-1752493902|2561
F|SerializableWGO|last_opened_tab|System.String|1647636174|3073
F|SerializableWGO|linked_worker_unique_id|System.Int64|-1368774492|3073
F|SerializableWGO|movement_component|SerializableWGO.SerializebleMovementComponent|852863427|3073
F|SerializableWGO|obj_id|System.String|1756147093|3073
F|SerializableWGO|parent_gd_point|System.String|442389019|3073
F|SerializableWGO|porter_station|SerializableWGO.SerializeblePorterStation|-1649930129|3073
F|SerializableWGO|position|UnityEngine.Vector3|-1906739535|3073
F|SerializableWGO|rotation|UnityEngine.Quaternion|-1970430060|3073
F|SerializableWGO|scale|UnityEngine.Vector3|-528916476|3073
F|SerializableWGO|spawner_coords|UnityEngine.Vector2|950545937|3073
F|SerializableWGO|unique_id|System.Int64|-1137686907|3073
F|SerializableWGO|variation|System.Int32|2060104117|3073
F|SerializableWGO|variation_2|System.Int32|-1065419998|3073
F|SerializableWGO|wop_skin_id|System.String|964212704|3073
F|SerializableWGO|worker_unique_id|System.Int64|-108579474|3073
F|SerializableWGO.SerializableChunk|active_now_because_of_events|System.Boolean|115535888|3073
F|SerializableWGO.SerializableChunk|active_now_because_of_movement|System.Boolean|-1651697332|3073
F|SerializableWGO.SerializableChunk|active_now_because_of_work|System.Boolean|1449512016|3073
F|SerializableWGO.SerializableChunk|always_active|System.Boolean|-613830670|3073
F|SerializableWGO.SerializableCraft|available|System.Boolean|358512417|3073
F|SerializableWGO.SerializableCraft|craft_amount|System.Int32|1907526653|3073
F|SerializableWGO.SerializableCraft|cur_craft_id|System.String|-2068958069|3073
F|SerializableWGO.SerializableCraft|cur_craft_items_used|System.Collections.Generic.List<Item>|-1274665482|3073
F|SerializableWGO.SerializableCraft|cur_item_dur|System.Single|922024594|3073
F|SerializableWGO.SerializableCraft|cur_item_id|System.String|750312030|3073
F|SerializableWGO.SerializableCraft|cur_last_craft_slot|System.Int32|-1417513193|3073
F|SerializableWGO.SerializableCraft|dur_item_dur|System.Single|503267637|3073
F|SerializableWGO.SerializableCraft|dur_item_id|System.String|331555071|3073
F|SerializableWGO.SerializableCraft|is_crafting|System.Boolean|-393310257|3073
F|SerializableWGO.SerializableCraft|is_gratitude_points_spent_for_craft|System.Boolean|-460078210|3073
F|SerializableWGO.SerializableCraft|last_craft_id|System.String|-971149643|3073
F|SerializableWGO.SerializableCraft|last_craft_id_2|System.String|1028041256|3073
F|SerializableWGO.SerializableCraft|multiquality_craft_result|CraftDefinition.MultiqualityCraftResult|1997828811|3073
F|SerializableWGO.SerializableCraft|multiquality_item_id|System.String|-1319372306|3073
F|SerializableWGO.SerializableCraft|queue|System.Collections.Generic.List<CraftComponent.CraftQueueItem>|270997837|3073
F|SerializableWGO.SerializebleMovementComponent|anchor_custom_tag|System.String|-1178937768|3073
F|SerializableWGO.SerializebleMovementComponent|anchor_gd_tag|System.String|-1406502840|3073
F|SerializableWGO.SerializebleMovementComponent|anchor_is_wgo|System.Boolean|-1162018212|3073
F|SerializableWGO.SerializebleMovementComponent|astar_dest|UnityEngine.Vector2|-671464174|3073
F|SerializableWGO.SerializebleMovementComponent|avaliable|System.Boolean|400215397|3073
F|SerializableWGO.SerializebleMovementComponent|cur_astar_path|System.String|1807258382|3073
F|SerializableWGO.SerializebleMovementComponent|current_point_pos|UnityEngine.Vector2|-381830763|3073
F|SerializableWGO.SerializebleMovementComponent|current_pos|UnityEngine.Vector3|193900562|3073
F|SerializableWGO.SerializebleMovementComponent|event_on_complete|System.String|1333067744|3073
F|SerializableWGO.SerializebleMovementComponent|idle_animation|System.Int32|-1244515143|3073
F|SerializableWGO.SerializebleMovementComponent|in_stored_speed_mode|System.Boolean|679915947|3073
F|SerializableWGO.SerializebleMovementComponent|path_waypoint|System.Int32|747455233|3073
F|SerializableWGO.SerializebleMovementComponent|state|MovementComponent.MovementState|1695925803|3073
F|SerializableWGO.SerializebleMovementComponent|stored_speed|System.Single|595307743|3073
F|SerializableWGO.SerializebleMovementComponent|target_gd_point_tag|System.String|2004660467|3073
F|SerializableWGO.SerializebleMovementComponent|using_gd_path|System.Boolean|-1686715790|3073
F|SerializableWGO.SerializeblePorterStation|items_black_list|System.Collections.Generic.List<System.String>|2097215635|3073
F|SerializableWGO.SerializeblePorterStation|state|PorterStation.PorterState|1695925803|3073
F|SerializedTechPointDrop|pos|UnityEngine.Vector2|1502598840|3073
F|SerializedTechPointDrop|type|TechPointsSpawner.Type|1421151742|3073
F|SmartExpression|_character|WorldGameObject|-764706266|4098
F|SmartExpression|_exp|Expressive.Expression|1454394290|2
F|SmartExpression|_expression|System.String|-342960047|3202
F|SmartExpression|_items|System.Collections.Generic.List<Item>|412604485|66
F|SmartExpression|_simpified_float|System.Single|-1632835460|3202
F|SmartExpression|_simplified|System.Boolean|-945835157|3202
F|SmartExpression|_wgo|WorldGameObject|-944851538|4098
F|SmartExpression|default_value|System.Single|-1588916777|3073
F|SmartExpression|equatings|System.Collections.Generic.Dictionary<System.String,System.String>|1600192867|18
F|SmartWeatherState.SerializedWeatherState|controller_value|System.Single|1117268392|3073
F|SmartWeatherState.SerializedWeatherState|cur_amount|System.Single|-875160701|3073
F|SmartWeatherState.SerializedWeatherState|enabled|System.Boolean|633313253|3073
F|SmartWeatherState.SerializedWeatherState|forced_value|System.Single|896644601|3073
F|SmartWeatherState.SerializedWeatherState|max|System.Single|696029444|3073
F|SmartWeatherState.SerializedWeatherState|name|System.String|-1966748341|3073
F|SmartWeatherState.SerializedWeatherState|nature_value|System.Single|2095605789|3073
F|SmartWeatherState.SerializedWeatherState|previously_enabled|System.Boolean|-1971774530|3073
F|SmartWeatherState.SerializedWeatherState|speed|System.Single|338261383|3073
F|SmartWeatherState.SerializedWeatherState|type|SmartWeatherState.WeatherType|1421151742|3073
F|SmartWeatherState.SerializedWeatherState|value|System.Single|1803325615|3073
F|SwitchableWeatherState|do_dec_now|System.Boolean|-606416593|3073
F|SwitchableWeatherState|preset_name|System.String|-1524757107|3073
F|SwitchableWeatherState|start_removing_time|System.Single|-1430352036|3073
F|SwitchableWeatherState|t_dec|System.Single|-1657453103|3073
F|TimeOfDay.SerializedTimeOfDay|prev_time_of_day|System.Single|1643192254|3073
F|TimeOfDay.SerializedTimeOfDay|time_of_day|System.Single|-1002881040|3073
F|ToolActions|action_k|System.Collections.Generic.List<System.Single>|-614289038|3073
F|ToolActions|action_tools|System.Collections.Generic.List<ItemDefinition.ItemType>|366266896|3073
F|WeatherStateBase|_cached_lut_texture_name|System.String|-1990133551|2
F|WeatherStateBase|_lut_texture|UnityEngine.Texture2D|-1756685544|4098
F|WeatherStateBase|_lut_texture_name|System.String|741991090|2178
F|WeatherStateBase|t_atk|System.Single|1783890881|3073
F|WeatherStateBase|t_start|System.Single|-790621085|3073
F|WeatherStateBase|type|SmartWeatherState.WeatherType|1421151742|3073
F|WeatherStateBase|value|System.Single|1803325615|3073
F|Worker|BACKPACK_ID|System.String|-444301496|17
F|Worker|BACKPACK_SIZE|System.Int32|-291517408|17
F|Worker|DEFAULT_WORKER_K|System.Single|-1999080732|17
F|Worker|INVISIBLE_WORKER_ID|System.String|2013739704|17
F|Worker|SKIN_CARRIER_BACKPACK_EMPTY|System.String|-1753811973|17
F|Worker|SKIN_CARRIER_BACKPACK_FULL|System.String|-1264094823|17
F|Worker|SKIN_CARRIER_BACKPACK_HALF|System.String|-1082785011|17
F|Worker|SKIN_CARRIER_BOX|System.String|1851111318|17
F|Worker|SKIN_ZOMBIE_WORKER|System.String|251518491|17
F|Worker|WORKER_MOVEMENT_SPEED|System.Single|1493537176|17
F|Worker|WORKING_K|System.String|-547163595|17
F|Worker|_definition|WorkerDefinition|1215075378|2
F|Worker|_force_worker_k|System.Boolean|-14131477|2
F|Worker|_forced_worker_k|System.Single|1814035291|2
F|Worker|_wgo_unique_id|System.Int64|-844617092|3202
F|Worker|_worker_wgo|WorldGameObject|-655899643|4098
F|Worker|id|System.String|287061489|3073
F|Worker|worker_unique_id|System.Int64|-108579474|3073
F|WorldGameObject.SerializableEvents|event_delays|System.Collections.Generic.List<System.Single>|-1775684599|3073
F|WorldGameObject.SerializableEvents|event_ids|System.Collections.Generic.List<System.String>|-1125994199|3073
E|BaseCharacterIdle.IdleState|Moving|2
E|BaseCharacterIdle.IdleState|None|0
E|BaseCharacterIdle.IdleState|Waiting|1
E|CraftDefinition.CraftSubType|Alchemy|1
E|CraftDefinition.CraftSubType|None|0
E|CraftDefinition.CraftSubType|SurveySciencePoints|2
E|CraftDefinition.CraftType|AlchemyDecompose|5
E|CraftDefinition.CraftType|Fixing|4
E|CraftDefinition.CraftType|MixedCraft|3
E|CraftDefinition.CraftType|None|0
E|CraftDefinition.CraftType|PrayCraft|6
E|CraftDefinition.CraftType|RatBuff|7
E|CraftDefinition.CraftType|RefugeeCampCraft|8
E|CraftDefinition.CraftType|ResourcesBasedCraft|1
E|CraftDefinition.CraftType|Survey|2
E|CraftDefinition.EnqueueType|CanEnqueue|1
E|CraftDefinition.EnqueueType|Default|0
E|CraftDefinition.EnqueueType|NeverEnqueue|2
E|DLCRefugees.RefugeeCampMusic|Default|0
E|DLCRefugees.RefugeeCampMusic|Happy|2
E|DLCRefugees.RefugeeCampMusic|Sad|1
E|DLCRefugees.RefugeeCampMusicAlarich|AlarichsTheme|1
E|DLCRefugees.RefugeeCampMusicAlarich|None|0
E|DungeonGenerator.SavedDungeonObject.SavedDungeonObjectType|Mob|0
E|DungeonGenerator.SavedDungeonObject.SavedDungeonObjectType|Unknown|-1
E|DungeonGenerator.SavedDungeonObject.SavedDungeonObjectType|WGO|1
E|EnvironmentEngine.State|Inside|1
E|EnvironmentEngine.State|RealTime|0
E|ItemDefinition.EquipmentType|Axe|1
E|ItemDefinition.EquipmentType|BodyArmor|13
E|ItemDefinition.EquipmentType|FishingRod|6
E|ItemDefinition.EquipmentType|Hammer|5
E|ItemDefinition.EquipmentType|HeadArmor|12
E|ItemDefinition.EquipmentType|None|0
E|ItemDefinition.EquipmentType|Pickaxe|2
E|ItemDefinition.EquipmentType|Shovel|3
E|ItemDefinition.EquipmentType|Sword|4
E|ItemDefinition.ItemType|Axe|1
E|ItemDefinition.ItemType|Bag|400
E|ItemDefinition.ItemType|Bait|31
E|ItemDefinition.ItemType|Body|200
E|ItemDefinition.ItemType|BodyArmL|204
E|ItemDefinition.ItemType|BodyArmPart|230
E|ItemDefinition.ItemType|BodyArmR|203
E|ItemDefinition.ItemType|BodyArmor|13
E|ItemDefinition.ItemType|BodyBody|202
E|ItemDefinition.ItemType|BodyBodyPart|220
E|ItemDefinition.ItemType|BodyHead|201
E|ItemDefinition.ItemType|BodyHeadPart|210
E|ItemDefinition.ItemType|BodyLegL|206
E|ItemDefinition.ItemType|BodyLegPart|250
E|ItemDefinition.ItemType|BodyLegR|205
E|ItemDefinition.ItemType|BodyUniversalPart|270
E|ItemDefinition.ItemType|Crate|50
E|ItemDefinition.ItemType|FishingRod|6
E|ItemDefinition.ItemType|GraveCover|103
E|ItemDefinition.ItemType|GraveCoverReq|10103
E|ItemDefinition.ItemType|GraveFence|102
E|ItemDefinition.ItemType|GraveFenceReq|10102
E|ItemDefinition.ItemType|GraveStone|101
E|ItemDefinition.ItemType|GraveStoneReq|10101
E|ItemDefinition.ItemType|Hammer|5
E|ItemDefinition.ItemType|Hand|10
E|ItemDefinition.ItemType|HeadArmor|12
E|ItemDefinition.ItemType|Item|11
E|ItemDefinition.ItemType|None|0
E|ItemDefinition.ItemType|Pickaxe|2
E|ItemDefinition.ItemType|Preach|20
E|ItemDefinition.ItemType|PseudoitemFirst|-1
E|ItemDefinition.ItemType|PseudoitemLast|100000
E|ItemDefinition.ItemType|Rat|60
E|ItemDefinition.ItemType|RatBuff|61
E|ItemDefinition.ItemType|Shovel|3
E|ItemDefinition.ItemType|Soul|280
E|ItemDefinition.ItemType|SoulBodyPart|271
E|ItemDefinition.ItemType|Sword|4
E|ItemDefinition.ItemType|Torch|9
E|ItemDefinition.ItemType|ZombieWorker|300
E|KnownNPC.TaskState.State|Complete|1
E|KnownNPC.TaskState.State|Unknown|2
E|KnownNPC.TaskState.State|Visible|0
E|MovementComponent.MovementState|AnimCurve|4
E|MovementComponent.MovementState|Dash|5
E|MovementComponent.MovementState|Following|1
E|MovementComponent.MovementState|GoTo|2
E|MovementComponent.MovementState|GoToVector|3
E|MovementComponent.MovementState|None|0
E|ObjectCraftDefinition.BuildType|None|2
E|ObjectCraftDefinition.BuildType|Put|0
E|ObjectCraftDefinition.BuildType|Remove|1
E|PorterStation.PorterState|GoingToDestination|2
E|PorterStation.PorterState|GoingToSource|3
E|PorterStation.PorterState|None|0
E|PorterStation.PorterState|Waiting|1
E|QuestState.State|Failed|-1
E|QuestState.State|InProgress|0
E|QuestState.State|Succeeded|1
E|SmartWeatherState.WeatherType|Fog|1
E|SmartWeatherState.WeatherType|LUT|3
E|SmartWeatherState.WeatherType|Rain|0
E|SmartWeatherState.WeatherType|Wind|2
E|TechPointsSpawner.Type|B|2
E|TechPointsSpawner.Type|G|1
E|TechPointsSpawner.Type|R|0
";
        private static readonly Dictionary<string, TypeContract> contracts = Parse();

        internal static IEnumerable<TypeContract> Contracts => contracts.Values;

        internal static bool TryGetContract(Type type, out TypeContract contract)
        {
            contract = null;
            return type != null && contracts.TryGetValue(Normalize(type.FullName), out contract) &&
                ReferenceEquals(type.Assembly, typeof(GameSave).Assembly);
        }

        internal static bool TryGetContract(string fullName, out TypeContract contract) =>
            contracts.TryGetValue(Normalize(fullName), out contract);

        internal static bool TryValidateType(Type type, out TypeContract contract, out string error)
        {
            error = "native type has no exact literal schema contract";
            if (!TryGetContract(type, out contract)) return false;
            bool kindMatches = contract.Kind == "class" ? type.IsClass :
                contract.Kind == "struct" ? type.IsValueType && !type.IsEnum : type.IsEnum;
            if (!kindMatches) { error = "native record kind changed"; return false; }
            string actual = contract.Kind == "enum" ? CanonicalTypeName(type.GetEnumUnderlyingType()) :
                CanonicalTypeName(type.BaseType);
            if (!string.Equals(actual, contract.BaseOrUnderlying, StringComparison.Ordinal))
            { error = "native base or enum underlying type changed"; return false; }
            if (contract.Kind == "enum" && !EnumMembersMatch(type, contract))
            { error = "native enum member names or values changed"; return false; }
            error = string.Empty;
            return true;
        }

        internal static bool TryValidateDeclaredFields(Type type, out TypeContract contract, out string error)
        {
            if (!TryValidateType(type, out contract, out error) || contract.Kind == "enum") return false;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            FieldInfo[] reflected = type.GetFields(flags);
            if (reflected.Length != contract.Fields.Count)
            { error = "native type field count differs from its fixed metadata contract"; return false; }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (FieldInfo field in reflected)
            {
                if (!contract.Fields.TryGetValue(field.Name, out FieldContract fieldContract) ||
                    !seen.Add(field.Name) || fieldContract.Hash != NativeSaveBinaryPreflight.StableHash(field.Name) ||
                    !string.Equals(CanonicalTypeName(field.FieldType), fieldContract.ClrTypeName, StringComparison.Ordinal) ||
                    !UnityObjectContractMatches(field, fieldContract) ||
                    !BinaryNullOnlyContractMatches(type, field, fieldContract) ||
                    !FieldMetadataMatches(field, fieldContract.Flags))
                { error = "native field name, hash, CLR type or serialization metadata changed"; return false; }
            }
            error = string.Empty;
            return true;
        }

        private static bool BinaryNullOnlyContractMatches(Type owner,
            FieldInfo field, FieldContract contract)
        {
            bool declaredNullOnly = contract.Flags.HasFlag(FieldFlags.BinaryNullOnly);
            bool exactLutTexture = owner == typeof(LUTAtom) &&
                field != null && field.Name == "lut_texture" &&
                field.FieldType == typeof(Texture2D);
            if (declaredNullOnly != exactLutTexture) return false;
            return !declaredNullOnly ||
                (!contract.Flags.HasFlag(FieldFlags.UnityObjectOmitted) &&
                 contract.Flags.HasFlag(FieldFlags.BinaryIncluded));
        }

        private static bool UnityObjectContractMatches(FieldInfo field,
            FieldContract contract)
        {
            bool isUnityObject = typeof(UnityEngine.Object).IsAssignableFrom(
                field.FieldType);
            bool declaredOmitted = contract.Flags.HasFlag(
                FieldFlags.UnityObjectOmitted);
            bool binaryNullOnly = contract.Flags.HasFlag(FieldFlags.BinaryNullOnly);
            if (declaredOmitted)
                return isUnityObject && !contract.Flags.HasFlag(
                    FieldFlags.BinaryIncluded);
            return !isUnityObject || binaryNullOnly;
        }

        internal static string CanonicalTypeName(Type type)
        {
            if (type == null) return string.Empty;
            if (CanonicalTypeNames.TryGetValue(type, out string cached))
                return cached;
            string name = BuildCanonicalTypeName(type);
            CanonicalTypeNames.TryAdd(type, name);
            return name;
        }

        // Canonical names are immutable per loaded type and are requested for
        // every node of the map field snapshot and of its encoding passes.
        private static readonly ConcurrentDictionary<Type, string> CanonicalTypeNames =
            new ConcurrentDictionary<Type, string>();

        private static string BuildCanonicalTypeName(Type type)
        {
            if (type == null) return string.Empty;
            if (type.IsArray) return CanonicalTypeName(type.GetElementType()) + "[]";
            if (type.IsGenericType)
            {
                string name = type.GetGenericTypeDefinition().FullName.Replace('+', '.');
                int arity = name.IndexOf('`');
                if (arity >= 0) name = name.Substring(0, arity);
                Type[] args = type.GetGenericArguments();
                var values = new string[args.Length];
                for (int i = 0; i < args.Length; i++) values[i] = CanonicalTypeName(args[i]);
                return name + "<" + string.Join(",", values) + ">";
            }
            return type.FullName == null ? type.Name : type.FullName.Replace('+', '.');
        }

        private static bool EnumMembersMatch(Type type, TypeContract contract)
        {
            string[] names = Enum.GetNames(type);
            if (names.Length != contract.EnumValues.Count) return false;
            for (int i = 0; i < names.Length; i++)
            {
                if (!contract.EnumValues.TryGetValue(names[i], out long expected) ||
                    Convert.ToInt64(Enum.Parse(type, names[i]), System.Globalization.CultureInfo.InvariantCulture) != expected)
                    return false;
            }
            return true;
        }

        private static bool FieldMetadataMatches(FieldInfo field, FieldFlags expected)
        {
            // NonSerialized is a CLR field flag. Some runtimes omit its
            // pseudo-attribute from CustomAttributeData, so compare the raw
            // metadata bit instead of depending on that projection.
            const int ClrNotSerializedFieldFlag = 0x0080;
            bool nonSerialized =
                (((int)field.Attributes & ClrNotSerializedFieldFlag) != 0);
            bool unitySerialize = false, smartSerialize = false, smartDont = false;
            Type smartSerializeType = null, smartDontType = null;
            FieldInfo smartAnchor = typeof(Item).GetField("inventory", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo dontAnchor = typeof(Item).GetField("_serialized_data", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (!TryFindNativeMarker(smartAnchor, "SmartSerialize", out smartSerializeType) ||
                !TryFindNativeMarker(dontAnchor, "SmartDontSerialize", out smartDontType)) return false;
            foreach (CustomAttributeData attribute in CustomAttributeData.GetCustomAttributes(field))
            {
                Type attributeType = attribute.AttributeType;
                if (attributeType == typeof(SerializeField)) unitySerialize = true;
                else if (attributeType == smartSerializeType) smartSerialize = true;
                else if (attributeType == smartDontType) smartDont = true;
            }
            return (field.IsPublic == expected.HasFlag(FieldFlags.Public)) &&
                (field.IsPrivate == expected.HasFlag(FieldFlags.Private)) &&
                (field.IsFamily == expected.HasFlag(FieldFlags.Protected)) &&
                (field.IsAssembly == expected.HasFlag(FieldFlags.Internal)) &&
                (field.IsStatic == expected.HasFlag(FieldFlags.Static)) &&
                (field.IsInitOnly == expected.HasFlag(FieldFlags.ReadOnly)) &&
                (nonSerialized == expected.HasFlag(FieldFlags.NonSerialized)) &&
                (unitySerialize == expected.HasFlag(FieldFlags.UnitySerializeField)) &&
                (smartSerialize == expected.HasFlag(FieldFlags.SmartSerialize)) &&
                (smartDont == expected.HasFlag(FieldFlags.SmartDontSerialize));
        }

        private static bool TryFindNativeMarker(FieldInfo anchor, string name, out Type marker)
        {
            marker = null;
            if (anchor == null) return false;
            foreach (CustomAttributeData attribute in CustomAttributeData.GetCustomAttributes(anchor))
            {
                Type type = attribute.AttributeType;
                if (type.FullName == name && string.Equals(type.Assembly.GetName().Name,
                        "Assembly-CSharp-firstpass", StringComparison.Ordinal))
                {
                    if (marker != null && !ReferenceEquals(marker, type)) return false;
                    marker = type;
                }
            }
            return marker != null;
        }

        private static Dictionary<string, TypeContract> Parse()
        {
            var result = new Dictionary<string, TypeContract>(StringComparer.Ordinal);
            foreach (string raw in LiteralSchema.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] p = raw.Split('|');
                if (p.Length == 4 && p[0] == "T")
                {
                    var value = new TypeContract { Name = p[1], Kind = p[2], BaseOrUnderlying = p[3] };
                    if (result.ContainsKey(value.Name)) throw new InvalidOperationException("Duplicate native type contract");
                    result.Add(value.Name, value);
                }
                else if (p.Length == 6 && p[0] == "F")
                {
                    if (!result.TryGetValue(p[1], out TypeContract owner)) throw new InvalidOperationException("Field precedes type contract");
                    var field = new FieldContract { Owner = p[1], Name = p[2], ClrTypeName = p[3],
                        Hash = int.Parse(p[4], System.Globalization.CultureInfo.InvariantCulture),
                        Flags = (FieldFlags)int.Parse(p[5], System.Globalization.CultureInfo.InvariantCulture) };
                    if (owner.Fields.ContainsKey(field.Name)) throw new InvalidOperationException("Duplicate native field contract");
                    owner.Fields.Add(field.Name, field);
                }
                else if (p.Length == 4 && p[0] == "E")
                {
                    if (!result.TryGetValue(p[1], out TypeContract owner)) throw new InvalidOperationException("Enum member precedes type contract");
                    if (owner.EnumValues.ContainsKey(p[2]))
                        throw new InvalidOperationException("Duplicate native enum member");
                    owner.EnumValues.Add(p[2], long.Parse(p[3], System.Globalization.CultureInfo.InvariantCulture));
                }
                else throw new InvalidOperationException("Malformed native schema metadata row");
            }
            return result;
        }

        private static string Normalize(string name) => name == null ? string.Empty : name.Replace('+', '.');
    }
}
