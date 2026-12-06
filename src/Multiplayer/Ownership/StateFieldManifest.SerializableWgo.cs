using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string SerializableWgoBoundaryFile =
            "Multiplayer/Ownership/NativeSerializableWgoBoundary.cs";

        private static PayloadDefinition[] CreateSerializableWgoPayload()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = SerializableWgoPayloadId,
                    PrimaryFile = SerializableWgoBoundaryFile,
                    CaptureSiteToken = "internal static bool TryCapture(",
                    MemberTypeName = "SerializableWGO",
                    RequiresMemberCoverage = false,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    BuildRules = BuildSerializableWgoRules
                }
            };
        }

        private static StateFieldRule[] BuildSerializableWgoRules()
        {
            // These are campaign world objects, never the player root. Native
            // nested records are admitted by WgoStateSchema and Item children
            // use the campaign-world Item policy, not a character inventory.
            var rows = new List<StateFieldRule>();
            foreach (string name in new[]
            {
                "position", "obj_id", "rotation", "scale", "custom_tag", "item_data", "item",
                "variation", "variation_2", "auto_craft_time_spent", "craft", "movement_component",
                "wop_skin_id", "unique_id", "linked_worker_unique_id", "worker_unique_id", "chunk",
                "interaction_events", "events_json", "events_as_class", "cur_gd_point", "cur_zone",
                "floor_line", "fine_tune_z", "anim_state_json", "parent_gd_point", "last_opened_tab",
                "idle_serialized", "idle", "has_spawner", "spawner_coords", "porter_station",
                "is_current_craft_gratitude"
            })
            {
                bool unusedLegacy = name == "events_json";
                rows.Add(Rule(name, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    true, unusedLegacy ? StateFieldDisposition.ReadOnlySource : StateFieldDisposition.InstallAuthoritative,
                    StateFieldAnchor.RecordMember, name,
                    "internal static bool TryCapture(", " " + name + ";",
                    unusedLegacy ? string.Empty : "internal static bool TryValidateForInstall(",
                    SerializableWgoBoundaryFile,
                    "Graveyard Keeper Decompiled/Assembly-CSharp/SerializableWGO.cs",
                    SerializableWgoBoundaryFile));
            }
            return rows.ToArray();
        }
    }
}
