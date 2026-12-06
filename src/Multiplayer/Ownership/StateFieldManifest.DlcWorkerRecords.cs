using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        public const string TavernRecordPayloadId = "native-tavern-engine";
        public const string TavernLockRecordPayloadId = "native-tavern-lock";
        public const string RefugeeCampRecordPayloadId = "native-refugee-camp";
        public const string RefugeeRecordPayloadId = "native-refugee";
        public const string RefugeeInfoRecordPayloadId = "native-refugee-info";
        public const string WorkerRegistryRecordPayloadId = "native-worker-registry";
        public const string WorkerRecordPayloadId = "native-worker";

        private const string DlcWorkerBoundaryFile = "Multiplayer/Ownership/DlcWorkerRecordStateBoundary.cs";

        private static PayloadDefinition[] CreateDlcWorkerRecordPayloads()
        {
            return new[]
            {
                DlcWorkerPayload(TavernRecordPayloadId, "PlayersTavernEngine", "PlayersTavernEngine.cs",
                    "CaptureTavernEngine(", "Multiplayer/Progression/DLCSync.cs", "Multiplayer/Progression/TavernSnapshotState.cs",
                    new[] { "TAVERN_VISITORS", "ITEMS_SELLING_IN_TAVERN", "available_idle_points", "visitors_unique_ids", "locks", "visitors_temporarily_removed" },
                    new[] { new StateFieldIgnoredMember("visitors", "Nonserialized live WGO cache; native Init resolves it from admitted visitor identities, never from saved object references.") }),
                DlcWorkerPayload(TavernLockRecordPayloadId, "PlayersTavernEngine.GDPointLock", "PlayersTavernEngine.cs",
                    "CaptureTavernEngine(", "Multiplayer/Progression/DLCSync.cs", "Multiplayer/Progression/TavernSnapshotState.cs",
                    new[] { "num", "locker_unique_id" },
                    new[] { new StateFieldIgnoredMember("_locker", "Private non-Unity-serialized lazy WGO cache; native getter derives it from locker_unique_id.") }),
                DlcWorkerPayload(RefugeeCampRecordPayloadId, "RefugeeCampData", "DLCRefugees/RefugeeCampData.cs",
                    "CaptureRefugeeCamp(", "Multiplayer/Progression/DLCSync.cs", "Multiplayer/Progression/RefugeeSnapshotState.cs",
                    new[] { "is_camp_living", "camp_was_started_at_once", "active_refugee_list", "camp_music", "camp_music_alarich", "refugee_already_spawned_list", "refugee_to_spawn_ordered_list" }),
                DlcWorkerPayload(RefugeeRecordPayloadId, "Refugee", "DLCRefugees/Refugee.cs",
                    "CaptureRefugeeCamp(", "Multiplayer/Progression/DLCSync.cs", "Multiplayer/Progression/RefugeeSnapshotState.cs",
                    new[] { "_unique_id", "_home_gd_point_tag" },
                    new[] { new StateFieldIgnoredMember("_world_game_object", "Nonserialized WGO cache; native Refugee.Init resolves only the admitted unique identity.") }),
                DlcWorkerPayload(RefugeeInfoRecordPayloadId, "RefugeeInfo", "DLCRefugees/RefugeeInfo.cs",
                    "CaptureRefugeeCamp(", "Multiplayer/Progression/DLCSync.cs", "Multiplayer/Progression/RefugeeSnapshotState.cs",
                    new[] { "obj_id", "custom_tag" }),
                DlcWorkerPayload(WorkerRegistryRecordPayloadId, "SavedWorkersList", "SavedWorkersList.cs",
                    "public static bool TryCreate(", "Multiplayer/World/WorkerSync.cs", "Multiplayer/World/WorkerSync.cs",
                    new[] { "_workers", "last_unique_id" }),
                DlcWorkerPayload(WorkerRecordPayloadId, "Worker", "Worker.cs",
                    "public static bool TryCreate(", "Multiplayer/World/WorkerSync.cs", "Multiplayer/World/WorkerSync.cs",
                    new[] { "id", "worker_unique_id", "_force_worker_k", "_forced_worker_k", "_wgo_unique_id" },
                    new[] {
                        new StateFieldIgnoredMember("_definition", "Private non-Unity-serialized definition cache; looked up locally by the admitted worker id."),
                        new StateFieldIgnoredMember("_worker_wgo", "Private non-Unity-serialized live WGO cache; resolved locally from the admitted world identity.") })
            };
        }

        private static PayloadDefinition DlcWorkerPayload(string id, string type, string nativeFile,
            string capture, string captureFile, string installFile, string[] names,
            StateFieldIgnoredMember[] ignored = null)
        {
            return new PayloadDefinition
            {
                Id = id, MemberTypeName = type, PrimaryFile = DlcWorkerBoundaryFile,
                RequiresMemberCoverage = false, IgnoredMembers = ignored ?? new StateFieldIgnoredMember[0],
                RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                BuildRules = () =>
                {
                    var rules = new List<StateFieldRule>();
                    foreach (string name in names)
                    {
                        bool fullSaveOnly = name == "TAVERN_VISITORS" || name == "ITEMS_SELLING_IN_TAVERN";
                        // These private fields are not in native Unity saves;
                        // the mod's worker wire codec explicitly persists them.
                        bool workerWireOnly = id == WorkerRecordPayloadId &&
                            (name == "_force_worker_k" || name == "_forced_worker_k");
                        string codec = workerWireOnly ? (name == "_force_worker_k"
                            ? "writer.Write(entry.ForceK ? (byte)1 : (byte)0);"
                            : "writer.Write(entry.ForcedK);") : " " + name;
                        rules.Add(Rule(name, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                            StateFieldDisposition.InstallAuthoritative, StateFieldAnchor.RecordMember, name,
                            fullSaveOnly ? "NativeInstanceBoundary_Prefix(" : capture, codec,
                            fullSaveOnly ? "PrepareAfterLoad_Prefix(" : installFile.EndsWith("WorkerSync.cs", StringComparison.Ordinal) ? "save.workers = replacement;" : "internal static bool TryApply(",
                            fullSaveOnly ? "Patches/Saves/CampaignSaveManifestPatches.cs" : captureFile,
                            workerWireOnly ? "Multiplayer/World/WorkerRegistryCodec.cs" :
                                "Graveyard Keeper Decompiled/Assembly-CSharp/" + nativeFile,
                            fullSaveOnly ? "Patches/Saves/CampaignSaveManifestPatches.cs" : installFile));
                    }
                    return rules.ToArray();
                }
            };
        }

        private static void ValidateDlcWorkerRecordAnchor(string payload, StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            string[] names;
            switch (payload)
            {
                case TavernRecordPayloadId: names = new[] { "TAVERN_VISITORS", "ITEMS_SELLING_IN_TAVERN", "available_idle_points", "visitors_unique_ids", "locks", "visitors_temporarily_removed" }; break;
                case TavernLockRecordPayloadId: names = new[] { "num", "locker_unique_id" }; break;
                case RefugeeCampRecordPayloadId: names = new[] { "is_camp_living", "camp_was_started_at_once", "active_refugee_list", "camp_music", "camp_music_alarich", "refugee_already_spawned_list", "refugee_to_spawn_ordered_list" }; break;
                case RefugeeRecordPayloadId: names = new[] { "_unique_id", "_home_gd_point_tag" }; break;
                case RefugeeInfoRecordPayloadId: names = new[] { "obj_id", "custom_tag" }; break;
                case WorkerRegistryRecordPayloadId: names = new[] { "_workers", "last_unique_id" }; break;
                case WorkerRecordPayloadId: names = new[] { "id", "worker_unique_id", "_force_worker_k", "_forced_worker_k", "_wgo_unique_id" }; break;
                default: return;
            }
            if (Array.IndexOf(names, rule.FieldName) < 0)
                diagnostics.Add(Create(StateFieldDiagnosticCode.UnresolvedAnchor, payload, rule.FieldName,
                    "the field is outside the native DLC/worker record vocabulary"));
            else if (rule.Ownership != StateOwnershipKind.Campaign)
                diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                    "DLC and worker backing fields belong to the shared campaign"));
        }
    }
}
