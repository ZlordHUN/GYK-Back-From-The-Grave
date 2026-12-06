using System;
using System.Collections.Generic;
using System.Globalization;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's campaign state that the scene write appliers change (decisions 90 and CS). The game implements it on the
    /// host's own save, and each method calls the same native method the node calls, so the existing TechSync and snapshot
    /// lanes carry the change to every machine. The tests supply a fake that records the calls.
    /// </summary>
    internal interface ISceneWriteCampaign
    {
        /// <summary>GameSave.UnlockPhrase on the host's save.</summary>
        void UnlockPhrase(string phrase);

        /// <summary>GameSave.UnlockCraft on the host's save.</summary>
        void UnlockCraft(string craftId);

        /// <summary>GameSave.UnlockTech on the host's save (the campaign part; the dialog stays on the runner).</summary>
        void UnlockTech(string techId);

        /// <summary>GameSave.UnlockTechBranch on the host's save.</summary>
        void UnlockTechBranch(int branchId);

        /// <summary>GameSave.AddPhraseToBlackList on the host's save.</summary>
        void AddPhraseToBlackList(string phrase);

        /// <summary>The blacklist removal of Flow_AddPhraseToBlacklist, through its helper (StoryFlowSharedWrites.RemoveBlacklistedPhrase).</summary>
        void RemovePhraseFromBlackList(string phrase);

        /// <summary>The one-time craft list add of Flow_RevealCrafth, through its helper (StoryFlowSharedWrites.OneTimeCraftsForWrite).</summary>
        void AddOneTimeCraft(string craftId);

        /// <summary>GameSave.LockCraft on the host's save (Flow_LockCraft). The craft leaves the unlocked list; the tech snapshot carries it.</summary>
        void LockCraft(string craftId);

        /// <summary>
        /// GameSave.locked_crafts on the host's save already holds this craft ID (the list Flow_LockCraftList adds to). False when it does
        /// not, and when no game runs.
        /// </summary>
        bool IsCraftLockedForever(string craftId);

        /// <summary>
        /// GameSave.LockCraftForever on the host's save (Flow_LockCraftList, one call per id). The tech snapshot carries locked_crafts. False,
        /// with no change, when no game runs.
        /// </summary>
        bool TryLockCraftForever(string craftId);

        /// <summary>
        /// GameSave.has_global_craft_control on the host's save, then the tech sync mark (Flow_EnableGlobalCraftControl). The tech
        /// snapshot carries the flag to every member (note CU). False, with no change, when no game is running.
        /// </summary>
        bool TrySetGlobalCraftControl(bool enabled);
        /// <summary>
        /// RefugeesCampEngine.instance.SetCampMusic on the host's camp, with the RefugeeCampMusic name the node holds (Flow_CampMusic).
        /// False, with no change, when the camp cannot take the write.
        /// </summary>
        bool TrySetCampMusic(string musicName);

        /// <summary>
        /// Flow_UpdateRefugeeHappiness' native call on the host's camp: RefugeesCampEngine.UpdateRefugeeCampValues with the delta and
        /// the mode. False when no camp runs, so nothing is changed.
        /// </summary>
        bool TryUpdateRefugeeHappiness(float delta, string modeName);

        /// <summary>
        /// FLow_RemoveNPCFromKnownNPCList's native call on the host: KnownNPCList.RemoveNPC for a record the host holds. False when the
        /// host holds no such record, so nothing is changed.
        /// </summary>
        bool TryRemoveKnownNpc(string npcId);

        /// <summary>
        /// Flow_StartCampLive's lasting part on the host's camp data: is_camp_living and camp_was_started_at_once. The runner's
        /// camp_is_live parameter is the runner's own state and is not written here. False when no camp runs.
        /// </summary>
        bool TrySetCampLive();

        /// <summary>
        /// Flow_TavernEngineAddGDPoint's native call on the host's tavern engine: AddGDPoint for the one GD point with this tag. False,
        /// with no change, when no game runs, the tag does not resolve to one point, or the engine does not add it.
        /// </summary>
        bool TryAddTavernGDPoint(string gdTag);

        /// <summary>
        /// Flow_TavernEngineRemoveVisitors' native call on the host's tavern engine: TemporarilyRemoveVisitors (placeBack false) or
        /// PlaceVisitorsBackAfterEvent (placeBack true). The host's own announce is suppressed for this call; the applier sends the
        /// notice itself. False, with no change, when no game runs.
        /// </summary>
        bool TryMoveTavernVisitors(bool placeBack);

        /// <summary>
        /// Flow_TavernEventSpawnVisitors' whole native body on the host: the visitor and viewer spawns of the named event definition,
        /// each with its flags (visitors is_in_event; viewers is_in_event and is_custom_anim). Returns the spawned objects. False, with
        /// no spawn, when no game runs, the definition does not resolve, or the spawn would exceed the notice bound.
        /// </summary>
        bool TrySpawnTavernVisitors(string eventName, System.Collections.Generic.List<TavernEventNoticeWire.Entry> spawned);

        /// <summary>
        /// Sends the host's tavern event notice to every admitted member except <paramref name="exceptSteamId"/> (0 excludes nobody).
        /// False when the record cannot be encoded or no session runs; the caller treats that as an unsent change.
        /// </summary>
        bool TryAnnounceTavernEvent(byte operation, ulong exceptSteamId, System.Collections.Generic.IList<TavernEventNoticeWire.Entry> entries);
    }

    /// <summary>
    /// The host's world objects for the parameter families (decision CS, note CS). The game implements it on the host's loaded
    /// objects: each method resolves the object by its shared identity (WGORegistry.TryGet on the unique ID) and calls the same
    /// native method the node calls. It returns false, before any change, when the object does not resolve on the host.
    /// </summary>
    internal interface ISceneWriteWorldObjects
    {
        /// <summary>WorldGameObject.SetParam(name, value) on the host's object with this shared identity.</summary>
        bool TrySetParam(long objectId, string name, float value);

        /// <summary>WorldGameObject.AddToParams(name, value) on the host's object with this shared identity.</summary>
        bool TryAddToParams(long objectId, string name, float value);

        /// <summary>
        /// WorldGameObject.custom_tag on the host's object with this shared identity (Flow_SetCustomTag). The WGO snapshot carries the
        /// tag to members: their restore copies it (SerializableWGO.ToWGO). False, with no change, when the object does not resolve.
        /// </summary>
        bool TrySetCustomTag(long objectId, string tag);

        /// <summary>
        /// transform.localScale on the host's object with this shared identity (Flow_SetWGOScale). The WGO snapshot carries the scale
        /// (WgoStateSchema "scale"), so members restore it. False, with no change, when the object does not resolve.
        /// </summary>
        bool TrySetScale(long objectId, float x, float y, float z);

        /// <summary>
        /// hp.DecHP(amount) and then the character's OnWasDamaged for the direction, on the host's shared object (Flow_DoDamageToWGO).
        /// The hit points reach members through the hit point lane (CombatSyncPatches, WgoHpChange). False, with no change, when the
        /// object is dead, has no hit points, or does not resolve.
        /// </summary>
        bool TryDamage(long objectId, float amount, string direction);

        /// <summary>
        /// The native timers of Flow_ActivateSpawners on the host, for the spawners with this custom tag (the same timers and spacing
        /// as the node). False, with no change, when no spawner has the tag or one is a tutorial spawner, which its own lane owns.
        /// </summary>
        bool TryActivateSpawnersByTag(string tag);

        /// <summary>
        /// WorldMap.TryRemoveStackedChurchVisitors on the host (Flow_TryRemoveStackedChurchVisitors): the host's own visitors, by its own
        /// positions and movement. The removals reach members through the destroy lane, as the node's own destroys do.
        /// </summary>
        bool TryRemoveStackedChurchVisitors();
        /// <summary>The chunk's always_active field on the host's object with this shared identity (Flow_AlwaysEnableChunk).</summary>
        bool TrySetAlwaysEnable(long objectId, bool enable);

        /// <summary>
        /// WorldGameObject.DestroyMe on the host's object with this shared identity (Flow_DestroyWGO and Flow_DestroyWGOIfNotNull).
        /// False, with no change, when the object does not resolve on the host.
        /// </summary>
        bool TryDestroy(long objectId);

        /// <summary>
        /// WorldGameObject.ReplaceWithObject(objId, false, -1) and then Redraw(false, false, false), on the host's object with this
        /// shared identity (Flow_ChangeWGO, as the node runs them). False, with no change, when the object does not resolve.
        /// </summary>
        bool TryReplace(long objectId, string objId);

        /// <summary>
        /// The object Flow_SpawnWGO creates on the host, at the point the request names: GS.Spawn(objId, point, customTag). Returns
        /// the new object's shared identity, and records the sender as the object's origin for the settled broadcast (SpawnSync).
        /// False, with no change, when the native call cannot create the object.
        /// </summary>
        bool TrySpawn(SceneWriteSpawnCall call, out long uniqueId);

        /// <summary>
        /// The refugee spawn of Refugees.Flow_SpawnNextRefugee (<paramref name="fromCraft"/> false, with <paramref name="homeTag"/>) or of
        /// Refugees.Flow_SpawnNextRefugeeFromCraft, on the host's camp. The host's queue head must be the one the guest named (its
        /// object ID and custom tag); the native call pops it once and spawns the canonical refugee at (x, y, z). False, with no
        /// change, when the head differs or the call cannot create the object.
        /// </summary>
        bool TrySpawnNextRefugee(string headObjId, string headTag, string homeTag, bool fromCraft, float x, float y, float z,
            out long uniqueId);

        /// <summary>
        /// Flow_SetDurabilityFoItems on the host's object with this shared identity: the durability of its GraveStone and GraveFence
        /// items. False, with no change, when the object does not resolve.
        /// </summary>
        bool TrySetGraveDurability(long objectId, float durability);

        /// <summary>
        /// Flow_ProcessMerchantTraiding's pallet removal on the host's object with this shared identity: the items the node sells
        /// (box_vegetables_silver, box_vegetables_gold, box_goods) are removed. False, with no change, when the object does not
        /// resolve or the host's sold count differs from <paramref name="soldCount"/>.
        /// </summary>
        bool TryRemoveMerchantSold(long objectId, int soldCount);

        /// <summary>
        /// True when the host's object with this shared identity is one that Flow_TavernWGOsClear removes: the host's own lookup of one
        /// of the node's eight shapes (<see cref="SceneWriteFamilyAppliers.TavernClearShapes"/>) finds it.
        /// </summary>
        bool IsTavernClearTarget(long objectId);

        /// <summary>
        /// True when the host's object with this shared identity is one Flow_DestroyWGOsListIfNotNull removes from a tavern event: it is
        /// admitted (not a player character's), and its custom tag is one of the reviewed event tags (SceneWriteFamilyAppliers.EventVisitorTags).
        /// </summary>
        bool IsEventVisitorTarget(long objectId);

        /// <summary>WorldGameObject.AddInteractionEvent(eventId) on the host's object with this shared identity.</summary>
        bool TryAddInteractionEvent(long objectId, string eventId);

        /// <summary>The object ID (WorldGameObject.obj_id) of the host's object with this shared identity. False when it does not resolve.</summary>
        bool TryReadObjId(long objectId, out string objId);

        /// <summary>
        /// The removal of Flow_RemoveInteractionEvent on the host's object with this shared identity: the same list removal, the
        /// host's announcement of it, then the bubble redraw. False, with no change, when the object does not resolve.
        /// </summary>
        bool TryRemoveInteractionEvent(long objectId, string eventId);

        /// <summary>
        /// The GD point with this tag, resolved on the host to one point: its GameObject is set active or inactive through the
        /// same native path the node takes, and an enable runs the node's sorting. False, with no change, when it does not resolve.
        /// </summary>
        bool TrySetGDPointActive(string gdTag, bool enable);

        /// <summary>
        /// WorldGameObject.TeleportToGDPoint(gdTag, dontMoveCamera) on the host's object with this shared identity (Flow_TeleportWGOToGDPoint,
        /// an NPC or a world object). The host's cutscene actor registration is skipped for this call (note DC). False, with no change,
        /// when the object or the point does not resolve on the host.
        /// </summary>
        bool TryTeleportToGDPoint(long objectId, string gdTag, bool dontMoveCamera);

        /// <summary>True when a walk lease (a story walk or a schedule walk) is held on this NPC by any machine (Flow_StopAnyMovement).</summary>
        bool IsWalkLeased(long objectId);

        /// <summary>
        /// Flow_AddItemToWGO on the host's object: AddToInventory of the item the request names (its ID and count, a plain item).
        /// Returns the native result. False, with no change, when the object does not resolve or the native add refuses it.
        /// </summary>
        bool TryAddItem(long objectId, string itemId, int count);

        /// <summary>The count of the item the object holds, as the native removal counts it (GetTotalCount, bags included). False when the object does not resolve.</summary>
        bool TryHeldCount(long objectId, string itemId, out int held);

        /// <summary>
        /// Flow_RemoveItemFromInventory on the host's object: the removal of the named count of the item, from the object's own
        /// inventory. The applier checks the held count before this call. False, with no change, when the object does not resolve
        /// or the native removal refuses it.
        /// </summary>
        bool TryRemoveItem(long objectId, string itemId, int count);

        /// <summary>
        /// Flow_ClearWGOInventory on the host's object: the object's inventory list is cleared, then the object is redrawn (the
        /// node's own order). False, with no change, when the object does not resolve.
        /// </summary>
        bool TryClearInventory(long objectId);

        /// <summary>Flow_SetVariationByIndex on the host's object: WorldGameObject.SetVariationByIndex(index). False when it does not resolve.</summary>
        bool TrySetVariation(long objectId, int index);

        /// <summary>The movement stop of Flow_StopAnyMovement on the host's NPC with this shared identity. False when it does not resolve.</summary>
        bool TryStopMovement(long objectId);

        /// <summary>Flow_PlaceRoadForTent's native call on the host's tent: PlaceRoadAndAuxiliaryForTent. False when the object is not a tent.</summary>
        bool TryPlaceRoadForTent(long tentId);

        /// <summary>Refugees.Flow_AddPlaceItemsToTent's native call on the host's tent: AddItemsOnTentAppear. False when the object is not a tent.</summary>
        bool TryAddPlaceItemsToTent(long tentId);
    }

    /// <summary>
    /// The game's data that the appliers validate a request-sourced value against. A literal value the host's own node index
    /// lists is the game's own and is not checked here.
    /// </summary>
    internal interface ISceneWriteGameData
    {
        /// <summary>A craft ID that a CraftDefinition or an ObjectCraftDefinition holds (the lookup Flow_RevealCrafth makes).</summary>
        bool IsCraftId(string craftId);

        /// <summary>A tech ID that GameBalance holds as a TechDefinition (the lookup GameSave.UnlockTech makes).</summary>
        bool IsTechId(string techId);

        /// <summary>A branch ID that GameBalance.tech_branches_data holds (the lookup GameSave.UnlockTechBranch makes).</summary>
        bool IsTechBranchId(int branchId);

        /// <summary>An item ID that GameBalance holds as an ItemDefinition (the lookup the Item constructor makes).</summary>
        bool IsItemId(string itemId);

        /// <summary>The stack size of the item's definition (ItemDefinition.stack_count). False when the ID is not an item.</summary>
        bool TryItemStackCount(string itemId, out int stackCount);

        /// <summary>An object ID that GameBalance holds as an ObjectDefinition (the lookup WorldGameObject.SetObject makes).</summary>
        bool IsObjectId(string objId);

        /// <summary>
        /// The idle point prefix the game gives an IdlePointPrefix name (GDPoint.GetIdlePrefix), for a name other than None. The name is
        /// the enum's own text, as the node index and the wire carry it.
        /// </summary>
        bool TryIdlePrefix(string enumName, out string prefix);

        /// <summary>
        /// The stage IDs of an object ID (WorldGameObjectExtensions.GetStagesOfWGO, the list Flow_DestroyWGOOrStages falls back to). False
        /// when the ID has none.
        /// </summary>
        bool TryStagesOf(string objId, out string[] stages);

        /// <summary>
        /// The idle point name the game's own parser reads (GDPoint.TryParseIdlePointTag): a known prefix, then a whole number. Returns
        /// the number when it does.
        /// </summary>
        bool TryParseIdlePointName(string name, out int index);
    }

    /// <summary>
    /// The host's stock objects and GD points for the stock and idle point families (note d-cov5g1). The game implements it on the
    /// host's loaded objects. Each lookup is the one the native node makes; a write is one native call.
    /// </summary>
    internal interface ISceneWriteStockWorld
    {
        /// <summary>
        /// The NPC placement of Flow_RemoveNPCToStock and Flow_SpawnNPCFromStock on the host's object with this shared identity: the host's
        /// canonical placement at the GD point with this tag (position, active state and the arrival's observers), then the broadcast of
        /// that placement to the members. <paramref name="activate"/> sets the object active first (the spawn's SetActive(true)). False,
        /// with no change, when the object or the point does not resolve on the host.
        /// </summary>
        bool TryPlaceAtGDPoint(long objectId, string gdTag, bool activate);

        /// <summary>
        /// True when the host's own lookup of the node resolves to the object with this shared identity: the custom tag lookup when a tag
        /// is named, otherwise the first object with the object ID (the lookups of Flow_SpawnNPCFromStock and Flow_FreeAllIdlePoints).
        /// </summary>
        bool IsStockLookupMatch(long objectId, string customTag, string objId);

        /// <summary>The object's custom tag on the host, for a player-free object that resolves. False when it does not resolve.</summary>
        bool TryReadCustomTag(long objectId, out string customTag);

        /// <summary>The object's parameter as the node reads it (WorldGameObject.GetParam, with no default). False when it does not resolve.</summary>
        bool TryReadParam(long objectId, string name, out float value);

        /// <summary>The object's current GD point tag (WorldGameObject.cur_gd_point), read before a change that frees it.</summary>
        bool TryReadCurGDPoint(long objectId, out string tag);
    }

    /// <summary>
    /// The validated arguments of one spawn (Flow_SpawnWGO, note DE): the object ID, the custom tag and the point's coordinates.
    /// The origin is the authenticated sender, never a wire value.
    /// </summary>
    internal sealed class SceneWriteSpawnCall
    {
        public string ObjId { get; set; }
        public string CustomTag { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public ulong OriginSteamId { get; set; }
    }

    /// <summary>
    /// The values of one request for one applier: each parameter name is read from the host's node index when the node lists it
    /// as a literal, and otherwise from the request's computed literal of that name. Both are the same text when the policy
    /// accepted the request, so the applier reads the node's own value first.
    /// </summary>
    internal sealed class SceneWriteValues
    {
        private readonly SceneWriteRequest request;
        private readonly SceneWriteLiteral[] nodeLiterals;

        public SceneWriteValues(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals)
        {
            this.request = request ?? throw new ArgumentNullException(nameof(request));
            this.nodeLiterals = nodeLiterals ?? new SceneWriteLiteral[0];
        }

        /// <summary>True when the name has a value. <paramref name="fromNode"/> is true for a literal the node index lists.</summary>
        public bool TryGet(string name, out string value, out bool fromNode)
        {
            value = null;
            fromNode = false;
            foreach (SceneWriteLiteral literal in nodeLiterals)
            {
                if (literal != null && literal.Name == name)
                {
                    value = literal.Value;
                    fromNode = true;
                    return value != null;
                }
            }

            if (request.Literals != null)
            {
                foreach (SceneWriteLiteral literal in request.Literals)
                {
                    if (literal != null && literal.Name == name)
                    {
                        value = literal.Value;
                        return value != null;
                    }
                }
            }

            return false;
        }

        /// <summary>A non-empty text value, and whether the node index gave it.</summary>
        public bool TryText(string name, out string text, out bool fromNode)
        {
            return TryGet(name, out text, out fromNode) && text.Length > 0;
        }

        /// <summary>A flag written as true or false. Any other text is no flag.</summary>
        public bool TryFlag(string name, out bool flag)
        {
            flag = false;
            if (!TryGet(name, out string text, out _))
                return false;
            if (text == "true")
            {
                flag = true;
                return true;
            }

            if (text == "false")
                return true;
            return false;
        }

        /// <summary>An integer written in the invariant culture.</summary>
        public bool TryInt(string name, out int number, out bool fromNode)
        {
            number = 0;
            return TryGet(name, out string text, out fromNode) &&
                int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
        }
    }

    /// <summary>
    /// One scene.write:v1 applier for one node kind whose body needs the request itself (its authenticated sender, for an exception
    /// in a notice) as well as its values.
    /// </summary>
    internal sealed class SceneWriteRequestApplier : ISceneWriteApplier
    {
        private readonly Func<SceneWriteRequest, SceneWriteValues, byte> body;

        public SceneWriteRequestApplier(string kind, string[] computedNames, Func<SceneWriteRequest, SceneWriteValues, byte> body)
        {
            if (string.IsNullOrEmpty(kind))
                throw new ArgumentException("A kind is required.", nameof(kind));
            Kind = kind;
            ComputedNames = computedNames ?? new string[0];
            this.body = body ?? throw new ArgumentNullException(nameof(body));
        }

        public string Kind { get; }

        public string[] ComputedNames { get; }

        public byte Apply(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target)
        {
            if (request == null)
                return SceneWriteWire.ApplierRefusedCode;
            return body(request, new SceneWriteValues(request, nodeLiterals));
        }
    }

    /// <summary>
    /// One scene.write:v1 applier for one node kind whose write names a target object. Its body also receives the target the
    /// policy admitted: the host's object with that shared identity, never a player character's (the policy refuses those).
    /// </summary>
    internal sealed class SceneWriteTargetedApplier : ISceneWriteApplier
    {
        private readonly Func<SceneWriteValues, SceneWriteTarget, byte> body;

        public SceneWriteTargetedApplier(string kind, string[] computedNames, Func<SceneWriteValues, SceneWriteTarget, byte> body)
        {
            if (string.IsNullOrEmpty(kind))
                throw new ArgumentException("A kind is required.", nameof(kind));
            Kind = kind;
            ComputedNames = computedNames ?? new string[0];
            this.body = body ?? throw new ArgumentNullException(nameof(body));
        }

        public string Kind { get; }

        public string[] ComputedNames { get; }

        public byte Apply(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target)
        {
            if (request == null)
                return SceneWriteWire.ApplierRefusedCode;
            return body(new SceneWriteValues(request, nodeLiterals), target);
        }
    }

    /// <summary>One scene.write:v1 applier for one node kind: the names it reads from the request and its body.</summary>
    internal sealed class SceneWriteFamilyApplier : ISceneWriteApplier
    {
        private readonly Func<SceneWriteValues, byte> body;

        public SceneWriteFamilyApplier(string kind, string[] computedNames, Func<SceneWriteValues, byte> body)
        {
            if (string.IsNullOrEmpty(kind))
                throw new ArgumentException("A kind is required.", nameof(kind));
            Kind = kind;
            ComputedNames = computedNames ?? new string[0];
            this.body = body ?? throw new ArgumentNullException(nameof(body));
        }

        public string Kind { get; }

        public string[] ComputedNames { get; }

        public byte Apply(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target)
        {
            if (request == null)
                return SceneWriteWire.ApplierRefusedCode;
            return body(new SceneWriteValues(request, nodeLiterals));
        }
    }

    /// <summary>
    /// One scene.write:v1 applier for one node kind whose write names a bounded list of objects (note d-cov5b2). Its body receives the
    /// admitted targets as a whole. A single target arrives as a one-item list.
    /// </summary>
    internal sealed class SceneWriteTargetsApplier : ISceneWriteTargetsApplier
    {
        private readonly Func<SceneWriteValues, SceneWriteTarget[], byte> body;

        public SceneWriteTargetsApplier(string kind, string[] computedNames, Func<SceneWriteValues, SceneWriteTarget[], byte> body)
        {
            if (string.IsNullOrEmpty(kind))
                throw new ArgumentException("A kind is required.", nameof(kind));
            Kind = kind;
            ComputedNames = computedNames ?? new string[0];
            this.body = body ?? throw new ArgumentNullException(nameof(body));
        }

        public string Kind { get; }

        public string[] ComputedNames { get; }

        public byte Apply(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target)
        {
            if (request == null)
                return SceneWriteWire.ApplierRefusedCode;
            return ApplyTargets(request, nodeLiterals, target == null ? new SceneWriteTarget[0] : new[] { target });
        }

        public byte ApplyTargets(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget[] targets)
        {
            if (request == null)
                return SceneWriteWire.ApplierRefusedCode;
            return body(new SceneWriteValues(request, nodeLiterals), targets ?? new SceneWriteTarget[0]);
        }
    }

    /// <summary>
    /// The applier families of scene.write:v1 whose campaign part is shared (decision CS, note CS). Each applier refuses
    /// before it changes anything: a missing value, a value the game's data does not hold, or a flag that says the native
    /// write would not have run. Its state change is one call to the native method, through <see cref="ISceneWriteCampaign"/>.
    /// Nothing here touches the host's own character (decision 90), and no save format changes.
    /// </summary>
    internal static class SceneWriteFamilyAppliers
    {
        public const string UnlockPhraseKind = "Flow_UnlockPhrase";
        public const string UnlockCraftKind = "Flow_UnlockCraft";
        public const string UnlockTechKind = "Flow_UnlockTech";
        public const string UnlockTechBranchKind = "Flow_UnlockTechBranch";
        public const string BlackListPhraseKind = "Flow_BlackListPhrase";
        public const string AddPhraseToBlacklistKind = "Flow_AddPhraseToBlacklist";
        public const string RevealCrafthKind = "Flow_RevealCrafth";
        public const string CampMusicKind = "Flow_CampMusic";

        /// <summary>Flow_LockCraft: GameSave.LockCraft on the host's save, for a craft the game's data holds.</summary>
        public const string LockCraftKind = "Flow_LockCraft";

        /// <summary>Flow_LockCraftList: GameSave.LockCraftForever on the host's save for each id of the host's own node list.</summary>
        public const string LockCraftListKind = SceneWriteCraftLists.LockCraftListKind;

        /// <summary>Flow_EnableGlobalCraftControl: the host's global craft control flag, one boolean.</summary>
        public const string EnableGlobalCraftControlKind = "Flow_EnableGlobalCraftControl";

        /// <summary>
        /// The RefugeeCampMusic names Flow_CampMusic may write (the enum's members, by name, as the node index formats an enum literal).
        /// A computed name outside this list is refused; the game side maps each name to its member.
        /// </summary>
        public static readonly string[] CampMusicNames = { "Default", "Sad", "Happy" };

        /// <summary>True for exactly one RefugeeCampMusic member name (ordinal, no trimming).</summary>
        public static bool IsCampMusicName(string name)
        {
            return !string.IsNullOrEmpty(name) && Array.IndexOf(CampMusicNames, name) >= 0;
        }

        /// <summary>
        /// The shape a computed phrase ID must have: 1 through the wire's value bound of printable characters, with no
        /// whitespace, no control character and no colon or star (the separators the wire reserves for names and events).
        /// A phrase that no tech lists is still a valid story phrase, so the shape is the only check on a computed phrase.
        /// </summary>
        public static bool IsPhraseShape(string phrase)
        {
            if (string.IsNullOrEmpty(phrase) || phrase.Length > SceneWriteWire.MaximumLiteralValueBytes)
                return false;
            foreach (char c in phrase)
            {
                if (c <= ' ' || c >= 0x7F || c == ':' || c == '*')
                    return false;
            }

            return true;
        }

        /// <summary>Flow_SetWGOParam: WorldGameObject.SetParam on the target.</summary>
        public const string SetWGOParamKind = "Flow_SetWGOParam";

        /// <summary>Flow_AddWGOParam: WorldGameObject.AddToParams on the target.</summary>
        public const string AddWGOParamKind = "Flow_AddWGOParam";

        /// <summary>Flow_SetCustomTag: the node's custom_tag input, written to the admitted object (d-cov5i).</summary>
        public const string SetCustomTagKind = "Flow_SetCustomTag";

        /// <summary>The literal port of Flow_SetCustomTag.</summary>
        public const string CustomTagPort = "custom_tag";

        /// <summary>The longest custom tag a computed request may carry. A chosen bound; the shipped tags are far shorter.</summary>
        public const int MaximumCustomTagLength = 64;

        /// <summary>
        /// The largest magnitude a computed parameter value may have. The game sets no narrower range for a parameter; this bound
        /// keeps a request from writing a non-finite or extreme number. A literal the node index lists is the game's own value.
        /// </summary>
        public const float MaximumComputedParamMagnitude = 1000000000f;

        /// <summary>
        /// The shape a computed parameter name must have: 1 to the wire's value bound of ASCII letters, digits and underscores.
        /// A name the node index lists is the game's own and is not checked here.
        /// </summary>
        public static bool IsParamNameShape(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > SceneWriteWire.MaximumLiteralValueBytes)
                return false;
            foreach (char c in name)
            {
                bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                bool digit = c >= '0' && c <= '9';
                if (!letter && !digit && c != '_')
                    return false;
            }

            return true;
        }

        /// <summary>A finite number whose magnitude is within <see cref="MaximumComputedParamMagnitude"/>.</summary>
        public static bool IsParamValueInRange(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && Math.Abs(value) <= MaximumComputedParamMagnitude;
        }

        /// <summary>
        /// Registers the two parameter families (Flow_SetWGOParam and Flow_AddWGOParam). Each applier needs a target object: it
        /// refuses when none is named. The name and the value come from the node index when it lists them as literals, and
        /// otherwise from the request and are validated here. False when the registry refuses one, or an argument is missing.
        /// </summary>
        public static bool RegisterWorldParams(SceneWriteApplierRegistry registry, ISceneWriteWorldObjects world)
        {
            if (registry == null || world == null)
                return false;

            bool ok = true;
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(SetWGOParamKind, new[] { "Param name", "Value" },
                (v, target) => ApplyParam(v, target, world.TrySetParam)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(AddWGOParamKind, new[] { "Param name", "Value" },
                (v, target) => ApplyParam(v, target, world.TryAddToParams)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(SetCustomTagKind, new[] { CustomTagPort },
                (v, target) => ApplyCustomTag(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(RefugeeParamsKind, new string[0],
                (v, target) => ApplyRefugeeParams(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(SetWGOScaleKind, new[] { ScaleVectorName },
                (v, target) => ApplyScale(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(DoDamageToWGOKind, new[] { DamageName, DamageDirectionName },
                (v, target) => ApplyDamage(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(ActivateSpawnersKind, new[] { ActivateSpawnersTagName },
                v => ApplyActivateSpawners(v, world)));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(RemoveStackedChurchVisitorsKind, new string[0],
                v => world.TryRemoveStackedChurchVisitors() ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode));
            return ok;
        }

        /// <summary>Flow_SetWGOScale: the node's "Scale Vector" input, written to the admitted object's scale (slice d-cov5j).</summary>
        public const string SetWGOScaleKind = "Flow_SetWGOScale";

        /// <summary>The node's Vector3 input. A vector is no listed literal, so the guest sends it as "x,y,z" (see <see cref="FormatScale"/>).</summary>
        public const string ScaleVectorName = "Scale Vector";

        /// <summary>Flow_DoDamageToWGO: the node's damage input (a float, listed when it is a literal).</summary>
        public const string DoDamageToWGOKind = "Flow_DoDamageToWGO";

        /// <summary>The node's damage port.</summary>
        public const string DamageName = "damage";

        /// <summary>The node's "damaged from" port (a Direction, listed by its name).</summary>
        public const string DamageDirectionName = "damaged from";

        /// <summary>Flow_TryRemoveStackedChurchVisitors: no input; the host runs the native removal once.</summary>
        public const string RemoveStackedChurchVisitorsKind = "Flow_TryRemoveStackedChurchVisitors";

        /// <summary>Flow_ActivateSpawners: the node's custom tag input.</summary>
        public const string ActivateSpawnersKind = "Flow_ActivateSpawners";

        /// <summary>The node's custom tag port.</summary>
        public const string ActivateSpawnersTagName = "Custom tag";

        /// <summary>A scale component or a damage amount must be a finite number within the parameter bound (see <see cref="IsParamValueInRange"/>).</summary>
        public static string FormatScale(float x, float y, float z)
        {
            return string.Join(",", new[]
            {
                x.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                y.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                z.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            });
        }

        /// <summary>
        /// "x,y,z" with three finite components, each within the parameter bound. A request with another shape changes nothing.
        /// </summary>
        public static bool TryParseScale(string text, out float x, out float y, out float z)
        {
            x = y = z = 0f;
            if (string.IsNullOrEmpty(text) || text.Length > SceneWriteWire.MaximumLiteralValueBytes)
                return false;
            string[] parts = text.Split(',');
            if (parts.Length != 3)
                return false;
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var styles = System.Globalization.NumberStyles.Float;
            if (!float.TryParse(parts[0], styles, culture, out x) || !float.TryParse(parts[1], styles, culture, out y) ||
                !float.TryParse(parts[2], styles, culture, out z))
                return false;
            return IsParamValueInRange(x) && IsParamValueInRange(y) && IsParamValueInRange(z);
        }

        /// <summary>
        /// The members of the game's Direction enum, by name (the node index formats an enum literal by its name). The host maps a
        /// name to its member; a name outside this list is refused.
        /// </summary>
        public static readonly string[] DamageDirectionNames = { "None", "Right", "Up", "Left", "Down", "IgnoreDirection", "ToPlayer" };

        /// <summary>
        /// Flow_DoDamageToWGO's amount: at least 1 (the native node refuses less) and within the parameter bound.
        /// </summary>
        public static bool IsDamageAmount(float amount)
        {
            return amount >= 1f && IsParamValueInRange(amount);
        }

        /// <summary>Flow_SetWGOScale: the admitted host object takes the vector. No target, or a target the policy did not admit, changes nothing.</summary>
        private static byte ApplyScale(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet(ScaleVectorName, out string text, out _) || !TryParseScale(text, out float x, out float y, out float z))
                return SceneWriteWire.ApplierRefusedCode;
            return world.TrySetScale(target.ObjectId, x, y, z) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>
        /// Flow_DoDamageToWGO: the admitted shared object takes the damage once, from the host. The amount and the direction come from
        /// the node's literal when it lists them, otherwise from the request, and are checked here.
        /// </summary>
        private static byte ApplyDamage(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet(DamageName, out string amountText, out _) ||
                !float.TryParse(amountText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                    out float amount) || !IsDamageAmount(amount))
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet(DamageDirectionName, out string direction, out _) || !IsDirectionName(direction))
                return SceneWriteWire.ApplierRefusedCode;
            return world.TryDamage(target.ObjectId, amount, direction) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>A Direction member by its name only (a number is not a name the node index would list).</summary>
        public static bool IsDirectionName(string name)
        {
            return !string.IsNullOrEmpty(name) && Array.IndexOf(DamageDirectionNames, name) >= 0;
        }

        /// <summary>
        /// Flow_ActivateSpawners: the custom tag is the node's literal, or a computed tag of letters, digits and underscores. The host
        /// runs the node's own timers for the tag's spawners.
        /// </summary>
        private static byte ApplyActivateSpawners(SceneWriteValues v, ISceneWriteWorldObjects world)
        {
            if (!v.TryText(ActivateSpawnersTagName, out string tag, out bool fromNode) || (!fromNode && !IsCustomTagShape(tag)))
                return SceneWriteWire.ApplierRefusedCode;
            return world.TryActivateSpawnersByTag(tag) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>Flow_RefugeeParams: the node's own custom_param_list (a listed literal, never a request value).</summary>
        public const string RefugeeParamsKind = SceneWriteNodeLists.RefugeeParamsKind;

        /// <summary>The name of the list the node index lists for Flow_RefugeeParams.</summary>
        public const string RefugeeParamListName = SceneWriteNodeLists.RefugeeParamListField;

        /// <summary>The request-side name of Flow_RefugeeParams' refugee port (the node's "Refugee WGO" value, or the owner when it is not fed).</summary>
        public const string RefugeeWGOName = "Refugee WGO";

        /// <summary>
        /// Flow_RefugeeParams: each parameter of the node's list is set to 2, then on_the_way_now to 1, refugee_unrollable and first_roll to 0,
        /// and roll_percent to 0.7, the node's own order. The list is read from the host's node only, and decoded whole before any call, so a
        /// list the node index does not carry refuses before any change. A failure after the first change is a partial change: it throws, and
        /// the write stays reserved.
        /// </summary>
        private static byte ApplyRefugeeParams(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet(RefugeeParamListName, out string list, out bool fromNode) || !fromNode ||
                !SceneWriteNodeLists.TryDecode(list, out string[] names))
                return SceneWriteWire.ApplierRefusedCode;
            var writes = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, float>>();
            foreach (string name in names)
                writes.Add(new System.Collections.Generic.KeyValuePair<string, float>(name, 2f));
            writes.Add(new System.Collections.Generic.KeyValuePair<string, float>("on_the_way_now", 1f));
            writes.Add(new System.Collections.Generic.KeyValuePair<string, float>("refugee_unrollable", 0f));
            writes.Add(new System.Collections.Generic.KeyValuePair<string, float>("first_roll", 0f));
            writes.Add(new System.Collections.Generic.KeyValuePair<string, float>("roll_percent", 0.7f));
            return SetAll(world, target.ObjectId, writes);
        }

        /// <summary>
        /// Sets each parameter in order. A refusal before the first change changes nothing. A refusal after one is a partial change, so it
        /// throws, and the registry keeps the write reserved (it is never applied again).
        /// </summary>
        private static byte SetAll(ISceneWriteWorldObjects world, long objectId,
            System.Collections.Generic.IList<System.Collections.Generic.KeyValuePair<string, float>> writes)
        {
            for (int i = 0; i < writes.Count; i++)
            {
                if (world.TrySetParam(objectId, writes[i].Key, writes[i].Value))
                    continue;
                if (i == 0)
                    return SceneWriteWire.ApplierRefusedCode;
                throw new InvalidOperationException("A parameter write was refused after an earlier one applied.");
            }

            return SceneWriteWire.AppliedCode;
        }

        /// <summary>
        /// Flow_SetCustomTag: the admitted host object takes the tag. The node's literal is used as it is; a computed tag must be 1 to 64
        /// letters, digits or underscores. No target, or a target the policy did not admit, changes nothing.
        /// </summary>
        private static byte ApplyCustomTag(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet(CustomTagPort, out string tag, out bool fromNode) || (!fromNode && !IsCustomTagShape(tag)))
                return SceneWriteWire.ApplierRefusedCode;
            return world.TrySetCustomTag(target.ObjectId, tag) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>A computed custom tag: 1 to <see cref="MaximumCustomTagLength"/> letters, digits or underscores.</summary>
        public static bool IsCustomTagShape(string tag)
        {
            if (string.IsNullOrEmpty(tag) || tag.Length > MaximumCustomTagLength)
                return false;
            foreach (char c in tag)
            {
                bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                bool digit = c >= '0' && c <= '9';
                if (!letter && !digit && c != '_')
                    return false;
            }

            return true;
        }

        private static byte ApplyParam(SceneWriteValues v, SceneWriteTarget target, Func<long, string, float, bool> nativeCall)
        {
            // No target, or the policy-admitted target is not named: nothing is written.
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText("Param name", out string name, out bool nameFromNode) || (!nameFromNode && !IsParamNameShape(name)))
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet("Value", out string text, out bool valueFromNode) ||
                !float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                return SceneWriteWire.ApplierRefusedCode;
            if (!valueFromNode && !IsParamValueInRange(value))
                return SceneWriteWire.ApplierRefusedCode;
            if (float.IsNaN(value) || float.IsInfinity(value))
                return SceneWriteWire.ApplierRefusedCode;
            // The native call is the only state change. It returns false, with no change, when the object does not resolve.
            if (!nativeCall(target.ObjectId, name, value))
                return SceneWriteWire.ApplierRefusedCode;
            return SceneWriteWire.AppliedCode;
        }

        /// <summary>Flow_DisableGDPoint: its GDPoint port is an object, so the request names the point by its tag under this name.</summary>
        public const string DisableGDPointKind = SceneWriteGDPointRequest.Kind;

        /// <summary>Flow_AlwaysEnableChunk: the chunk's always_active flag, read from the node's "Enable?" port.</summary>
        public const string AlwaysEnableChunkKind = "Flow_AlwaysEnableChunk";

        /// <summary>Flow_AddInteractionEvent: the event text, read from the node's "Event" port.</summary>
        public const string AddInteractionEventKind = "Flow_AddInteractionEvent";

        /// <summary>Flow_RemoveInteractionEvent: the event text, read from the node's "Event" port.</summary>
        public const string RemoveInteractionEventKind = "Flow_RemoveInteractionEvent";

        /// <summary>The request name of a GD point's tag (Flow_DisableGDPoint's GDPoint port). The node index never lists an object.</summary>
        public const string GDPointName = SceneWriteGDPointRequest.Name;

        /// <summary>The request name of Flow_DisableGDPoint's enable flag.</summary>
        public const string GDPointEnableName = "enable";

        /// <summary>The request name of Flow_AlwaysEnableChunk's enable flag.</summary>
        public const string AlwaysEnableName = "Enable?";

        /// <summary>The request name of an interaction event's text.</summary>
        public const string InteractionEventName = "Event";

        /// <summary>
        /// The shape of a computed text that names an identity: 1 through the wire's value bound of printable ASCII, with no space
        /// when <paramref name="allowSpace"/> is false. A tag or an event text is then checked against the host's own data.
        /// </summary>
        private static bool IsPrintableText(string text, bool allowSpace)
        {
            if (string.IsNullOrEmpty(text) || text.Length > SceneWriteWire.MaximumLiteralValueBytes)
                return false;
            foreach (char c in text)
            {
                if (c < 0x20 || c > 0x7E || (!allowSpace && c == ' '))
                    return false;
            }

            return true;
        }

        /// <summary>A computed GD point tag: printable and without a space. The host's registry lookup decides whether it names a point.</summary>
        public static bool IsGDPointTagShape(string tag) => IsPrintableText(tag, false);

        /// <summary>A computed interaction event text: printable, spaces and colons allowed, 1 through the value bound.</summary>
        public static bool IsEventTextShape(string text) => IsPrintableText(text, true);

        /// <summary>
        /// Registers the four world-object state families: Flow_DisableGDPoint (by tag), Flow_AlwaysEnableChunk, and the add and
        /// remove of an interaction event. Each applier refuses before any call when its value is missing or malformed, and makes
        /// one native call otherwise. False when the registry refuses one, or the world is missing.
        /// </summary>
        public static bool RegisterWorldObjectStates(SceneWriteApplierRegistry registry, ISceneWriteWorldObjects world)
        {
            if (registry == null || world == null)
                return false;

            bool ok = true;
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(DisableGDPointKind, new[] { GDPointName, GDPointEnableName },
                (v, target) => ApplyGDPoint(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(SetDurabilityKind, new[] { DurabilityName },
                (v, target) => ApplyDurability(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(MerchantTradeKind, new[] { MerchantSoldCountName },
                (v, target) => ApplyMerchantTrade(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetsApplier(TavernWGOsClearKind, new string[0],
                (v, targets) => ApplyTavernClear(targets, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(AlwaysEnableChunkKind, new[] { AlwaysEnableName },
                (v, target) => ApplyAlwaysEnable(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(AddInteractionEventKind, new[] { InteractionEventName },
                (v, target) => ApplyInteractionEvent(v, target, world, true)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(RemoveInteractionEventKind, new[] { InteractionEventName },
                (v, target) => ApplyInteractionEvent(v, target, world, false)));
            return ok;
        }

        private static byte ApplyGDPoint(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            // The policy admitted a GD point by its tag. Its shape is checked here, since the tag arrives as a computed value.
            if (target == null || target.ObjectId != 0L || !IsGDPointTagShape(target.GDPointTag))
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryFlag(GDPointEnableName, out bool enable))
                return SceneWriteWire.ApplierRefusedCode;
            if (!world.TrySetGDPointActive(target.GDPointTag, enable))
                return SceneWriteWire.ApplierRefusedCode;
            return SceneWriteWire.AppliedCode;
        }

        private static byte ApplyAlwaysEnable(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L || !v.TryFlag(AlwaysEnableName, out bool enable))
                return SceneWriteWire.ApplierRefusedCode;
            if (!world.TrySetAlwaysEnable(target.ObjectId, enable))
                return SceneWriteWire.ApplierRefusedCode;
            return SceneWriteWire.AppliedCode;
        }

        private static byte ApplyInteractionEvent(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world, bool add)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText(InteractionEventName, out string eventId, out bool fromNode) || (!fromNode && !IsEventTextShape(eventId)))
                return SceneWriteWire.ApplierRefusedCode;
            bool done = add
                ? world.TryAddInteractionEvent(target.ObjectId, eventId)
                : world.TryRemoveInteractionEvent(target.ObjectId, eventId);
            return done ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>Flow_DestroyWGO: the target object is destroyed on the host (WorldGameObject.DestroyMe).</summary>
        public const string DestroyWGOKind = "Flow_DestroyWGO";

        /// <summary>Flow_DestroyWGOIfNotNull: the same destroy, for a node whose WGO port holds an object.</summary>
        public const string DestroyWGOIfNotNullKind = "Flow_DestroyWGOIfNotNull";

        /// <summary>Flow_ChangeWGO: the target object is replaced with the object the node's obj_id port names.</summary>
        public const string ChangeWGOKind = "Flow_ChangeWGO";

        /// <summary>The request name of Flow_ChangeWGO's object ID (its obj_id port).</summary>
        public const string ChangeWGOObjIdName = "obj_id";

        /// <summary>
        /// The shape of a computed object ID: 1 through the wire's value bound of printable ASCII with no space. The game's object
        /// data decides whether the ID names an object (<see cref="ISceneWriteGameData.IsObjectId"/>).
        /// </summary>
        public static bool IsObjectIdShape(string objId) => IsPrintableText(objId, false);

        /// <summary>
        /// Registers the three world-object lifecycle families (Flow_DestroyWGO, Flow_DestroyWGOIfNotNull and Flow_ChangeWGO). The
        /// target is the object the policy admitted (never a player character's, and within reach). A destroy names no value. A
        /// replace reads obj_id from the node index when it lists it; otherwise the computed ID must be well formed and an object
        /// in the game's data. Each applier makes one native call, after its refusals. False when the registry refuses one.
        /// </summary>
        public static bool RegisterWorldObjectLifecycle(SceneWriteApplierRegistry registry, ISceneWriteWorldObjects world,
            ISceneWriteGameData data)
        {
            if (registry == null || world == null || data == null)
                return false;

            bool ok = true;
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(DestroyWGOKind, new string[0],
                (v, target) => ApplyDestroy(target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(DestroyWGOIfNotNullKind, new string[0],
                (v, target) => ApplyDestroy(target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(ChangeWGOKind, new[] { ChangeWGOObjIdName },
                (v, target) => ApplyChange(v, target, world, data)));
            ok &= registry.TryAddApplier(new SceneWriteTargetsApplier(DestroyWGOOrStagesKind, new[] { DestroyStagesObjIdName },
                (v, targets) => ApplyDestroyStages(v, targets, world, data)));
            return ok;
        }

        /// <summary>Flow_DestroyWGOOrStages: the node's obj id (its literal, or a computed ID the request names).</summary>
        public const string DestroyWGOOrStagesKind = "Flow_DestroyWGOOrStages";

        /// <summary>The request name of Flow_DestroyWGOOrStages' object ID (its "obj id" port).</summary>
        public const string DestroyStagesObjIdName = "obj id";

        /// <summary>
        /// Flow_DestroyWGOOrStages (note d-cov5b2). The node destroys one object with its obj id at its coordinates, or else every object of the
        /// first stage ID found there. So an accepted list is either one object that holds the named ID, or one or more objects that all hold
        /// one stage ID of the named ID. The whole list is checked before the first destroy, so a list with one bad object changes nothing. A
        /// failure after the first destroy is a partial change: it throws, and the write stays reserved.
        /// </summary>
        private static byte ApplyDestroyStages(SceneWriteValues v, SceneWriteTarget[] targets, ISceneWriteWorldObjects world, ISceneWriteGameData data)
        {
            if (targets == null || targets.Length == 0 || targets.Length > SceneWriteWire.MaximumTargets)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText(DestroyStagesObjIdName, out string named, out bool fromNode))
                return SceneWriteWire.ApplierRefusedCode;
            if (!fromNode && !IsObjectIdShape(named))
                return SceneWriteWire.ApplierRefusedCode;

            var ids = new string[targets.Length];
            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i] == null || targets[i].ObjectId == 0L || !world.TryReadObjId(targets[i].ObjectId, out ids[i]) || ids[i] == null)
                    return SceneWriteWire.ApplierRefusedCode;
            }

            bool singleBranch = targets.Length == 1 && ids[0] == named;
            if (!singleBranch)
            {
                // The stage branch: every target holds the same stage ID, and that ID is a stage of the named one.
                if (!data.TryStagesOf(named, out string[] stages))
                    return SceneWriteWire.ApplierRefusedCode;
                string stage = ids[0];
                if (Array.IndexOf(stages, stage) < 0)
                    return SceneWriteWire.ApplierRefusedCode;
                foreach (string id in ids)
                {
                    if (id != stage)
                        return SceneWriteWire.ApplierRefusedCode;
                }
            }

            for (int i = 0; i < targets.Length; i++)
            {
                if (world.TryDestroy(targets[i].ObjectId))
                    continue;
                if (i == 0)
                    return SceneWriteWire.ApplierRefusedCode;
                throw new InvalidOperationException("A destroy of a validated object was refused part way.");
            }

            return SceneWriteWire.AppliedCode;
        }

        private static byte ApplyDestroy(SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            return world.TryDestroy(target.ObjectId) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        private static byte ApplyChange(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world, ISceneWriteGameData data)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText(ChangeWGOObjIdName, out string objId, out bool fromNode))
                return SceneWriteWire.ApplierRefusedCode;
            if (!fromNode && (!IsObjectIdShape(objId) || !data.IsObjectId(objId)))
                return SceneWriteWire.ApplierRefusedCode;
            return world.TryReplace(target.ObjectId, objId) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>Flow_SpawnWGO: GS.Spawn of the node's object at its point (note DE). The kind is named by <see cref="SceneWriteSpawnPoint"/>.</summary>
        public const string SpawnWGOKind = SceneWriteSpawnPoint.Kind;

        /// <summary>The request name of a spawn's object ID (the node's "Object id" port).</summary>
        public const string SpawnObjectIdName = "Object id";

        /// <summary>The request name of a spawn's custom tag (the node's "Custom tag" port).</summary>
        public const string SpawnCustomTagName = "Custom tag";

        /// <summary>The request name of Flow_SpawnWGO's "Do OnCame to GDPoint" flag. A true flag is refused (see ApplySpawn).</summary>
        public const string SpawnDoOnCameName = "Do OnCame to GDPoint";

        /// <summary>The request names of the point's coordinates (the node's "Point" port is an object, so its position is sent).</summary>
        public const string SpawnPointXName = SceneWriteSpawnPoint.XName;
        public const string SpawnPointYName = SceneWriteSpawnPoint.YName;
        public const string SpawnPointZName = "Point z";

        /// <summary>The computed names of Flow_SpawnWGO's applier: every value its request carries, none of them listed by the node index.</summary>
        public static readonly string[] SpawnWGOComputedNames =
        {
            SpawnObjectIdName, SpawnCustomTagName, SpawnDoOnCameName, SpawnPointXName, SpawnPointYName, SpawnPointZName,
        };

        /// <summary>A computed custom tag: printable ASCII with spaces allowed, empty allowed, bounded by the wire's value bound.</summary>
        public static bool IsSpawnTagShape(string tag)
        {
            if (tag == null || tag.Length > SceneWriteWire.MaximumLiteralValueBytes)
                return false;
            foreach (char c in tag)
            {
                if (c < 0x20 || c > 0x7E)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Registers the spawn kind (Flow_SpawnWGO). Its applier makes one GS.Spawn on the host and answers the canonical ID it created.
        /// False when the registry refuses it, or an argument is missing.
        /// </summary>
        public static bool RegisterWorldSpawns(SceneWriteApplierRegistry registry, ISceneWriteWorldObjects world, ISceneWriteGameData data)
        {
            if (registry == null || world == null || data == null)
                return false;
            return registry.TryAddApplier(new SceneWriteSpawnApplier(SpawnWGOKind, SpawnWGOComputedNames, world, data)) &&
                registry.TryAddApplier(new SceneWriteRefugeeSpawnApplier(SpawnNextRefugeeKind, false, world)) &&
                registry.TryAddApplier(new SceneWriteRefugeeSpawnApplier(SpawnNextRefugeeFromCraftKind, true, world));
        }

        private static bool TryPointCoordinate(SceneWriteValues v, string name, out float value)
        {
            value = 0f;
            return v.TryGet(name, out string text, out _) &&
                float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                IsParamValueInRange(value);
        }

        /// <summary>
        /// One spawn: the object ID is the node's literal or a well-formed ID the game's data holds; the tag is the node's or
        /// printable; the point is three finite coordinates. A "Do OnCame to GDPoint" that is set is refused: that call needs the
        /// point's own GDPoint, which a coordinate does not name. Nothing is created on any refusal.
        /// </summary>
        internal static byte ApplySpawn(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals,
            ISceneWriteWorldObjects world, ISceneWriteGameData data, out long spawnedId)
        {
            spawnedId = 0L;
            if (request == null || world == null || data == null || request.SenderSteamId == 0UL)
                return SceneWriteWire.ApplierRefusedCode;

            var v = new SceneWriteValues(request, nodeLiterals);
            if (!v.TryText(SpawnObjectIdName, out string objId, out bool objFromNode) ||
                (!objFromNode && (!IsObjectIdShape(objId) || !data.IsObjectId(objId))))
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet(SpawnCustomTagName, out string tag, out bool tagFromNode) || tag == null ||
                (!tagFromNode && !IsSpawnTagShape(tag)))
                return SceneWriteWire.ApplierRefusedCode;
            if (!TryPointCoordinate(v, SpawnPointXName, out float x) || !TryPointCoordinate(v, SpawnPointYName, out float y) ||
                !TryPointCoordinate(v, SpawnPointZName, out float z))
                return SceneWriteWire.ApplierRefusedCode;

            if (!v.TryFlag(SpawnDoOnCameName, out bool onCame) || onCame)
                return SceneWriteWire.ApplierRefusedCode;
            var call = new SceneWriteSpawnCall
            {
                ObjId = objId,
                CustomTag = tag,
                X = x,
                Y = y,
                Z = z,
                OriginSteamId = request.SenderSteamId,
            };

            // The native spawn is the only state change. It returns the canonical ID the host's object took.
            if (!world.TrySpawn(call, out long uniqueId) || uniqueId <= 0L)
                return SceneWriteWire.ApplierRefusedCode;
            spawnedId = uniqueId;
            return SceneWriteWire.AppliedCode;
        }

        /// <summary>Flow_StartCampLive: the camp data's lasting flags are set on the host. The runner's camp_is_live parameter is not sent.</summary>
        public const string StartCampLiveKind = "Flow_StartCampLive";

        /// <summary>Flow_TavernEngineAddGDPoint: the GD point the node adds to the tavern engine, named by its tag (the GDPoint name).</summary>
        public const string TavernAddGDPointKind = SceneWriteGDPointRequest.TavernAddGDPointKind;

        /// <summary>Flow_SetDurabilityFoItems: the node's durability input, written to the grave's GraveStone and GraveFence items.</summary>
        public const string SetDurabilityKind = "Flow_SetDurabilityFoItems";

        /// <summary>The request and node name of Flow_SetDurabilityFoItems' durability input.</summary>
        public const string DurabilityName = "durability";

        /// <summary>Flow_ProcessMerchantTraiding: the guest's sold count on its pallet, which the host's pallet must match before it removes anything.</summary>
        public const string MerchantTradeKind = "Flow_ProcessMerchantTraiding";

        /// <summary>The request name of the sold count (computed by the guest; the node has no such literal).</summary>
        public const string MerchantSoldCountName = "Sold count";

        /// <summary>The largest sold count a trade may name (bounded, as the other counts of the families are).</summary>
        public const int MaximumMerchantSoldCount = 100000;

        /// <summary>The item IDs Flow_ProcessMerchantTraiding sells (the node's three crate IDs, as its own string tests read them).</summary>
        public static readonly string[] MerchantSoldItemIds = { "box_vegetables_silver", "box_vegetables_gold", "box_goods" };

        /// <summary>True for one of the crate IDs the merchant trading node sells.</summary>
        public static bool IsMerchantSoldItemId(string id)
        {
            return !string.IsNullOrEmpty(id) && Array.IndexOf(MerchantSoldItemIds, id) >= 0;
        }

        /// <summary>Refugees.Flow_SpawnNextRefugee and Refugees.Flow_SpawnNextRefugeeFromCraft: the queue head the guest spawned.</summary>
        public const string SpawnNextRefugeeKind = SceneWriteSpawnPoint.RefugeeKind;

        /// <summary>The craft variant of the refugee spawn (its home tent is the host's own choice).</summary>
        public const string SpawnNextRefugeeFromCraftKind = SceneWriteSpawnPoint.RefugeeFromCraftKind;

        /// <summary>The request names of the queue head the guest spawned: its object ID and custom tag.</summary>
        public const string RefugeeHeadObjIdName = "Refugee obj id";
        public const string RefugeeHeadTagName = "Refugee custom tag";

        /// <summary>The request name of the home GD point tag (the node's literal in the plain variant, computed in the craft variant).</summary>
        public const string RefugeeHomeTagName = "Home GD Point Tag";

        /// <summary>The computed names of the refugee spawn kinds: every value its request carries, none of them listed by the node index.</summary>
        public static readonly string[] SpawnNextRefugeeComputedNames =
        {
            RefugeeHeadObjIdName, RefugeeHeadTagName, RefugeeHomeTagName, SceneWriteSpawnPoint.XName, SceneWriteSpawnPoint.YName, SpawnPointZName,
        };

        /// <summary>True for either refugee spawn kind.</summary>
        public static bool IsRefugeeSpawnKind(string kind)
        {
            return string.Equals(kind, SpawnNextRefugeeKind, StringComparison.Ordinal) ||
                string.Equals(kind, SpawnNextRefugeeFromCraftKind, StringComparison.Ordinal);
        }

        /// <summary>Flow_DestroyWGOsListIfNotNull: the destroy of each listed visitor (a tavern event's clean-up).</summary>
        public const string DestroyWGOsListKind = "Flow_DestroyWGOsListIfNotNull";

        /// <summary>Flow_TavernEngineRemoveVisitors: the tavern engine's visitor move for an event (its "place back" literal).</summary>
        public const string TavernRemoveVisitorsKind = "Flow_TavernEngineRemoveVisitors";

        /// <summary>The node's "place back" flag: false removes the visitors, true places them back.</summary>
        public const string TavernPlaceBackName = "place back";

        /// <summary>Flow_TavernEventSpawnVisitors: the whole spawn body of one tavern event, on the host.</summary>
        public const string TavernSpawnVisitorsKind = "Flow_TavernEventSpawnVisitors";

        /// <summary>The node's "event name" literal: the event definition the spawn reads.</summary>
        public const string TavernEventName = "event name";

        /// <summary>
        /// The custom tags of the visitors a tavern event spawns, reviewed from the four event graphs (tavern_alcofest, tavern_rat_race,
        /// tavern_sharmel_song and tavern_stand_up). Every graph's Flow_DestroyWGOsListIfNotNull takes its list from
        /// Flow_FindWGOsList with this tag, and nothing else. A copy of this list is pinned by SceneWriteFamilyTests.
        /// </summary>
        public static readonly string[] EventVisitorTags = { "npc_event_visitor" };

        /// <summary>The longest event name the wire carries.</summary>
        public const int MaximumEventNameBytes = 40;

        /// <summary>
        /// Registers the three tavern event kinds (decision 113, notes FW, FX, FY): the list destroy, the visitor move and the visitor
        /// spawn. Each applier refuses before any change when its value or target is wrong.
        /// </summary>
        public static bool RegisterTavernEvents(SceneWriteApplierRegistry registry, ISceneWriteCampaign campaign, ISceneWriteWorldObjects world)
        {
            if (registry == null || campaign == null || world == null)
                return false;

            bool ok = true;
            ok &= registry.TryAddApplier(new SceneWriteTargetsApplier(DestroyWGOsListKind, new string[0],
                (v, targets) => ApplyEventVisitorDestroy(targets, world)));
            ok &= registry.TryAddApplier(new SceneWriteRequestApplier(TavernRemoveVisitorsKind, new string[0],
                (request, v) => ApplyTavernVisitorMove(request, v, campaign)));
            ok &= registry.TryAddApplier(new SceneWriteRequestApplier(TavernSpawnVisitorsKind, new string[0],
                (request, v) => ApplyTavernVisitorSpawn(request, v, campaign)));
            return ok;
        }

        /// <summary>
        /// Flow_DestroyWGOsListIfNotNull: every listed object must be a reviewed event visitor on the host (admitted, and its tag is in
        /// <see cref="EventVisitorTags"/>), or the whole list is refused before any destroy. The destroys reach members through the
        /// destroy lane.
        /// </summary>
        private static byte ApplyEventVisitorDestroy(SceneWriteTarget[] targets, ISceneWriteWorldObjects world)
        {
            if (targets == null)
                return SceneWriteWire.ApplierRefusedCode;
            foreach (SceneWriteTarget target in targets)
            {
                if (target == null || target.ObjectId == 0L || !world.IsEventVisitorTarget(target.ObjectId))
                    return SceneWriteWire.ApplierRefusedCode;
            }

            foreach (SceneWriteTarget target in targets)
            {
                if (!world.TryDestroy(target.ObjectId))
                    return SceneWriteWire.ApplierRefusedCode;
            }

            return SceneWriteWire.AppliedCode;
        }

        /// <summary>
        /// Flow_TavernEngineRemoveVisitors: the host's engine call, then the host's notice to every member except the guest that sent the
        /// write (that guest ran the node natively). A failed announce leaves the change reserved, so it is never applied twice.
        /// </summary>
        private static byte ApplyTavernVisitorMove(SceneWriteRequest request, SceneWriteValues v, ISceneWriteCampaign campaign)
        {
            if (request.SenderSteamId == 0UL || !v.TryFlag(TavernPlaceBackName, out bool placeBack))
                return SceneWriteWire.ApplierRefusedCode;
            if (!campaign.TryMoveTavernVisitors(placeBack))
                return SceneWriteWire.ApplierRefusedCode;
            byte operation = placeBack ? TavernEventNoticeWire.PlaceBackOperation : TavernEventNoticeWire.RemoveOperation;
            if (!campaign.TryAnnounceTavernEvent(operation, request.SenderSteamId, new TavernEventNoticeWire.Entry[0]))
                throw new InvalidOperationException("The tavern event notice could not be sent after the visitor move.");
            return SceneWriteWire.AppliedCode;
        }

        /// <summary>
        /// Flow_TavernEventSpawnVisitors: the host runs the whole body (visitors and viewers), then announces the spawned objects and their
        /// flags to every member. The guest is included: its own scene held the body, so it spawns nothing itself.
        /// </summary>
        private static byte ApplyTavernVisitorSpawn(SceneWriteRequest request, SceneWriteValues v, ISceneWriteCampaign campaign)
        {
            if (request.SenderSteamId == 0UL || !v.TryText(TavernEventName, out string name, out _) || !IsEventNameShape(name))
                return SceneWriteWire.ApplierRefusedCode;
            var spawned = new System.Collections.Generic.List<TavernEventNoticeWire.Entry>();
            if (!campaign.TrySpawnTavernVisitors(name, spawned) || spawned.Count == 0)
                return SceneWriteWire.ApplierRefusedCode;
            if (!campaign.TryAnnounceTavernEvent(TavernEventNoticeWire.SpawnOperation, 0UL, spawned))
                throw new InvalidOperationException("The tavern event spawn notice could not be sent after the spawn.");
            return SceneWriteWire.AppliedCode;
        }

        /// <summary>An event name the wire carries: one to <see cref="MaximumEventNameBytes"/> ASCII letters, digits or underscores.</summary>
        public static bool IsEventNameShape(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaximumEventNameBytes)
                return false;
            foreach (char c in name)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
                if (!ok)
                    return false;
            }

            return true;
        }

        /// <summary>Flow_TavernWGOsClear: the node's destroys of the interfering objects, one list per firing.</summary>
        public const string TavernWGOsClearKind = "Flow_TavernWGOsClear";

        /// <summary>
        /// One of the eight shapes Flow_TavernWGOsClear removes: a list of object IDs at one position. Copied from
        /// Flow_TavernWGOsClear.cs (the node's private list); SceneWriteFamilyTests pins the copy to the decompiled source.
        /// </summary>
        internal sealed class TavernClearShape
        {
            public TavernClearShape(float x, float y, params string[] ids)
            {
                X = x;
                Y = y;
                Ids = ids;
            }

            public float X { get; }

            public float Y { get; }

            public string[] Ids { get; }
        }

        /// <summary>The eight shapes of Flow_TavernWGOsClear, in the node's order.</summary>
        public static readonly TavernClearShape[] TavernClearShapes =
        {
            new TavernClearShape(21024f, -1056f, "tree_3_1", "tree_3_1_stump", "tree_spawner", "tree_micro"),
            new TavernClearShape(21216f, -1152f, "bush_2"),
            new TavernClearShape(21348f, -1056f, "tree_tiny_2"),
            new TavernClearShape(21600f, -1056f, "tree_1_4", "tree_1_4_stump", "tree_spawner", "tree_micro"),
            new TavernClearShape(21816f, -936f, "tree_tiny_1"),
            new TavernClearShape(21072f, -1296f, "flower_small_1", "flower_small_4", "flower_small_7", "flower_spawner"),
            new TavernClearShape(21636f, -1164f, "flower_small_1", "flower_small_4", "flower_small_7", "flower_spawner"),
            new TavernClearShape(21600f, -1308f, "flower_small_2", "flower_small_5", "flower_small_8", "flower_spawner"),
        };

        /// <summary>
        /// Flow_SetDurabilityFoItems: the durability the node writes to the grave's GraveStone and GraveFence items. The value is finite and
        /// within the parameter bound.
        /// </summary>
        private static byte ApplyDurability(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText(DurabilityName, out string text, out _) ||
                !float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float durability) ||
                !IsParamValueInRange(durability))
                return SceneWriteWire.ApplierRefusedCode;
            return world.TrySetGraveDurability(target.ObjectId, durability) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>
        /// Flow_ProcessMerchantTraiding: the pallet's sold items are removed on the host, when the host's own count of them equals the
        /// guest's sold count. A count outside the bound, or one that differs, changes nothing.
        /// </summary>
        private static byte ApplyMerchantTrade(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText(MerchantSoldCountName, out string text, out _) ||
                !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sold) ||
                sold < 0 || sold > MaximumMerchantSoldCount)
                return SceneWriteWire.ApplierRefusedCode;
            return world.TryRemoveMerchantSold(target.ObjectId, sold) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>
        /// Flow_TavernWGOsClear: the listed objects are destroyed on the host. Every object must be one the node removes (the host's own
        /// lookup of the shapes) and must resolve, or the whole list is refused before any destroy.
        /// </summary>
        private static byte ApplyTavernClear(SceneWriteTarget[] targets, ISceneWriteWorldObjects world)
        {
            if (targets == null)
                return SceneWriteWire.ApplierRefusedCode;
            foreach (SceneWriteTarget target in targets)
            {
                if (target == null || target.ObjectId == 0L || !world.IsTavernClearTarget(target.ObjectId))
                    return SceneWriteWire.ApplierRefusedCode;
            }

            foreach (SceneWriteTarget target in targets)
            {
                if (!world.TryDestroy(target.ObjectId))
                    return SceneWriteWire.ApplierRefusedCode;
            }

            return SceneWriteWire.AppliedCode;
        }

        /// <summary>
        /// One refugee spawn (note EI, d-cov5k): the guest names the queue head it spawned. The host's head must be that object (ID and
        /// custom tag), then the native call pops it once and spawns the canonical refugee at the point. The home tag is the node's (plain
        /// variant); the craft variant takes the host's own tent. Nothing changes on any refusal.
        /// </summary>
        internal static byte ApplyRefugeeSpawn(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, ISceneWriteWorldObjects world,
            bool fromCraft, out long spawnedId)
        {
            spawnedId = 0L;
            if (request == null || world == null || request.SenderSteamId == 0UL)
                return SceneWriteWire.ApplierRefusedCode;

            var v = new SceneWriteValues(request, nodeLiterals);
            if (!v.TryText(RefugeeHeadObjIdName, out string headObjId, out bool idFromNode) ||
                (!idFromNode && !IsObjectIdShape(headObjId)))
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet(RefugeeHeadTagName, out string headTag, out bool tagFromNode) || headTag == null ||
                (!tagFromNode && !IsSpawnTagShape(headTag)))
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet(RefugeeHomeTagName, out string homeTag, out bool homeFromNode) || homeTag == null ||
                (!homeFromNode && !IsSpawnTagShape(homeTag)))
                return SceneWriteWire.ApplierRefusedCode;
            if (!TryPointCoordinate(v, SpawnPointXName, out float x) || !TryPointCoordinate(v, SpawnPointYName, out float y) ||
                !TryPointCoordinate(v, SpawnPointZName, out float z))
                return SceneWriteWire.ApplierRefusedCode;

            if (!world.TrySpawnNextRefugee(headObjId, headTag, homeTag, fromCraft, x, y, z, out long uniqueId) || uniqueId <= 0L)
                return SceneWriteWire.ApplierRefusedCode;
            spawnedId = uniqueId;
            return SceneWriteWire.AppliedCode;
        }

        /// <summary>Flow_TeleportWGOToGDPoint: the node's teleport of a shared object (note DC, decision 90).</summary>
        public const string TeleportWGOKind = "Flow_TeleportWGOToGDPoint";

        /// <summary>Flow_StopAnyMovement: the movement stop of an NPC (the player branch is personal and never sent).</summary>
        public const string StopAnyMovementKind = "Flow_StopAnyMovement";

        /// <summary>The request name of the destination GD point's tag (the node's "GD Point Tag" port, read by <see cref="SceneWriteTeleportRequest"/>).</summary>
        public const string TeleportTagName = SceneWriteTeleportRequest.TagName;

        /// <summary>The request name of the node's dont_move_camera_while_tp flag, which the node index does not list (a node field).</summary>
        public const string TeleportDontMoveName = "dont move camera";

        /// <summary>
        /// Registers the two movement families (Flow_TeleportWGOToGDPoint and Flow_StopAnyMovement). Each needs a target object that the
        /// policy admitted. A teleport validates its tag (a computed tag must be printable with no space, and the registry decides whether
        /// it names a point) and its flag; a stop refuses while a walk lease is held on the NPC. False when the registry refuses one.
        /// </summary>
        public static bool RegisterWorldMovement(SceneWriteApplierRegistry registry, ISceneWriteWorldObjects world)
        {
            if (registry == null || world == null)
                return false;

            bool ok = true;
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(TeleportWGOKind, new[] { TeleportTagName, TeleportDontMoveName },
                (v, target) => ApplyTeleport(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(StopAnyMovementKind, new string[0],
                (v, target) => ApplyStop(target, world)));
            return ok;
        }

        private static byte ApplyTeleport(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText(TeleportTagName, out string tag, out bool tagFromNode) || (!tagFromNode && !IsGDPointTagShape(tag)))
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryFlag(TeleportDontMoveName, out bool dontMoveCamera))
                return SceneWriteWire.ApplierRefusedCode;
            return world.TryTeleportToGDPoint(target.ObjectId, tag, dontMoveCamera)
                ? SceneWriteWire.AppliedCode
                : SceneWriteWire.ApplierRefusedCode;
        }

        private static byte ApplyStop(SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!SceneWriteWorldMovementRules.HostMayStop(world.IsWalkLeased(target.ObjectId)))
                return SceneWriteWire.ApplierRefusedCode;
            return world.TryStopMovement(target.ObjectId) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>Flow_RemoveNPCToStock: an NPC moved to a GD point (its stock point by default, when the tag is empty).</summary>
        public const string RemoveNPCToStockKind = SceneWriteStockRequest.RemoveNPCToStockKind;

        /// <summary>Flow_SpawnNPCFromStock: an NPC taken out of stock and placed at a GD point, after the node's own lookup.</summary>
        public const string SpawnNPCFromStockKind = SceneWriteStockRequest.SpawnNPCFromStockKind;

        /// <summary>Flow_FreeAllIdlePoints: every reserved idle point of one stock object is freed.</summary>
        public const string FreeAllIdlePointsKind = "Flow_FreeAllIdlePoints";

        /// <summary>Flow_TryFreeIdlePoint: one reserved idle point is freed, on the stock object or on the NPC (personal points).</summary>
        public const string TryFreeIdlePointKind = "Flow_TryFreeIdlePoint";

        /// <summary>The request name of a GD point's tag for the two NPC placements (the node's "GD Point Tag" port).</summary>
        public const string PlacementGDPointName = SceneWriteStockRequest.GDPointName;

        /// <summary>The request names of Flow_SpawnNPCFromStock's lookup ports ("WGO ID" and "WGO tag").</summary>
        public const string StockObjIdName = "WGO ID";
        public const string StockCustomTagName = "WGO tag";

        /// <summary>The request name of Flow_FreeAllIdlePoints' prefix (its "prefix" port, an IdlePointPrefix name).</summary>
        public const string FreeAllPrefixName = "prefix";

        /// <summary>The computed names of Flow_TryFreeIdlePoint: the branch the guest ran ("stock" or "personal") and the point's name.</summary>
        public const string TryFreeBranchName = "Branch";
        public const string TryFreePointNameName = "Point name";
        public const string TryFreeStockBranch = "stock";
        public const string TryFreePersonalBranch = "personal";

        /// <summary>The GD point the native node moves to when its tag is empty (Flow_RemoveNPCToStock's default).</summary>
        public const string DefaultDestroyPointTag = SceneWriteStockRequest.DefaultDestroyPointTag;

        /// <summary>The parameter that holds a stock object's idle point count (the node reads it as GetParamInt).</summary>
        public const string MaxIdlePointsParam = "max_idle_points";

        /// <summary>The prefix of a personal idle point, held on the NPC's own parameters.</summary>
        public const string PersonalPointPrefix = "personal_";

        /// <summary>
        /// Registers the four stock and idle families (note d-cov5g1). The two NPC placements need a target that the policy admitted; the
        /// placement refuses an NPC another machine holds a walk lease on. The idle families refuse before any change when the stock
        /// object, the point or its reservation does not match the host's own data. False when the registry refuses one.
        /// </summary>
        public static bool RegisterStockFamilies(SceneWriteApplierRegistry registry, ISceneWriteWorldObjects world,
            ISceneWriteStockWorld stock, ISceneWriteGameData data)
        {
            if (registry == null || world == null || stock == null || data == null)
                return false;

            bool ok = true;
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(RemoveNPCToStockKind, new[] { PlacementGDPointName },
                (v, target) => ApplyNpcPlacement(v, target, world, stock, false, false)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(SpawnNPCFromStockKind,
                new[] { StockObjIdName, StockCustomTagName, PlacementGDPointName },
                (v, target) => ApplyNpcPlacement(v, target, world, stock, true, true)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(FreeAllIdlePointsKind, new[] { FreeAllPrefixName },
                (v, target) => ApplyFreeAll(v, target, world, stock, data)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(TryFreeIdlePointKind, new[] { TryFreeBranchName, TryFreePointNameName },
                (v, target) => ApplyTryFree(v, target, world, stock, data)));
            ok &= registry.TryAddApplier(new SceneWriteTargetsApplier(GetIdlePointKind, new[] { IdlePointPickName, IdlePointPrefixName },
                (v, targets) => ApplyIdlePick(v, targets, world, stock)));
            return ok;
        }

        /// <summary>
        /// The GD point tag a placement names: the request's tag, or the default stock point when the request's tag is empty for
        /// Flow_RemoveNPCToStock (the node's own default). Null when the request names none.
        /// </summary>
        public static string PlacementTag(string kind, string requestedTag)
        {
            return SceneWriteStockRequest.PlacementTag(kind, requestedTag);
        }

        /// <summary>
        /// One NPC placement. The NPC is the policy's admitted target. A lease of any machine on it refuses. The spawn's lookup must resolve
        /// to the same object on the host, and the point must be a printable tag when it is computed.
        /// </summary>
        private static byte ApplyNpcPlacement(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world,
            ISceneWriteStockWorld stock, bool activate, bool lookup)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!SceneWriteWorldMovementRules.NpcPlacementMayApply(world.IsWalkLeased(target.ObjectId)))
                return SceneWriteWire.ApplierRefusedCode;

            if (lookup)
            {
                // The node's lookup: the tag when one is named, else the object ID. Nothing names neither, so nothing is placed.
                v.TryGet(StockCustomTagName, out string customTag, out bool tagFromNode);
                v.TryGet(StockObjIdName, out string objId, out bool idFromNode);
                if (customTag == null || objId == null)
                    return SceneWriteWire.ApplierRefusedCode;
                if (!tagFromNode && customTag.Length > 0 && !IsSpawnTagShape(customTag))
                    return SceneWriteWire.ApplierRefusedCode;
                if (!idFromNode && objId.Length > 0 && !IsObjectIdShape(objId))
                    return SceneWriteWire.ApplierRefusedCode;
                if (customTag.Length == 0 && objId.Length == 0)
                    return SceneWriteWire.ApplierRefusedCode;
                if (!stock.IsStockLookupMatch(target.ObjectId, customTag, objId))
                    return SceneWriteWire.ApplierRefusedCode;
            }

            if (!v.TryGet(PlacementGDPointName, out string requested, out bool tagFromPoint))
                return SceneWriteWire.ApplierRefusedCode;
            string gdTag = PlacementTag(lookup ? SpawnNPCFromStockKind : RemoveNPCToStockKind, requested);
            if (!tagFromPoint && !IsGDPointTagShape(gdTag))
                return SceneWriteWire.ApplierRefusedCode;
            // The native call is the only state change. It returns false, with no change, when the object or the point does not resolve.
            return stock.TryPlaceAtGDPoint(target.ObjectId, gdTag, activate) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>
        /// Flow_FreeAllIdlePoints: the stock object is the target. Its custom tag must be the prefix's stock tag and the lookup must resolve to
        /// it. Every point of that prefix that reads 1 is set to 0, as the node does, and nothing else changes.
        /// </summary>
        private static byte ApplyFreeAll(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world,
            ISceneWriteStockWorld stock, ISceneWriteGameData data)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText(FreeAllPrefixName, out string enumName, out _) || !data.TryIdlePrefix(enumName, out string prefix))
                return SceneWriteWire.ApplierRefusedCode;
            string stockTag = prefix + "stock";
            if (!stock.TryReadCustomTag(target.ObjectId, out string customTag) || customTag != stockTag)
                return SceneWriteWire.ApplierRefusedCode;
            if (!stock.IsStockLookupMatch(target.ObjectId, stockTag, null))
                return SceneWriteWire.ApplierRefusedCode;
            if (!stock.TryReadParam(target.ObjectId, MaxIdlePointsParam, out float max) || Math.Round(max) < 1d)
                return SceneWriteWire.ApplierRefusedCode;

            // Read every point first, so a refusal can never leave some points freed and others not.
            int limit = (int)Math.Round(max);
            var reserved = new System.Collections.Generic.List<string>();
            for (int i = 1; i <= limit; i++)
            {
                string name = prefix + i.ToString(CultureInfo.InvariantCulture);
                if (stock.TryReadParam(target.ObjectId, name, out float value) && Math.Round(value) == 1d)
                    reserved.Add(name);
            }

            foreach (string name in reserved)
            {
                if (!world.TrySetParam(target.ObjectId, name, 0f))
                    return SceneWriteWire.ApplierRefusedCode;
            }

            return SceneWriteWire.AppliedCode;
        }

        /// <summary>
        /// Flow_TryFreeIdlePoint. "stock": the target is the stock object and the point is one of its own idle points (the game's parser, and a
        /// number within the stock's max_idle_points). "personal": the target is the NPC and the point is its personal point. Either way the
        /// point must read 1 on the host, so a point that is already free is refused, and it is set to 0.
        /// </summary>
        private static byte ApplyTryFree(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world,
            ISceneWriteStockWorld stock, ISceneWriteGameData data)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText(TryFreeBranchName, out string branch, out _) || !v.TryText(TryFreePointNameName, out string name, out _))
                return SceneWriteWire.ApplierRefusedCode;
            if (branch == TryFreeStockBranch)
            {
                if (!data.TryParseIdlePointName(name, out int index) || index < 1)
                    return SceneWriteWire.ApplierRefusedCode;
                // Only a stock object holds a max_idle_points count, so this also refuses an NPC named as the stock.
                if (!stock.TryReadParam(target.ObjectId, MaxIdlePointsParam, out float max) || index > Math.Round(max))
                    return SceneWriteWire.ApplierRefusedCode;
            }
            else if (branch == TryFreePersonalBranch)
            {
                if (!name.StartsWith(PersonalPointPrefix, StringComparison.Ordinal) || !SceneWriteFamilyAppliers.IsParamNameShape(name))
                    return SceneWriteWire.ApplierRefusedCode;
            }
            else
            {
                return SceneWriteWire.ApplierRefusedCode;
            }

            if (!stock.TryReadParam(target.ObjectId, name, out float value) || Math.Round(value) != 1d)
                return SceneWriteWire.ApplierRefusedCode;
            return world.TrySetParam(target.ObjectId, name, 0f) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>Flow_AddItemToWGO: the request's item ID and count (the node's Item port is an object, so both are computed).</summary>
        public const string AddItemToWGOKind = "Flow_AddItemToWGO";

        /// <summary>The request name of an item's ID (Flow_AddItemToWGO's item, Flow_RemoveItemFromInventory's "Item ID" port).</summary>
        public const string ItemIdName = "Item ID";

        /// <summary>The request name of a count (the "Items Count" port of Flow_RemoveItemFromInventory, or the item's value).</summary>
        public const string ItemCountName = "Items Count";

        /// <summary>The request name of Flow_AddItemToWGO's "One Hand Slot" port. The native write does not read it.</summary>
        public const string OneHandSlotName = "One Hand Slot";

        /// <summary>Flow_RemoveItemFromInventory: the removal the node made, from its item object (true) or from its ID and count (false).</summary>
        public const string RemoveItemFromInventoryKind = "Flow_RemoveItemFromInventory";

        /// <summary>The request name of the flag that says the removal came from the node's item object.</summary>
        public const string FromItemObjectName = "From item object?";

        /// <summary>The request names of the item object's ID and count, read when <see cref="FromItemObjectName"/> is true.</summary>
        public const string ObjectItemIdName = "Object item ID";
        public const string ObjectItemCountName = "Object item count";

        /// <summary>Flow_SetGameResToWGO: each resource of the node's GameRes is one literal, "name=value", named by its position.</summary>
        public const string SetGameResToWGOKind = "Flow_SetGameResToWGO";

        /// <summary>The most resources one write carries: the wire holds eight literals, one per resource.</summary>
        public const int MaximumGameResPairs = SceneWriteWire.MaximumLiterals;

        /// <summary>The request name of the resource at this position (1 to <see cref="MaximumGameResPairs"/>).</summary>
        public static string GameResKey(int position) => "Res " + position.ToString(CultureInfo.InvariantCulture);

        /// <summary>The separator between a resource's name and its value in one literal. A parameter name cannot hold it.</summary>
        public const char GameResSeparator = '=';

        /// <summary>Flow_ClearWGOInventory: the object's inventory list is emptied. The node names no value.</summary>
        public const string ClearWGOInventoryKind = "Flow_ClearWGOInventory";

        /// <summary>Flow_SetVariationByIndex: the object's variation bit index (the native call sets 2^index).</summary>
        public const string SetVariationByIndexKind = "Flow_SetVariationByIndex";

        /// <summary>The request name of Flow_SetVariationByIndex's "Variation Index" port.</summary>
        public const string VariationIndexName = "Variation Index";

        /// <summary>The largest variation index: 2^index must fit the object's int variation mask.</summary>
        public const int MaximumVariationIndex = 30;

        /// <summary>The most stacks one write may add or remove: a count is at most this many stacks of the item's stack size.</summary>
        public const int MaximumItemStacks = 16;

        /// <summary>The largest count an item write may name, for an item with this stack size.</summary>
        public static int MaximumItemCount(int stackCount) => Math.Max(1, stackCount) * MaximumItemStacks;

        /// <summary>A computed item ID: printable, no space, bounded by the wire's value bound. The game's item data decides whether it is an item.</summary>
        public static bool IsItemIdShape(string itemId) => IsPrintableText(itemId, false);

        /// <summary>
        /// Registers the five inventory and variation families (Flow_AddItemToWGO, Flow_RemoveItemFromInventory, Flow_SetGameResToWGO,
        /// Flow_ClearWGOInventory and Flow_SetVariationByIndex). Each applier needs a target object that the policy admitted (never a
        /// player character's, and within reach). Each validates its computed values before its one native call. False when the
        /// registry refuses one, or the world or data is missing.
        /// </summary>
        public static bool RegisterInventoryFamilies(SceneWriteApplierRegistry registry, ISceneWriteWorldObjects world, ISceneWriteGameData data)
        {
            if (registry == null || world == null || data == null)
                return false;

            bool ok = true;
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(AddItemToWGOKind, new[] { ItemIdName, ItemCountName, OneHandSlotName },
                (v, target) => ApplyAddItem(v, target, world, data)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(RemoveItemFromInventoryKind,
                new[] { ItemIdName, ItemCountName, FromItemObjectName, ObjectItemIdName, ObjectItemCountName },
                (v, target) => ApplyRemoveItem(v, target, world, data)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(SetGameResToWGOKind, GameResComputedNames(),
                (v, target) => ApplyGameRes(v, target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(ClearWGOInventoryKind, new string[0],
                (v, target) => ApplyClear(target, world)));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(SetVariationByIndexKind, new[] { VariationIndexName },
                (v, target) => ApplyVariation(v, target, world)));
            return ok;
        }

        /// <summary>The request names of Flow_SetGameResToWGO: one per position, none of them listed by the node index.</summary>
        public static string[] GameResComputedNames()
        {
            var names = new string[MaximumGameResPairs];
            for (int i = 1; i <= MaximumGameResPairs; i++)
                names[i - 1] = GameResKey(i);
            return names;
        }

        /// <summary>A count that is at least one and within the item's bound. The count is a computed value, so it is checked here.</summary>
        private static bool TryItemCount(SceneWriteValues v, string name, string itemId, ISceneWriteGameData data, out int count)
        {
            count = 0;
            if (!v.TryInt(name, out count, out _) || count < 1)
                return false;
            return data.TryItemStackCount(itemId, out int stackCount) && count <= MaximumItemCount(stackCount);
        }

        /// <summary>An item ID in the computed shape that the game's data holds.</summary>
        private static bool IsKnownItem(string itemId, ISceneWriteGameData data)
        {
            return IsItemIdShape(itemId) && data.IsItemId(itemId);
        }

        private static byte ApplyAddItem(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world, ISceneWriteGameData data)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryText(ItemIdName, out string itemId, out _) || !IsKnownItem(itemId, data))
                return SceneWriteWire.ApplierRefusedCode;
            if (!TryItemCount(v, ItemCountName, itemId, data, out int count))
                return SceneWriteWire.ApplierRefusedCode;
            // The native add is the only state change. It returns false, with no change, when the object cannot take the item.
            return world.TryAddItem(target.ObjectId, itemId, count) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        private static byte ApplyRemoveItem(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world, ISceneWriteGameData data)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryFlag(FromItemObjectName, out bool fromObject))
                return SceneWriteWire.ApplierRefusedCode;
            // The node takes the item object when it holds one, and otherwise its ID and count, as the native branch does.
            string idName = fromObject ? ObjectItemIdName : ItemIdName;
            string countName = fromObject ? ObjectItemCountName : ItemCountName;
            if (!v.TryText(idName, out string itemId, out _) || !IsKnownItem(itemId, data))
                return SceneWriteWire.ApplierRefusedCode;
            if (!TryItemCount(v, countName, itemId, data, out int count))
                return SceneWriteWire.ApplierRefusedCode;
            // A count beyond the held count changes nothing: the held count is read before the native removal.
            if (!world.TryHeldCount(target.ObjectId, itemId, out int held) || held < count)
                return SceneWriteWire.ApplierRefusedCode;
            return world.TryRemoveItem(target.ObjectId, itemId, count) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        private static byte ApplyGameRes(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            // Every resource is validated before the first call, so a bad one changes nothing. Positions are read in order and stop at the first gap.
            var names = new System.Collections.Generic.List<string>();
            var values = new System.Collections.Generic.List<float>();
            for (int position = 1; position <= MaximumGameResPairs; position++)
            {
                if (!v.TryGet(GameResKey(position), out string literal, out _))
                    break;
                int separator = literal.IndexOf(GameResSeparator);
                if (separator < 0)
                    return SceneWriteWire.ApplierRefusedCode;
                string name = literal.Substring(0, separator);
                string text = literal.Substring(separator + 1);
                if (!IsParamNameShape(name) || !float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                    !IsParamValueInRange(value))
                    return SceneWriteWire.ApplierRefusedCode;
                names.Add(name);
                values.Add(value);
            }

            if (names.Count == 0)
                return SceneWriteWire.ApplierRefusedCode;
            for (int i = 0; i < names.Count; i++)
            {
                if (!world.TrySetParam(target.ObjectId, names[i], values[i]))
                    return SceneWriteWire.ApplierRefusedCode;
            }

            return SceneWriteWire.AppliedCode;
        }

        private static byte ApplyClear(SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            return world.TryClearInventory(target.ObjectId) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        private static byte ApplyVariation(SceneWriteValues v, SceneWriteTarget target, ISceneWriteWorldObjects world)
        {
            if (target == null || target.ObjectId == 0L)
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryInt(VariationIndexName, out int index, out _) || index < 0 || index > MaximumVariationIndex)
                return SceneWriteWire.ApplierRefusedCode;
            return world.TrySetVariation(target.ObjectId, index) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>Registers the eight appliers. False when the registry refuses one (a kind already registered).</summary>
        /// <summary>Flow_UpdateRefugeeHappiness: the node's happiness delta and update mode (a RefugeeCamp enum member, by name).</summary>
        public const string UpdateRefugeeHappinessKind = "Flow_UpdateRefugeeHappiness";

        /// <summary>The request and node name of Flow_UpdateRefugeeHappiness' delta port.</summary>
        public const string HappinessDeltaName = "happiness delta";

        /// <summary>The request and node name of Flow_UpdateRefugeeHappiness' update mode port.</summary>
        public const string HappinessModeName = "update mode";

        /// <summary>The largest magnitude of a happiness delta the host accepts. The camp's own happiness range is 0 to 1000.</summary>
        public const float MaximumHappinessDelta = 1000f;

        /// <summary>The two update modes of RefugeesCampEngine.UpdateHappinessItemsMode, by name.</summary>
        public static bool IsHappinessModeName(string name) => name == "ItemUpdatesGameRes" || name == "GameResUpdatesItem";

        /// <summary>
        /// Flow_UpdateRefugeeHappiness: the camp's native update with the node's delta and mode. A delta that is not a finite number within
        /// the bound, or a mode outside the enum, is refused before the call.
        /// </summary>
        private static byte ApplyRefugeeHappiness(SceneWriteValues v, ISceneWriteCampaign campaign)
        {
            if (!v.TryText(HappinessDeltaName, out string deltaText, out _) ||
                !v.TryText(HappinessModeName, out string mode, out bool modeFromNode))
                return SceneWriteWire.ApplierRefusedCode;
            if (!float.TryParse(deltaText, System.Globalization.NumberStyles.Float, CultureInfo.InvariantCulture, out float delta) ||
                float.IsNaN(delta) || float.IsInfinity(delta) || Math.Abs(delta) > MaximumHappinessDelta)
                return SceneWriteWire.ApplierRefusedCode;
            if (!modeFromNode && !IsHappinessModeName(mode))
                return SceneWriteWire.ApplierRefusedCode;
            return campaign.TryUpdateRefugeeHappiness(delta, mode) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
        }

        /// <summary>FLow_RemoveNPCFromKnownNPCList: the request and node name of the record's ID port.</summary>
        public const string RemoveNPCFromKnownNPCListKind = "FLow_RemoveNPCFromKnownNPCList";

        /// <summary>The request and node name of the known NPC ID port.</summary>
        public const string KnownNPCIdName = "NPC ID";

        /// <summary>Flow_PlaceRoadForTent and Refugees.Flow_AddPlaceItemsToTent: the tent is the policy's admitted target.</summary>
        public const string PlaceRoadForTentKind = "Flow_PlaceRoadForTent";

        /// <summary>The kind of Refugees.Flow_AddPlaceItemsToTent (its node class name).</summary>
        public const string AddPlaceItemsToTentKind = "Flow_AddPlaceItemsToTent";

        /// <summary>The request and node name of the tent port both tent kinds read.</summary>
        public const string TentWGOName = "Tent WGO";

        /// <summary>
        /// Registers the two tent families. Each needs the tent the policy admitted as its target, and changes nothing else on the host
        /// than the native call. False when the registry refuses one.
        /// </summary>
        public static bool RegisterRefugeeTents(SceneWriteApplierRegistry registry, ISceneWriteWorldObjects world)
        {
            if (registry == null || world == null)
                return false;

            bool ok = true;
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(PlaceRoadForTentKind, new[] { TentWGOName },
                (v, target) => target == null || target.ObjectId == 0L || !world.TryPlaceRoadForTent(target.ObjectId)
                    ? SceneWriteWire.ApplierRefusedCode : SceneWriteWire.AppliedCode));
            ok &= registry.TryAddApplier(new SceneWriteTargetedApplier(AddPlaceItemsToTentKind, new[] { TentWGOName },
                (v, target) => target == null || target.ObjectId == 0L || !world.TryAddPlaceItemsToTent(target.ObjectId)
                    ? SceneWriteWire.ApplierRefusedCode : SceneWriteWire.AppliedCode));
            return ok;
        }

        /// <summary>Flow_GetIdlePoint: the request's pick name and the prefix; the node's list of personal points is a listed field.</summary>
        public const string GetIdlePointKind = "Flow_GetIdlePoint";

        /// <summary>The request and node name of the pick (the node's "Point Name" output, which the guest picked natively).</summary>
        public const string IdlePointPickName = "Point Name";

        /// <summary>The request and node name of the points prefix port.</summary>
        public const string IdlePointPrefixName = "Points Prefix";

        /// <summary>The node field the index lists for Flow_GetIdlePoint (its personal point names).</summary>
        public const string PersonalPointsField = SceneWriteNodeLists.GetIdlePointPersonalField;

        /// <summary>The prefix of a personal idle point, read by the native node (the node's own "personal_" check).</summary>
        public const string IdlePersonalPrefix = "personal_";

        /// <summary>
        /// Flow_GetIdlePoint, the guest's pick checked on the host (note EF). Targets: the stock object, then the NPC. The pick is
        /// accepted only when the node's own list holds it (a personal point of the NPC), or when it is a stock point of the prefix within
        /// the stock's max_idle_points (the native stock branch's candidates). Either way it must read 0 on the host; the host then sets
        /// it to 1 and frees the NPC's previous point as the node does. Every read happens before the first change.
        /// </summary>
        public static byte ApplyIdlePick(SceneWriteValues v, SceneWriteTarget[] targets, ISceneWriteWorldObjects world,
            ISceneWriteStockWorld stock)
        {
            if (targets == null || targets.Length != 2 || targets[0] == null || targets[1] == null ||
                targets[0].ObjectId == 0L || targets[1].ObjectId == 0L || targets[0].ObjectId == targets[1].ObjectId)
                return SceneWriteWire.ApplierRefusedCode;
            SceneWriteTarget stockTarget = targets[0];
            SceneWriteTarget npc = targets[1];
            if (!v.TryText(IdlePointPickName, out string pick, out _) || !IsParamNameShape(pick) ||
                !v.TryText(IdlePointPrefixName, out string prefix, out _) || !IsParamNameShape(prefix))
                return SceneWriteWire.ApplierRefusedCode;
            if (!v.TryGet(PersonalPointsField, out string personalText, out bool listFromNode) || !listFromNode ||
                !SceneWriteNodeLists.TryDecode(personalText, out string[] personal))
                return SceneWriteWire.ApplierRefusedCode;

            // Every read first, so a refusal changes nothing.
            if (!stock.TryReadCurGDPoint(npc.ObjectId, out string previous) || previous == null ||
                !stock.TryReadParam(npc.ObjectId, previous, out float previousOnNpc) ||
                !stock.TryReadParam(stockTarget.ObjectId, previous, out float previousOnStock))
                return SceneWriteWire.ApplierRefusedCode;
            bool personalBranch = Array.IndexOf(personal, pick) >= 0;
            if (personalBranch)
            {
                if (!stock.TryReadParam(npc.ObjectId, pick, out float free) || Math.Round(free) != 0d)
                    return SceneWriteWire.ApplierRefusedCode;
            }
            else
            {
                if (!pick.StartsWith(prefix, StringComparison.Ordinal) ||
                    !int.TryParse(pick.Substring(prefix.Length), System.Globalization.NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                    index < 1 || !stock.TryReadParam(stockTarget.ObjectId, MaxIdlePointsParam, out float max) || index > Math.Round(max) ||
                    !stock.TryReadParam(stockTarget.ObjectId, pick, out float freeStock) || Math.Round(freeStock) != 0d)
                    return SceneWriteWire.ApplierRefusedCode;
            }

            // The pick, then the free of the NPC's previous point (the node's order). Each step after the first is a partial change.
            long pickTarget = personalBranch ? npc.ObjectId : stockTarget.ObjectId;
            if (!world.TrySetParam(pickTarget, pick, 1f))
                return SceneWriteWire.ApplierRefusedCode;
            if (previous.StartsWith(prefix, StringComparison.Ordinal))
            {
                if (Math.Round(previousOnStock) == 1d && !world.TrySetParam(stockTarget.ObjectId, previous, 0f))
                    throw new InvalidOperationException("An idle point free was refused after the pick applied.");
            }
            else if (previous.StartsWith(IdlePersonalPrefix, StringComparison.Ordinal))
            {
                if (Math.Round(previousOnNpc) == 1d && !world.TrySetParam(npc.ObjectId, previous, 0f))
                    throw new InvalidOperationException("An idle point free was refused after the pick applied.");
            }

            return SceneWriteWire.AppliedCode;
        }

        /// <summary>
        /// Registers the applier of Flow_LockCraftList (slice P2C-S12). It needs the host's node index for the node's own craft list, which
        /// is no literal (<see cref="SceneWriteCraftLists"/>), so it is registered apart from <see cref="Register"/>. The index is given as a
        /// function, read at each write, so a write always reads the graphs of the session installed now. False when an argument is missing
        /// or the registry refuses the kind.
        /// </summary>
        public static bool RegisterCraftLists(SceneWriteApplierRegistry registry, ISceneWriteCampaign campaign,
            Func<SceneWriteCraftListReader> craftLists)
        {
            if (registry == null || campaign == null || craftLists == null)
                return false;
            return registry.TryAddApplier(new SceneWriteRequestApplier(LockCraftListKind, new string[0],
                (request, v) => ApplyLockCraftList(request, campaign, craftLists)));
        }

        /// <summary>
        /// Flow_LockCraftList: the host reads the node's list from its own graph (never from the request), checks every id's shape, and
        /// only then locks each id it does not already lock, in the node's order. A refusal before the first lock changes nothing. An id
        /// the host already locks is skipped, so a repeated firing, or an id the list holds twice, never grows locked_crafts (the native
        /// call would add it again, and the list means the same either way). The ids are not checked against the game's craft data, as the
        /// native node does not check them (see <see cref="SceneWriteCraftLists"/>). A lock refused after an earlier one is a partial
        /// change, so it throws, and the registry keeps the write reserved.
        /// </summary>
        private static byte ApplyLockCraftList(SceneWriteRequest request, ISceneWriteCampaign campaign,
            Func<SceneWriteCraftListReader> craftLists)
        {
            if (request == null || string.IsNullOrEmpty(request.Graph) || request.NodeIndex == 0U ||
                !string.Equals(request.Kind, LockCraftListKind, StringComparison.Ordinal) ||
                (request.Literals != null && request.Literals.Length > 0) ||
                (request.TargetIds != null && request.TargetIds.Length > 0))
                return SceneWriteWire.ApplierRefusedCode;
            SceneWriteCraftListReader read = craftLists();
            if (read == null || !read(request.Graph, request.NodeIndex, out string[] ids) || !SceneWriteCraftLists.IsCraftIdList(ids))
                return SceneWriteWire.ApplierRefusedCode;
            int locked = 0;
            foreach (string id in ids)
            {
                if (campaign.IsCraftLockedForever(id))
                    continue;
                if (!campaign.TryLockCraftForever(id))
                {
                    if (locked == 0)
                        return SceneWriteWire.ApplierRefusedCode;
                    throw new InvalidOperationException("A craft lock was refused after an earlier one applied.");
                }

                locked++;
            }

            return SceneWriteWire.AppliedCode;
        }

        public static bool Register(SceneWriteApplierRegistry registry, ISceneWriteCampaign campaign, ISceneWriteGameData data)
        {
            if (registry == null || campaign == null || data == null)
                return false;

            bool ok = true;
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(UnlockPhraseKind, new[] { "Phrase" }, v =>
            {
                if (!v.TryText("Phrase", out string phrase, out bool fromNode) || (!fromNode && !IsPhraseShape(phrase)))
                    return SceneWriteWire.ApplierRefusedCode;
                campaign.UnlockPhrase(phrase);
                return SceneWriteWire.AppliedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(UnlockCraftKind, new[] { "Craft id" }, v =>
            {
                if (!v.TryText("Craft id", out string craft, out bool fromNode) || (!fromNode && !data.IsCraftId(craft)))
                    return SceneWriteWire.ApplierRefusedCode;
                campaign.UnlockCraft(craft);
                return SceneWriteWire.AppliedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(UnlockTechKind, new[] { "tech id", "silent?" }, v =>
            {
                // Only the silent path writes the campaign here. The dialog path belongs to the initiator's own screen.
                if (!v.TryText("tech id", out string tech, out bool fromNode) || (!fromNode && !data.IsTechId(tech)) ||
                    !v.TryFlag("silent?", out bool silent) || !silent)
                    return SceneWriteWire.ApplierRefusedCode;
                campaign.UnlockTech(tech);
                return SceneWriteWire.AppliedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(UnlockTechBranchKind, new[] { "Branch Type" }, v =>
            {
                if (!v.TryInt("Branch Type", out int branch, out bool fromNode) || (!fromNode && !data.IsTechBranchId(branch)))
                    return SceneWriteWire.ApplierRefusedCode;
                campaign.UnlockTechBranch(branch);
                return SceneWriteWire.AppliedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(BlackListPhraseKind, new[] { "Phrase" }, v =>
            {
                if (!v.TryText("Phrase", out string phrase, out bool fromNode) || (!fromNode && !IsPhraseShape(phrase)))
                    return SceneWriteWire.ApplierRefusedCode;
                campaign.AddPhraseToBlackList(phrase);
                return SceneWriteWire.AppliedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(AddPhraseToBlacklistKind, new[] { "Phrase ID", "remove" }, v =>
            {
                // An empty phrase is refused by the native node, which logs and writes nothing.
                if (!v.TryText("Phrase ID", out string phrase, out bool fromNode) || (!fromNode && !IsPhraseShape(phrase)) ||
                    !v.TryFlag("remove", out bool remove))
                    return SceneWriteWire.ApplierRefusedCode;
                if (remove)
                    campaign.RemovePhraseFromBlackList(phrase);
                else
                    campaign.AddPhraseToBlackList(phrase);
                return SceneWriteWire.AppliedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(RevealCrafthKind,
                new[] { "craft_id", "silent?", "not_add_to_one_time?" }, v =>
            {
                // The native node adds the craft to the one-time list unless not_add_to_one_time is set. Its dialog stays on the runner.
                if (!v.TryText("craft_id", out string craft, out bool fromNode) || (!fromNode && !data.IsCraftId(craft)) ||
                    !v.TryFlag("silent?", out _) || !v.TryFlag("not_add_to_one_time?", out bool notAdd) || notAdd)
                    return SceneWriteWire.ApplierRefusedCode;
                campaign.AddOneTimeCraft(craft);
                return SceneWriteWire.AppliedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(CampMusicKind, new[] { "Music Type" }, v =>
            {
                // The native node sets the camp's music from its Music Type input. A name outside the enum is refused before the call.
                if (!v.TryText("Music Type", out string music, out _) || !IsCampMusicName(music))
                    return SceneWriteWire.ApplierRefusedCode;
                return campaign.TrySetCampMusic(music) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(UpdateRefugeeHappinessKind,
                new[] { HappinessDeltaName, HappinessModeName }, v => ApplyRefugeeHappiness(v, campaign)));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(RemoveNPCFromKnownNPCListKind, new[] { KnownNPCIdName }, v =>
            {
                // The node names one record. An ID the game's data does not carry is refused, so a missing record changes nothing.
                if (!v.TryText(KnownNPCIdName, out string npcId, out bool fromNode) || (!fromNode && !IsObjectIdShape(npcId)) ||
                    !campaign.TryRemoveKnownNpc(npcId))
                    return SceneWriteWire.ApplierRefusedCode;
                return SceneWriteWire.AppliedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(LockCraftKind, new[] { "Craft id" }, v =>
            {
                // The native node locks the craft its Craft id input names. A computed ID must be a craft the game's data holds.
                if (!v.TryText("Craft id", out string craft, out bool fromNode) || (!fromNode && !data.IsCraftId(craft)))
                    return SceneWriteWire.ApplierRefusedCode;
                campaign.LockCraft(craft);
                return SceneWriteWire.AppliedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(EnableGlobalCraftControlKind, new[] { "Enabled" }, v =>
            {
                // The node writes its Enabled input to the save flag. Text that is neither true nor false is no flag, and is refused.
                if (!v.TryFlag("Enabled", out bool enabled))
                    return SceneWriteWire.ApplierRefusedCode;
                return campaign.TrySetGlobalCraftControl(enabled) ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode;
            }));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(StartCampLiveKind, new string[0],
                v => campaign.TrySetCampLive() ? SceneWriteWire.AppliedCode : SceneWriteWire.ApplierRefusedCode));
            ok &= registry.TryAddApplier(new SceneWriteFamilyApplier(TavernAddGDPointKind, new[] { SceneWriteGDPointRequest.Name }, v =>
            {
                // The node adds one GD point to the tavern engine. A tag that is not a computed GD point tag is refused before the call.
                if (!v.TryText(SceneWriteGDPointRequest.Name, out string tag, out bool fromNode) || (!fromNode && !IsGDPointTagShape(tag)) ||
                    !campaign.TryAddTavernGDPoint(tag))
                    return SceneWriteWire.ApplierRefusedCode;
                return SceneWriteWire.AppliedCode;
            }));
            return ok;
        }
    }

    /// <summary>
    /// The pure rules of the two movement families (notes CS, DC). Each guest-side decision and each host-side refusal reads one of
    /// these, so the tests exercise the same rule the game does.
    /// </summary>
    internal static class SceneWriteWorldMovementRules
    {
        /// <summary>
        /// A shared target is a world object that is not a player character's: its state is shared. A player's position and
        /// animation are personal (note CS, the player lanes carry them), so nothing names a player's object.
        /// </summary>
        public static bool IsSharedTarget(long uniqueId, bool isPlayer, bool hasPlayerComponent)
        {
            return uniqueId > 0L && !isPlayer && !hasPlayerComponent;
        }

        /// <summary>
        /// The guest sends a teleport only from the running teleport node, on a guest, for a shared target the node's Who port holds.
        /// An unfed port teleports the local player, which is personal, so nothing is sent for it.
        /// </summary>
        public static bool TeleportSendMayTake(string frameKind, bool guestRun, bool sharedTarget, bool nodeActsOnTarget)
        {
            return string.Equals(frameKind, SceneWriteFamilyAppliers.TeleportWGOKind, StringComparison.Ordinal) &&
                guestRun && sharedTarget && nodeActsOnTarget;
        }

        /// <summary>
        /// The guest sends a stop from the running stop node, on a guest, for a shared NPC the node's WGO port holds. A walk the runner
        /// holds is not sent here: its stop already goes through the story walk stop lane (sub-type 22, NoteStoryWalkInterrupted).
        /// </summary>
        public static bool StopSendMayTake(string frameKind, bool guestRun, bool sharedTarget, bool isNpc, bool nodeActsOnTarget,
            bool runnerHoldsStoryWalk)
        {
            return string.Equals(frameKind, SceneWriteFamilyAppliers.StopAnyMovementKind, StringComparison.Ordinal) &&
                guestRun && sharedTarget && isNpc && nodeActsOnTarget && !runnerHoldsStoryWalk;
        }

        /// <summary>The host stops its NPC only when no machine holds a walk lease on it (a story walk or a schedule walk).</summary>
        public static bool HostMayStop(bool walkLeased)
        {
            return !walkLeased;
        }

        /// <summary>
        /// The host places an NPC for a scene (Flow_RemoveNPCToStock, Flow_SpawnNPCFromStock) only when no machine holds a walk lease on it.
        /// A placement under a lease would cut that walk short on every machine, so it is refused, as a stop is.
        /// </summary>
        public static bool NpcPlacementMayApply(bool walkLeased)
        {
            return !walkLeased;
        }

        /// <summary>
        /// A teleport the scene lane carries is not also streamed as a cutscene actor (note DC): the host skips the registration while it
        /// applies one, and a guest skips it when the lane takes its native teleport. Otherwise the existing registration stays.
        /// </summary>
        public static bool SuppressesCutsceneRegistration(bool hostApplying, bool guestLaneTakes)
        {
            return hostApplying || guestLaneTakes;
        }
    }

    /// <summary>
    /// Tells the first native LockCraftForever call of one run of a Flow_LockCraftList node from the rest (slice P2C-S12). The node
    /// calls LockCraftForever once per id of its list, in order, inside one flow input, and the guest sends one write for the whole
    /// run: the host reads the list itself. The guest's capture runs after each call and asks <see cref="TakesFirstCall"/>. A call is
    /// the first of a run when it is the node's first id and the tracker is not in the middle of that node's list. The tracker follows
    /// the list position of the running node, so two runs of one node, or two nodes, are told apart; a run that stopped early leaves
    /// it out of step, and the next call of the node's first id starts a run again. A call that matches no position of the list is never
    /// taken. It holds the node by reference only and runs on the Unity main thread only.
    /// </summary>
    internal sealed class SceneWriteCraftListRun
    {
        private object node;
        private int position;

        /// <summary>True for the first call of a run. <paramref name="ids"/> is the running node's own list, in order.</summary>
        public bool TakesFirstCall(object runningNode, IList<string> ids, string craftId)
        {
            if (runningNode == null || ids == null || ids.Count == 0 || craftId == null)
            {
                node = null;
                position = 0;
                return false;
            }

            if (!ReferenceEquals(node, runningNode))
            {
                node = runningNode;
                position = 0;
            }

            if (position >= ids.Count || !string.Equals(ids[position], craftId, StringComparison.Ordinal))
                position = 0;
            if (!string.Equals(ids[position], craftId, StringComparison.Ordinal))
                return false;
            bool first = position == 0;
            position++;
            if (position >= ids.Count)
                position = 0;
            return first;
        }

        /// <summary>Forgets the node: a session reset or a scene's end.</summary>
        public void Clear()
        {
            node = null;
            position = 0;
        }
    }

    /// <summary>
    /// The one decision for a teleport (note DC). The prefix of the native TeleportToGDPoint decides once whether the scene lane takes
    /// the teleport, and stores it for that call. The cutscene registration reads the stored decision, and the postfix sends only when
    /// it says "takes". Nothing is recomputed after the native call, so the state the native call changes cannot split the two paths.
    /// Decisions nest by call (a teleport inside the native call gets its own frame). The game calls it on the Unity main thread only.
    /// </summary>
    internal static class SceneWriteTeleportLane
    {
        private static readonly System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<object, bool>> decisions =
            new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<object, bool>>();

        /// <summary>The number of open decisions. Zero once every call has ended.</summary>
        public static int Depth => decisions.Count;

        /// <summary>Stores the decision for one native call on <paramref name="key"/> (the object being teleported).</summary>
        public static void Begin(object key, bool takes)
        {
            decisions.Add(new System.Collections.Generic.KeyValuePair<object, bool>(key, takes));
        }

        /// <summary>The innermost stored decision for this key. False, with no decision, when none is stored.</summary>
        public static bool TryRead(object key, out bool takes)
        {
            for (int i = decisions.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(decisions[i].Key, key))
                {
                    takes = decisions[i].Value;
                    return true;
                }
            }

            takes = false;
            return false;
        }

        /// <summary>Removes the innermost decision for this key. False when none is stored.</summary>
        public static bool End(object key)
        {
            for (int i = decisions.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(decisions[i].Key, key))
                {
                    decisions.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }

        /// <summary>The postfix's question: the stored decision, and only that. True means the postfix sends.</summary>
        public static bool TakenAfterNative(object key)
        {
            return TryRead(key, out bool takes) && takes;
        }
    }

    /// <summary>
    /// The scene.write:v1 applier for a spawn kind (note DE). Its write creates the object on the host through
    /// <see cref="ISceneWriteWorldObjects.TrySpawn"/>, and answers the canonical ID. The generic Apply answers AppliedCode only for a
    /// spawn that has an ID, so no caller can take a created object for a write without one.
    /// </summary>
    internal sealed class SceneWriteSpawnApplier : ISceneWriteSpawnApplier
    {
        private readonly ISceneWriteWorldObjects world;
        private readonly ISceneWriteGameData data;

        public SceneWriteSpawnApplier(string kind, string[] computedNames, ISceneWriteWorldObjects world, ISceneWriteGameData data)
        {
            if (string.IsNullOrEmpty(kind))
                throw new ArgumentException("A kind is required.", nameof(kind));
            Kind = kind;
            ComputedNames = computedNames ?? new string[0];
            this.world = world ?? throw new ArgumentNullException(nameof(world));
            this.data = data ?? throw new ArgumentNullException(nameof(data));
        }

        public string Kind { get; }

        public string[] ComputedNames { get; }

        public byte Apply(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target)
        {
            byte code = ApplySpawn(request, nodeLiterals, out long spawnedId);
            return code == SceneWriteWire.AppliedCode && spawnedId <= 0L ? SceneWriteWire.ApplierRefusedCode : code;
        }

        public byte ApplySpawn(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, out long spawnedId)
        {
            return SceneWriteFamilyAppliers.ApplySpawn(request, nodeLiterals, world, data, out spawnedId);
        }
    }

    /// <summary>
    /// The scene.write:v1 applier of a refugee spawn (Refugees.Flow_SpawnNextRefugee, or its craft variant, note EI). Its write takes the
    /// host's queue head, spawns the canonical refugee and answers its ID, as <see cref="SceneWriteSpawnApplier"/> does for a spawn.
    /// </summary>
    internal sealed class SceneWriteRefugeeSpawnApplier : ISceneWriteSpawnApplier
    {
        private readonly ISceneWriteWorldObjects world;
        private readonly bool fromCraft;

        public SceneWriteRefugeeSpawnApplier(string kind, bool fromCraft, ISceneWriteWorldObjects world)
        {
            if (string.IsNullOrEmpty(kind))
                throw new ArgumentException("A kind is required.", nameof(kind));
            Kind = kind;
            this.fromCraft = fromCraft;
            this.world = world ?? throw new ArgumentNullException(nameof(world));
        }

        public string Kind { get; }

        public string[] ComputedNames => SceneWriteFamilyAppliers.SpawnNextRefugeeComputedNames;

        public byte Apply(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target)
        {
            byte code = ApplySpawn(request, nodeLiterals, out long spawnedId);
            return code == SceneWriteWire.AppliedCode && spawnedId <= 0L ? SceneWriteWire.ApplierRefusedCode : code;
        }

        public byte ApplySpawn(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, out long spawnedId)
        {
            return SceneWriteFamilyAppliers.ApplyRefugeeSpawn(request, nodeLiterals, world, fromCraft, out spawnedId);
        }
    }
}
