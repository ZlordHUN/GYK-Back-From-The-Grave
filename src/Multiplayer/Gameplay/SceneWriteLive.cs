using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using Steamworks;
using System.Globalization;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The live host reads and the install for scene.write:v1 (decision CS). The host installs these seams where it installs
    /// the scene start seams (SteamLobbyManager.TryCreateAndAdvertiseActorOperationSession, host only), and releases them at
    /// session end (SteamP2PManager.ClearLobbySession, which LeaveLobby reaches on host teardown). The applier registry holds
    /// the seven families of <see cref="SceneWriteFamilyAppliers"/>, bound to the host's save and the game's data. The pure
    /// parts live in <see cref="SceneWriteHostSeams"/>, <see cref="SceneWritePolicy"/> and <see cref="SceneWriteReach"/>.
    /// </summary>
    internal static class SceneWriteLive
    {
        /// <summary>Installs the seams for this host session. Called on the host only.</summary>
        public static void Install()
        {
            var appliers = SceneWriteApplierRegistry.Empty;
            // A registry that does not hold every family answers NotCovered for all of them (fail closed).
            if (!SceneWriteFamilyAppliers.Register(appliers, new Campaign(), new GameData()) ||
                !SceneWriteEnvironmentAppliers.Register(appliers, new HostEnvironment()) ||
                !SceneWriteFamilyAppliers.RegisterWorldParams(appliers, new WorldObjects()) ||
                !SceneWriteFamilyAppliers.RegisterWorldObjectStates(appliers, new WorldObjects()) ||
                !SceneWriteFamilyAppliers.RegisterWorldObjectLifecycle(appliers, new WorldObjects(), new GameData()) ||
                !SceneWriteFamilyAppliers.RegisterWorldSpawns(appliers, new WorldObjects(), new GameData()) ||
                !SceneWriteFamilyAppliers.RegisterWorldMovement(appliers, new WorldObjects()) ||
                !SceneWriteFamilyAppliers.RegisterStockFamilies(appliers, new WorldObjects(), new WorldObjects(), new GameData()) ||
                !SceneWriteFamilyAppliers.RegisterInventoryFamilies(appliers, new WorldObjects(), new GameData()) ||
                !SceneWriteFamilyAppliers.RegisterRefugeeTents(appliers, new WorldObjects()) ||
                !SceneWriteFamilyAppliers.RegisterTavernEvents(appliers, new Campaign(), new WorldObjects()) ||
                !SceneWriteFamilyAppliers.RegisterCraftLists(appliers, new Campaign(), InstalledCraftLists) ||
                !SceneObjectGraphChainApplier.Register(appliers, SceneObjectGraphChainLive.Instance))
                appliers = SceneWriteApplierRegistry.Empty;
            SceneWriteHostSeams.Install(SceneWriteHostSeams.Build(SceneWriteGameGraphLoader.Load, new Facts(), appliers));
        }

        /// <summary>
        /// True on a guest's game in a session: the client sender is up and this game is not the host. The sender and the captures
        /// read it the same way, so no capture runs on the host, a single player game or offline play.
        /// </summary>
        internal static bool IsGuestRun()
        {
            return HostCommandClientSender.Current != null &&
                !(OnlineCoopManager.Instance != null && OnlineCoopManager.Instance.IsHost);
        }

        /// <summary>
        /// The tag of the GD point whose GameObject is <paramref name="gameObject"/>, when exactly one registry point has that object
        /// and that tag, and the tag is unique in the registry. Null otherwise, so a capture sends nothing it cannot name.
        /// </summary>
        internal static string GDPointTagOf(GameObject gameObject)
        {
            if (gameObject == null || WorldMap.gd_points == null)
                return null;
            string tag = null;
            int objectMatches = 0;
            foreach (GDPoint point in WorldMap.gd_points)
            {
                if (point == null)
                    return null;
                if (ReferenceEquals(point.gameObject, gameObject))
                {
                    objectMatches++;
                    tag = point.gd_tag;
                }
            }

            if (objectMatches != 1 || string.IsNullOrEmpty(tag))
                return null;
            int tagMatches = 0;
            foreach (GDPoint point in WorldMap.gd_points)
            {
                if (string.Equals(point.gd_tag, tag, StringComparison.Ordinal))
                    tagMatches++;
            }

            return tagMatches == 1 ? tag : null;
        }

        /// <summary>
        /// The craft list reader of the host's installed node index (slice P2C-S12): the same index, and so the same graph copies, that the
        /// policy read the node from. Null when no seams are installed, so the write is refused.
        /// </summary>
        private static SceneWriteCraftListReader InstalledCraftLists()
        {
            var index = SceneWriteHostSeams.Current.NodeIndex as SceneWriteNodeIndex;
            return index == null ? null : new SceneWriteCraftListReader(index.TryReadCraftList);
        }

        /// <summary>Session end or host teardown: the node index forgets its graphs and the seams are uninstalled.</summary>
        public static void Release()
        {
            SceneWriteHostSeams.Release();
        }

        /// <summary>
        /// The graph is in the scene's shared-write reach, read from the committed catalog. The host's gate and the guest's
        /// sender both read it here, so the two sides cannot disagree about the reach.
        /// </summary>
        internal static bool GraphInSharedWriteReach(string scene, string graph)
        {
            // An object-graph token (decision 116, note GG) reaches only its reviewed graph, under its own key.
            if (SceneObjectGraphs.IsObjectKey(scene))
                return SceneObjectGraphs.GraphInReach(SceneObjectGraphs.TryParseKey(scene, out string head, out long _) ? head : null, graph);
            return StoryCatalogRuntime.IsGraphInSharedWriteReach(scene, graph);
        }

        /// <summary>The host's own save and its tech sync. Each call is the native method the node calls.</summary>
        private sealed class Campaign : ISceneWriteCampaign
        {
            private static GameSave Save => MainGame.me.save;

            private static Action MarkDirty => () => TechSync.Instance?.MarkDirty();

            public void UnlockPhrase(string phrase) => Save.UnlockPhrase(phrase);

            public void UnlockCraft(string craftId) => Save.UnlockCraft(craftId);

            public void LockCraft(string craftId) => Save.LockCraft(craftId);

            /// <summary>The host's locked_crafts already holds the craft. No game running reads as not locked, and the lock then refuses.</summary>
            public bool IsCraftLockedForever(string craftId)
            {
                return MainGame.game_started && MainGame.me != null && MainGame.me.save != null &&
                    Save.locked_crafts != null && Save.locked_crafts.Contains(craftId);
            }

            /// <summary>
            /// Flow_LockCraftList's native call, GameSave.LockCraftForever, on the host's save. The tech sync mark comes from the game's own
            /// postfix on that method (TechSyncPatches), as for Flow_LockCraft, so the tech snapshot carries locked_crafts to every member.
            /// </summary>
            public bool TryLockCraftForever(string craftId)
            {
                if (!MainGame.game_started || MainGame.me == null || MainGame.me.save == null || Save.locked_crafts == null)
                    return false;
                Save.LockCraftForever(craftId);
                return true;
            }

            /// <summary>
            /// Flow_EnableGlobalCraftControl's native write on the host's save, then the tech sync mark. The node's own postfix marks
            /// the sync only on the running node, so the host marks it here; the tech snapshot then carries the flag to members.
            /// No game running, no write.
            /// </summary>
            public bool TrySetGlobalCraftControl(bool enabled)
            {
                if (!MainGame.game_started || MainGame.me == null || MainGame.me.save == null)
                    return false;
                Save.has_global_craft_control = enabled;
                MarkDirty();
                return true;
            }

            public void UnlockTech(string techId) => Save.UnlockTech(techId);

            public void UnlockTechBranch(int branchId) => Save.UnlockTechBranch(branchId);

            public void AddPhraseToBlackList(string phrase) => Save.AddPhraseToBlackList(phrase);

            public void RemovePhraseFromBlackList(string phrase)
            {
                StoryFlowSharedWrites.RemoveBlacklistedPhrase(Save.black_list_of_phrases, phrase, MarkDirty);
            }

            public void AddOneTimeCraft(string craftId)
            {
                StoryFlowSharedWrites.OneTimeCraftsForWrite(Save.completed_one_time_crafts, MarkDirty).Add(craftId);
            }

            /// <summary>
            /// Flow_CampMusic's native call on the host's camp. The camp's own DLC sync marks itself dirty in its postfix, so the host
            /// sends the camp snapshot. A camp that is not running, or a name outside the enum, changes nothing.
            /// </summary>
            /// <summary>
            /// Flow_UpdateRefugeeHappiness' native call on the host's camp. The camp's DLC sync marks itself dirty in its postfix, as for
            /// the camp music. No camp running, or a call that throws, changes nothing the write reports as applied.
            /// </summary>
            public bool TryUpdateRefugeeHappiness(float delta, string modeName)
            {
                if (!MainGame.game_started || DLCRefugees.RefugeesCampEngine.instance == null)
                    return false;
                DLCRefugees.RefugeesCampEngine.UpdateHappinessItemsMode mode;
                switch (modeName)
                {
                    case "ItemUpdatesGameRes": mode = DLCRefugees.RefugeesCampEngine.UpdateHappinessItemsMode.ItemUpdatesGameRes; break;
                    case "GameResUpdatesItem": mode = DLCRefugees.RefugeesCampEngine.UpdateHappinessItemsMode.GameResUpdatesItem; break;
                    default: return false;
                }

                try
                {
                    DLCRefugees.RefugeesCampEngine.instance.UpdateRefugeeCampValues(delta, mode);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            /// <summary>
            /// FLow_RemoveNPCFromKnownNPCList's native call on the host's known NPC list. The record must exist on the host: a record it does not
            /// hold is refused before the call.
            /// </summary>
            public bool TryRemoveKnownNpc(string npcId)
            {
                KnownNPCList known = MainGame.me?.save?.known_npcs;
                if (known == null || known.GetNPC(npcId) == null)
                    return false;
                known.RemoveNPC(npcId);
                return true;
            }

            /// <summary>
            /// Flow_StartCampLive's lasting flags on the host's camp data: is_camp_living and camp_was_started_at_once. The native call also
            /// sets the runner's camp_is_live parameter; that is the runner's own state, so the host does not set it for a guest.
            /// </summary>
            public bool TrySetCampLive()
            {
                if (!MainGame.game_started || DLCRefugees.RefugeesCampEngine.instance == null)
                    return false;
                DLCRefugees.RefugeeCampData camp = MainGame.me?.save?.refugees_camp_data;
                if (camp == null)
                    return false;
                camp.is_camp_living = true;
                camp.camp_was_started_at_once = true;
                return true;
            }

            /// <summary>
            /// Flow_TavernEngineAddGDPoint's native call on the host's tavern engine: AddGDPoint for the one registry point with this tag. The
            /// engine adds the point's number and its lock; the call changes nothing when the engine refuses the point (for example, the number
            /// is already listed), which this method reports as refused.
            /// </summary>
            public bool TryAddTavernGDPoint(string gdTag)
            {
                PlayersTavernEngine engine = MainGame.game_started ? MainGame.me?.save?.players_tavern_engine : null;
                if (engine == null || string.IsNullOrEmpty(gdTag) || WorldMap.gd_points == null)
                    return false;
                GDPoint point = null;
                int matches = 0;
                foreach (GDPoint candidate in WorldMap.gd_points)
                {
                    if (candidate != null && string.Equals(candidate.gd_tag, gdTag, StringComparison.Ordinal))
                    {
                        point = candidate;
                        matches++;
                    }
                }

                if (matches != 1)
                    return false;
                int before = engine.GetAvailablePointsList().Count;
                engine.AddGDPoint(point);
                return engine.GetAvailablePointsList().Count == before + 1;
            }

            public bool TrySetCampMusic(string musicName)
            {
                if (!MainGame.game_started)
                    return false;
                DLCRefugees.RefugeeCampMusic music;
                switch (musicName)
                {
                    case "Default": music = DLCRefugees.RefugeeCampMusic.Default; break;
                    case "Sad": music = DLCRefugees.RefugeeCampMusic.Sad; break;
                    case "Happy": music = DLCRefugees.RefugeeCampMusic.Happy; break;
                    default: return false;
                }

                try
                {
                    DLCRefugees.RefugeesCampEngine.instance.SetCampMusic(music);
                    return true;
                }
                catch (Exception)
                {
                    // The native write did not complete: the host's camp keeps its value and the write is refused.
                    return false;
                }
            }

            /// <summary>
            /// Flow_TavernEngineRemoveVisitors' native call on the host's engine (TemporarilyRemoveVisitors, or PlaceVisitorsBackAfterEvent when
            /// placeBack is set). The host's own postfix announce is suppressed: the applier sends the notice.
            /// </summary>
            public bool TryMoveTavernVisitors(bool placeBack)
            {
                PlayersTavernEngine engine = MainGame.game_started ? MainGame.me?.save?.players_tavern_engine : null;
                if (engine == null)
                    return false;
                return TavernEventNoticeHost.RunNative(() =>
                {
                    if (placeBack)
                        engine.PlaceVisitorsBackAfterEvent();
                    else
                        engine.TemporarilyRemoveVisitors();
                });
            }

            /// <summary>
            /// Flow_TavernEventSpawnVisitors' whole body on the host (decompiled FlowCanvas/Nodes/Flow_TavernEventSpawnVisitors.cs), in the
            /// node's own order and with its own loops (a do-while that runs its count plus one). Every list is planned first, so a plan
            /// over the notice bound changes nothing. Visitors get is_in_event; viewers get is_in_event and is_custom_anim.
            /// </summary>
            public bool TrySpawnTavernVisitors(string eventName, System.Collections.Generic.List<TavernEventNoticeWire.Entry> spawned)
            {
                if (spawned == null || spawned.Count != 0 || !MainGame.game_started || MainGame.me?.save?.players_tavern_engine == null ||
                    MainGame.me.world_root == null || MainGame.me.player == null)
                    return false;
                TavernEventDefinition data = GameBalance.me.GetData<TavernEventDefinition>(eventName);
                if (data == null)
                    return false;
                PlayersTavernEngine engine = MainGame.me.save.players_tavern_engine;
                if (engine.TAVERN_VISITORS == null || engine.TAVERN_VISITORS.Length == 0)
                    return false;

                int num = Mathf.FloorToInt(data.visitors_count.EvaluateFloat(null, MainGame.me.player));
                int num2 = Mathf.FloorToInt(data.viewers_count.EvaluateFloat(null, MainGame.me.player));
                System.Collections.Generic.List<string> availableIdlePoints = engine.GetAvailableIdlePoints(data);
                var list = new System.Collections.Generic.List<GDPoint>();
                var visitorPoints = new System.Collections.Generic.List<GDPoint>();
                foreach (string tag in availableIdlePoints)
                {
                    GDPoint point = WorldMap.GetGDPointByGDTag(tag, true, true);
                    if (point != null)
                        list.Add(point);
                }

                if (num >= availableIdlePoints.Count)
                {
                    visitorPoints.AddRange(list);
                }
                else if (list.Count > 0)
                {
                    int count = num;
                    do
                    {
                        int index = 0;
                        if (!data.idle_points_whitelist.Contains(list[0].gd_tag))
                            index = UnityEngine.Random.Range(0, list.Count);
                        visitorPoints.Add(list[index]);
                        list.RemoveAt(index);
                    }
                    while (count-- > 0 && list.Count > 0);
                }

                var viewerTags = new System.Collections.Generic.List<string>(data.viewers_points ?? new System.Collections.Generic.List<string>());
                var chosenViewerTags = new System.Collections.Generic.List<string>();
                if (num2 > 0 && viewerTags.Count > 0)
                {
                    if (num2 >= viewerTags.Count)
                    {
                        chosenViewerTags.AddRange(viewerTags);
                    }
                    else
                    {
                        int count2 = num2;
                        do
                        {
                            int index2 = UnityEngine.Random.Range(0, viewerTags.Count);
                            chosenViewerTags.Add(viewerTags[index2]);
                            viewerTags.RemoveAt(index2);
                        }
                        while (count2-- > 0 && viewerTags.Count > 0);
                    }
                }

                var viewerPoints = new System.Collections.Generic.List<GDPoint>();
                foreach (string tag in chosenViewerTags)
                {
                    GDPoint point = WorldMap.GetGDPointByGDTag(tag, true, true);
                    if (point != null)
                        viewerPoints.Add(point);
                }

                if (visitorPoints.Count + viewerPoints.Count > TavernEventNoticeWire.MaximumEntries)
                    return false;

                int maxExclusive = engine.TAVERN_VISITORS.Length;
                foreach (GDPoint point in visitorPoints)
                    spawned.Add(SpawnTavernVisitor(engine, point, false, maxExclusive));
                foreach (GDPoint point in viewerPoints)
                    spawned.Add(SpawnTavernVisitor(engine, point, true, maxExclusive));
                return spawned.Count > 0;
            }

            private static TavernEventNoticeWire.Entry SpawnTavernVisitor(PlayersTavernEngine engine, GDPoint point, bool viewer, int maxExclusive)
            {
                WorldGameObject wgo = GS.Spawn(engine.TAVERN_VISITORS[UnityEngine.Random.Range(0, maxExclusive)], point.transform, "npc_event_visitor");
                // A spawned object without a shared identity cannot be named to members: the host's copy has changed, so the
                // applier keeps the write reserved (an exception) rather than sending a partial notice.
                if (wgo == null || wgo.unique_id <= 0L)
                    throw new InvalidOperationException("A tavern event visitor was spawned without a shared identity.");
                wgo.OnCameToGDPoint(point);
                wgo.SetParam("is_in_event", 1f);
                byte flags = TavernEventNoticeWire.IsInEventFlag;
                if (viewer)
                {
                    wgo.SetParam("is_custom_anim", 1f);
                    flags |= TavernEventNoticeWire.IsCustomAnimFlag;
                }

                return new TavernEventNoticeWire.Entry(wgo.unique_id, flags);
            }

            /// <summary>The host's notice to the admitted members, except <paramref name="exceptSteamId"/> (see <see cref="TavernEventNoticeHost.Announce"/>).</summary>
            public bool TryAnnounceTavernEvent(byte operation, ulong exceptSteamId, System.Collections.Generic.IList<TavernEventNoticeWire.Entry> entries)
            {
                return TavernEventNoticeHost.Announce(operation, exceptSteamId, entries);
            }
        }

        /// <summary>
        /// The host's world objects for the parameter families. A write changes the object's params with the native method only; the
        /// WGO snapshot picks the change up at its next capture, since it compares each object's state, so nothing is marked here.
        /// A player character's object is refused again here (fail closed), as the policy refuses it before this runs.
        /// </summary>
        /// <summary>
        /// The host's environment and weather state (slice d-cov5w). Each method makes the native call the node makes, on the host's own
        /// save and engine. The host's weather stream then carries the change to every machine.
        /// </summary>
        private sealed class HostEnvironment : ISceneWriteEnvironment
        {
            public bool TrySetPreset(string presetName)
            {
                GameSave save = MainGame.me?.save;
                if (save == null || (!string.IsNullOrEmpty(presetName) && EnvironmentPreset.Load(presetName) == null))
                    return false;
                save.SetEnvironmentPreset(presetName);
                return true;
            }

            public bool TryChangeEnvironment(string teleportTag)
            {
                if (EnvironmentEngine.me == null || !SceneWriteEnvironmentAppliers.TryParseTeleportTag(teleportTag, out _))
                    return false;
                EnvironmentEngine.me.ChangeEnvironment(teleportTag);
                return true;
            }

            public bool TrySetGlobalState(string stateName)
            {
                EnvironmentEngine engine = EnvironmentEngine.me;
                if (engine == null || !SceneWriteEnvironmentAppliers.IsStateName(stateName))
                    return false;
                engine.SetEngineGlobalState((EnvironmentEngine.State)Enum.Parse(typeof(EnvironmentEngine.State), stateName));
                return true;
            }

            public bool TrySetWeatherForcedFlag(bool enableWeather)
            {
                EnvironmentEngine engine = EnvironmentEngine.me;
                if (engine == null)
                    return false;
                engine.weather_is_forced = !enableWeather;
                return true;
            }

            public bool TrySetWeatherForced(float rain, float wind, float fog)
            {
                EnvironmentEngine engine = EnvironmentEngine.me;
                if (engine == null || engine.states == null)
                    return false;
                foreach (SmartWeatherState state in engine.states)
                {
                    if (state == null)
                        continue;
                    switch (state.type)
                    {
                        case SmartWeatherState.WeatherType.Rain: state.forced_value = rain; break;
                        case SmartWeatherState.WeatherType.Fog: state.forced_value = fog; break;
                        case SmartWeatherState.WeatherType.Wind: state.forced_value = wind; break;
                        // The node's own LUT branch: the state is set to zero.
                        case SmartWeatherState.WeatherType.LUT: state.SetValueImmediate(0f); break;
                    }
                }
                return true;
            }

            public bool TryAddLocalWeatherState(string presetName, float startTime)
            {
                EnvironmentEngine engine = EnvironmentEngine.me;
                WeatherPreset preset = WeatherPreset.GetPreset(presetName);
                if (engine == null || preset == null)
                    return false;
                float time = Mathf.Abs(startTime) < 0.0001f ? MainGame.game_time : startTime;
                foreach (SwitchableWeatherState line in SwitchableWeatherState.GetStatesFromPreset(time, preset))
                    engine.AddLocalWeatherState(line);
                return true;
            }

            public bool TryRemoveLocalWeatherState(string presetName, float startTime, float decSeconds)
            {
                EnvironmentEngine engine = EnvironmentEngine.me;
                if (engine == null || WeatherPreset.GetPreset(presetName) == null)
                    return false;
                float time = Mathf.Abs(startTime) < 0.0001f ? MainGame.game_time : startTime;
                float decTimeK = TimeOfDay.FromSecondsToTimeK(decSeconds);
                if (decTimeK < 0.01f)
                    decTimeK = 0.1f;
                engine.TryRemoveLocalWeatherState(presetName, time, decTimeK);
                return true;
            }

            public bool TryAddForcedWeatherState(string weatherType, string lutAssetName, float value, float startTime,
                float atkSeconds, float flatSeconds, float decSeconds)
            {
                EnvironmentEngine engine = EnvironmentEngine.me;
                if (engine == null || !SceneWriteEnvironmentAppliers.IsWeatherTypeName(weatherType) ||
                    !SceneWriteEnvironmentAppliers.IsLutAssetName(lutAssetName))
                    return false;
                // The LUT is the game's own texture of that name. The weather snapshot resolves LUT names the same way.
                Texture2D lut = Resources.Load<Texture2D>(lutAssetName);
                if (lut == null)
                    return false;
                var type = (SmartWeatherState.WeatherType)Enum.Parse(typeof(SmartWeatherState.WeatherType), weatherType);
                engine.AddForcedWeatherState(new ForcedWeatherState(type, lut, value, startTime,
                    TimeOfDay.FromSecondsToTimeK(atkSeconds), TimeOfDay.FromSecondsToTimeK(flatSeconds),
                    TimeOfDay.FromSecondsToTimeK(decSeconds)));
                return true;
            }
        }

        private sealed class WorldObjects : ISceneWriteWorldObjects, ISceneWriteStockWorld
        {
            public bool TrySetParam(long objectId, string name, float value)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null)
                    return false;
                target.SetParam(name, value);
                return true;
            }

            public bool TryAddToParams(long objectId, string name, float value)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null)
                    return false;
                target.AddToParams(name, value);
                return true;
            }

            public bool TrySetCustomTag(long objectId, string tag)
            {
                // The node's own write: the object's custom_tag field. The WGO snapshot carries it to members (note d-cov5i).
                WorldGameObject target = Admitted(objectId);
                if (target == null)
                    return false;
                NativeWgoIdResolver.AssignCustomTag(target, tag);
                return true;
            }

            public bool TrySetScale(long objectId, float x, float y, float z)
            {
                // The node's own write: the object's transform scale (Flow_SetWGOScale). The WGO snapshot carries the scale to members.
                WorldGameObject target = Admitted(objectId);
                Transform transform = target?.GetComponent<Transform>();
                if (transform == null)
                    return false;
                transform.localScale = new Vector3(x, y, z);
                return true;
            }

            public bool TryDamage(long objectId, float amount, string direction)
            {
                // The node's own damage, on the admitted shared object (Flow_DoDamageToWGO). The native checks come first, as in the node.
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.is_dead || target.components.hp == null || !target.components.hp.enabled)
                    return false;
                if (!Enum.TryParse(direction, false, out Direction member) || !TryDamageAngle(member, out float angle))
                    return false;
                target.components.hp.DecHP(amount);
                if (target.components.character != null && target.components.character.enabled)
                    target.components.character.OnWasDamaged(angle);
                return true;
            }

            /// <summary>
            /// The native direction-to-angle map of Flow_DoDamageToWGO (its switch). None, IgnoreDirection, ToPlayer and Down give -90;
            /// any other value has no angle, so the caller refuses it.
            /// </summary>
            private static bool TryDamageAngle(Direction direction, out float angle)
            {
                switch (direction)
                {
                    case Direction.None:
                    case Direction.IgnoreDirection:
                    case Direction.ToPlayer:
                    case Direction.Down:
                        angle = -90f;
                        return true;
                    case Direction.Right:
                        angle = 0f;
                        return true;
                    case Direction.Up:
                        angle = 90f;
                        return true;
                    case Direction.Left:
                        angle = 180f;
                        return true;
                    default:
                        angle = 0f;
                        return false;
                }
            }

            public bool TryActivateSpawnersByTag(string tag)
            {
                // The node's own timers, run on the host (Flow_ActivateSpawners): each spawner's spawned mobs are destroyed, the list is
                // reset, and the spawner activates, one spawner each 0.1 s, as the node does. A tutorial spawner stays with its own lane.
                var spawners = WorldMap.GetMobSpawnersByCustomTag(tag);
                if (spawners == null || spawners.Count == 0)
                    return false;
                foreach (MobSpawner candidate in spawners)
                    if (candidate == null || CombatSync.IsTutorialSpawner(candidate))
                        return false;
                float delay = 0f;
                foreach (MobSpawner found in spawners)
                {
                    MobSpawner spawner = found;
                    GJTimer.AddTimer(delay, delegate
                    {
                        if (spawner.spawned_mobs != null && spawner.spawned_mobs.Count > 0)
                            foreach (WorldGameObject mob in new System.Collections.Generic.List<WorldGameObject>(spawner.spawned_mobs))
                                mob.DestroyMe();
                        spawner.spawned_mobs = new System.Collections.Generic.List<WorldGameObject>();
                        spawner.ActivateSpawner();
                    });
                    delay += 0.1f;
                }
                return true;
            }

            public bool TryRemoveStackedChurchVisitors()
            {
                // The node's own call, run on the host: the host's visitors are removed, and their destroys reach members (slice d-cov5j).
                WorldMap.TryRemoveStackedChurchVisitors();
                return true;
            }

            public bool TrySetAlwaysEnable(long objectId, bool enable)
            {
                // The node's own write: the chunk's always_active field of the object's ChunkedGameObject.
                WorldGameObject target = Admitted(objectId);
                ChunkedGameObject chunk = target?.GetComponent<ChunkedGameObject>();
                if (chunk == null)
                    return false;
                chunk.always_active = enable;
                return true;
            }

            public bool TryAddItem(long objectId, string itemId, int count)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.data == null)
                    return false;
                // The node's own call: AddToInventory of the item the request names (a plain item of that ID and count).
                return target.AddToInventory(new Item(itemId, count));
            }

            public bool TryHeldCount(long objectId, string itemId, out int held)
            {
                held = 0;
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.data == null)
                    return false;
                held = target.data.GetTotalCount(itemId, true);
                return true;
            }

            public bool TryRemoveItem(long objectId, string itemId, int count)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.data == null)
                    return false;
                // The held count is checked before the native removal, which would otherwise remove what it can.
                if (target.data.GetTotalCount(itemId, true) < count)
                    return false;
                // The node's own call: RemoveItem on the object's data, with no bag.
                return target.data.RemoveItem(new Item(itemId, count), 0, null);
            }

            public bool TryClearInventory(long objectId)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.data == null || target.data.inventory == null)
                    return false;
                // The node's own order: the inventory list is cleared, then the object is redrawn.
                target.data.inventory.Clear();
                target.Redraw(false, false, false);
                return true;
            }

            public bool TrySetVariation(long objectId, int index)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null)
                    return false;
                // The node's own call: SetVariationByIndex on the object.
                target.SetVariationByIndex(index);
                return true;
            }

            public bool TryAddInteractionEvent(long objectId, string eventId)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null)
                    return false;
                target.AddInteractionEvent(eventId);
                return true;
            }

            public bool TryRemoveInteractionEvent(long objectId, string eventId)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.custom_interaction_events == null)
                    return false;
                // The node's list removal, announced by the host (StoryFlowSharedWrites.RemoveInteractionEvent), then its redraw.
                StoryFlowSharedWrites.RemoveInteractionEvent(target.custom_interaction_events, eventId,
                    removed => SpawnSync.Instance?.NotifyInteractionEventRemoved(target, removed));
                target.RedrawBubble(null);
                return true;
            }

            public bool TryReadObjId(long objectId, out string objId)
            {
                // The object's ID, read as the node's lookup reads it (WorldGameObject.obj_id). False when the object does not resolve.
                WorldGameObject target = Admitted(objectId);
                objId = target?.obj_id;
                return target != null && objId != null;
            }

            /// <summary>
            /// Flow_SetDurabilityFoItems' loop on the host's grave: the durability of each GraveStone and GraveFence item, then the redraw.
            /// The node writes item.durability for those items only.
            /// </summary>
            public bool TrySetGraveDurability(long objectId, float durability)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.data == null || target.obj_def == null)
                    return false;
                foreach (Item item in target.data.inventory)
                {
                    if (item != null && item.definition != null &&
                        (item.definition.type == ItemDefinition.ItemType.GraveStone || item.definition.type == ItemDefinition.ItemType.GraveFence))
                        item.durability = durability;
                }

                target.Redraw(false, false, false);
                return true;
            }

            /// <summary>
            /// Flow_ProcessMerchantTraiding's pallet removal on the host: the same three item IDs the node sells, each removed by its own value.
            /// The host's total must equal the guest's sold count; otherwise nothing is removed.
            /// </summary>
            public bool TryRemoveMerchantSold(long objectId, int soldCount)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.data == null || target.data.inventory == null)
                    return false;
                var sold = new System.Collections.Generic.List<Item>();
                int count = 0;
                foreach (Item item in target.data.inventory)
                {
                    if (item != null && item.definition != null && SceneWriteFamilyAppliers.IsMerchantSoldItemId(item.id))
                    {
                        sold.Add(item);
                        count += item.value;
                    }
                }

                if (count != soldCount)
                    return false;
                foreach (Item item in sold)
                    target.data.RemoveItem(item.id, item.value, null);
                return true;
            }

            /// <summary>
            /// The host's refugee spawn (Refugees.Flow_SpawnNextRefugee, or the craft variant). The queue head must be the object the guest named.
            /// The native call pops it and spawns the refugee at a point made from (x, y, z). The point object is removed after the call.
            /// </summary>
            public bool TrySpawnNextRefugee(string headObjId, string headTag, string homeTag, bool fromCraft, float x, float y, float z,
                out long uniqueId)
            {
                uniqueId = 0L;
                DLCRefugees.RefugeesCampEngine engine = DLCRefugees.RefugeesCampEngine.instance;
                DLCRefugees.RefugeeCampData camp = MainGame.game_started ? MainGame.me?.save?.refugees_camp_data : null;
                if (engine == null || camp == null || MainGame.me.world_root == null || camp.refugee_to_spawn_ordered_list == null ||
                    camp.refugee_to_spawn_ordered_list.Count == 0)
                    return false;
                DLCRefugees.RefugeeInfo head = camp.refugee_to_spawn_ordered_list[0];
                if (head == null || !string.Equals(head.obj_id, headObjId, StringComparison.Ordinal) ||
                    !string.Equals(head.custom_tag, headTag, StringComparison.Ordinal))
                    return false;

                var point = new GameObject("scene_refugee_spawn_point");
                WorldGameObject spawned;
                try
                {
                    point.transform.position = new Vector3(x, y, z);
                    spawned = fromCraft
                        ? engine.SpawnNextRefugeeAtTransformFromCraft(point.transform)
                        : engine.SpawnNextRefugeeAtTransform(point.transform, homeTag);
                }
                finally
                {
                    UnityEngine.Object.Destroy(point);
                }

                if (spawned == null || spawned.unique_id <= 0L)
                    return false;
                uniqueId = spawned.unique_id;
                return true;
            }

            /// <summary>
            /// True when the host's object is an admitted tavern event visitor: its custom tag is one of the reviewed event tags.
            /// </summary>
            public bool IsEventVisitorTarget(long objectId)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.custom_tag == null)
                    return false;
                foreach (string tag in SceneWriteFamilyAppliers.EventVisitorTags)
                {
                    if (string.Equals(target.custom_tag, tag, StringComparison.Ordinal))
                        return true;
                }

                return false;
            }

            /// <summary>
            /// True when the host's object is one Flow_TavernWGOsClear removes: it is admitted, and the host's own lookup of one of the eight
            /// shapes finds it.
            /// </summary>
            public bool IsTavernClearTarget(long objectId)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null)
                    return false;
                foreach (SceneWriteFamilyAppliers.TavernClearShape shape in SceneWriteFamilyAppliers.TavernClearShapes)
                {
                    System.Collections.Generic.List<WorldGameObject> found =
                        WorldMap.FindWGOs(shape.Ids, new Vector2(shape.X, shape.Y), string.Empty);
                    if (found != null && found.Contains(target))
                        return true;
                }

                return false;
            }

            public bool TryDestroy(long objectId)
            {
                // The node's own call: DestroyMe. The host's destroy then reaches the members through the destroy lane.
                WorldGameObject target = Admitted(objectId);
                if (target == null)
                    return false;
                target.DestroyMe();
                return true;
            }

            public bool TryReplace(long objectId, string objId)
            {
                // The node's own calls, in its order: ReplaceWithObject(objId, false, -1), then Redraw(false, false, false).
                WorldGameObject target = Admitted(objectId);
                if (target == null)
                    return false;
                target.ReplaceWithObject(objId, false, -1);
                target.Redraw(false, false, false);
                return true;
            }

            public bool TrySpawn(SceneWriteSpawnCall call, out long uniqueId)
            {
                // The node's own call: GS.Spawn at the point. GS.Spawn reads only the point's position, so an anchor at the
                // coordinates stands in for the node's point, and it is destroyed after the call.
                uniqueId = 0L;
                if (call == null)
                    return false;
                WorldGameObject spawned;
                Transform anchor = new GameObject("scene.write spawn point").transform;
                try
                {
                    anchor.position = new Vector3(call.X, call.Y, call.Z);
                    spawned = GS.Spawn(call.ObjId, anchor, call.CustomTag ?? string.Empty);
                }
                finally
                {
                    UnityEngine.Object.Destroy(anchor.gameObject);
                }

                if (spawned == null || spawned.unique_id <= 0L)
                    return false;
                uniqueId = spawned.unique_id;
                // The origin is kept out of the settled broadcast of this object, which the origin takes from its own answer (SpawnSync).
                SpawnSync.Instance?.NoteSceneSpawnOrigin(uniqueId, call.OriginSteamId);
                return true;
            }

            public bool TrySetGDPointActive(string gdTag, bool enable)
            {
                if (!GDPointEventTarget.TryCapture(gdTag, out GDPointEventTarget point))
                    return false;
                // The same native path as the node: SetActive through the observed call (ZoneNavSync carries it to every machine).
                GDPointStateFlowPatch.ObserveSetActive(point.GameObject, enable);
                if (enable)
                {
                    // The node sorts the point's children when it enables one.
                    RoundAndSortComponent[] children = point.Point.GetComponentsInChildren<RoundAndSortComponent>(true);
                    if (children != null)
                    {
                        foreach (RoundAndSortComponent child in children)
                            child.DoUpdateStuff(true);
                    }
                }

                return true;
            }

            public bool TryTeleportToGDPoint(long objectId, string gdTag, bool dontMoveCamera)
            {
                WorldGameObject target = Admitted(objectId);
                if (target == null || string.IsNullOrEmpty(gdTag) || WorldMap.GetGDPointByGDTag(gdTag, true, true) == null)
                    return false;
                // The node's own calls for a fed object: RedrawBubble(null), then TeleportToGDPoint. The cutscene actor registration is
                // skipped while this applies, because the scene lane carries this teleport (note DC).
                bool previous = hostApplyingTeleport;
                hostApplyingTeleport = true;
                try
                {
                    target.RedrawBubble(null);
                    target.TeleportToGDPoint(gdTag, dontMoveCamera);
                }
                finally
                {
                    hostApplyingTeleport = previous;
                }

                return true;
            }

            public bool IsWalkLeased(long objectId)
            {
                return SpawnSync.Instance != null && SpawnSync.Instance.HoldsWalkLease(objectId);
            }

            public bool TryStopMovement(long objectId)
            {
                // The node's own call on an NPC: its movement component's StopMovement. A non-NPC object is not stopped here.
                WorldGameObject target = Admitted(objectId);
                if (target == null || target.obj_def == null || !target.obj_def.IsNPC())
                    return false;
                MovementComponent movement = target.components?.character;
                if (movement == null)
                    return false;
                movement.StopMovement();
                return true;
            }

            public bool TryPlaceAtGDPoint(long objectId, string gdTag, bool activate)
            {
                // The host's canonical placement, the same one a member's Flow placement gets (SpawnSync.ApplySceneStockPlacement).
                WorldGameObject target = Admitted(objectId);
                SpawnSync sync = SpawnSync.Instance;
                if (target == null || sync == null || !GDPointEventTarget.TryCapture(gdTag, out GDPointEventTarget point))
                    return false;
                return sync.ApplySceneStockPlacement(target, point.Point, activate);
            }

            public bool IsStockLookupMatch(long objectId, string customTag, string objId)
            {
                // The node's own lookup, read the same way: the custom tag when one is named, else the first object with the object ID.
                WorldGameObject target = Admitted(objectId);
                if (target == null)
                    return false;
                WorldGameObject found = null;
                if (!string.IsNullOrEmpty(customTag))
                {
                    found = WorldMap.GetWorldGameObjectByCustomTag(customTag, false);
                }
                else if (!string.IsNullOrEmpty(objId))
                {
                    System.Collections.Generic.List<WorldGameObject> byId = WorldMap.GetWorldGameObjectsByObjId(objId);
                    found = byId != null && byId.Count > 0 ? byId[0] : null;
                }

                return ReferenceEquals(found, target);
            }

            public bool TryReadCustomTag(long objectId, out string customTag)
            {
                WorldGameObject target = Admitted(objectId);
                customTag = target?.custom_tag;
                return target != null && customTag != null;
            }

            public bool TryReadParam(long objectId, string name, out float value)
            {
                // The node's own read: WorldGameObject.GetParam with no default, as GetParamInt rounds it.
                WorldGameObject target = Admitted(objectId);
                value = 0f;
                if (target == null)
                    return false;
                value = target.GetParam(name, 0f);
                return true;
            }

            private static WorldGameObject Admitted(long objectId)
            {
                WorldGameObject target = FindByUniqueId(objectId);
                return target == null || IsPersonal(target) ? null : target;
            }

            public bool TryReadCurGDPoint(long objectId, out string tag)
            {
                WorldGameObject target = Admitted(objectId);
                tag = target?.cur_gd_point;
                return target != null && tag != null;
            }

            /// <summary>
            /// Flow_PlaceRoadForTent's native call on the host's camp, for the tent the policy admitted. The camp must run, and the object
            /// must be an admitted world object; the native call reads the tent's home point from the camp's own data.
            /// </summary>
            public bool TryPlaceRoadForTent(long tentId)
            {
                WorldGameObject tent = Admitted(tentId);
                if (tent == null || DLCRefugees.RefugeesCampEngine.instance == null)
                    return false;
                try
                {
                    DLCRefugees.RefugeesCampEngine.instance.PlaceRoadAndAuxiliaryForTent(tent);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            /// <summary>Refugees.Flow_AddPlaceItemsToTent's native call on the host's tent (AddItemsOnTentAppear).</summary>
            public bool TryAddPlaceItemsToTent(long tentId)
            {
                WorldGameObject tent = Admitted(tentId);
                if (tent == null || DLCRefugees.RefugeesCampEngine.instance == null)
                    return false;
                try
                {
                    DLCRefugees.RefugeesCampEngine.instance.AddItemsOnTentAppear(tent);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        private static bool hostApplyingTeleport;

        /// <summary>True while the host applies a scene-lane teleport. The cutscene actor registration reads it (note DC).</summary>
        internal static bool IsHostApplyingTeleport => hostApplyingTeleport;

        /// <summary>The game's balance data the appliers validate against. Each lookup is the one the native node or method makes.</summary>
        private sealed class GameData : ISceneWriteGameData
        {
            public bool IsCraftId(string craftId)
            {
                // The two lookups Flow_RevealCrafth makes: a CraftDefinition, then an ObjectCraftDefinition.
                var balance = GameBalance.me;
                return balance != null && !string.IsNullOrEmpty(craftId) &&
                    (balance.GetDataOrNull<CraftDefinition>(craftId) != null ||
                     balance.GetDataOrNull<ObjectCraftDefinition>(craftId) != null);
            }

            public bool IsTechId(string techId)
            {
                // The lookup GameSave.UnlockTech makes.
                return GameBalance.me != null && !string.IsNullOrEmpty(techId) &&
                    GameBalance.me.GetDataOrNull<TechDefinition>(techId) != null;
            }

            public bool IsTechBranchId(int branchId)
            {
                // The ids GameSave.UnlockTechBranch compares, read the same way (int.Parse of each branch's id).
                var balance = GameBalance.me;
                if (balance == null)
                    return false;
                foreach (TechBranchDefinition branch in balance.tech_branches_data)
                {
                    if (branch != null && int.TryParse(branch.id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) &&
                        id == branchId)
                        return true;
                }

                return false;
            }

            public bool IsItemId(string itemId)
            {
                // The lookup the Item constructor makes (GameBalance.GetData<ItemDefinition>), read without its throw.
                return GameBalance.me != null && !string.IsNullOrEmpty(itemId) && GameBalance.me.GetDataOrNull<ItemDefinition>(itemId) != null;
            }

            public bool TryItemStackCount(string itemId, out int stackCount)
            {
                stackCount = 0;
                if (!IsItemId(itemId))
                    return false;
                stackCount = GameBalance.me.GetDataOrNull<ItemDefinition>(itemId).stack_count;
                return true;
            }

            public bool IsObjectId(string objId)
            {
                // The lookup WorldGameObject.SetObject makes (GameBalance.GetData<ObjectDefinition>), read without its throw.
                return GameBalance.me != null && !string.IsNullOrEmpty(objId) &&
                    GameBalance.me.GetDataOrNull<ObjectDefinition>(objId) != null;
            }

            public bool TryStagesOf(string objId, out string[] stages)
            {
                // The node's own fallback list: WorldGameObjectExtensions.GetStagesOfWGO, read without a state change.
                stages = null;
                if (string.IsNullOrEmpty(objId))
                    return false;
                stages = objId.GetStagesOfWGO();
                return stages != null && stages.Length > 0;
            }

            public bool TryIdlePrefix(string enumName, out string prefix)
            {
                // GDPoint.GetIdlePrefix of the named IdlePointPrefix. None has no prefix, and a number is not a name the wire carries.
                prefix = null;
                if (string.IsNullOrEmpty(enumName) ||
                    Array.IndexOf(Enum.GetNames(typeof(GDPoint.IdlePointPrefix)), enumName) < 0 ||
                    !Enum.TryParse(enumName, false, out GDPoint.IdlePointPrefix value) ||
                    value == GDPoint.IdlePointPrefix.None)
                    return false;
                prefix = GDPoint.GetIdlePrefix(value);
                return !string.IsNullOrEmpty(prefix);
            }

            public bool TryParseIdlePointName(string name, out int index)
            {
                // GDPoint.TryParseIdlePointTag, the parser the native node uses: a known prefix, then a whole number.
                index = 0;
                if (string.IsNullOrEmpty(name) ||
                    !GDPoint.TryParseIdlePointTag(name, out GDPoint.IdlePointPrefix prefix, out int number) ||
                    prefix == GDPoint.IdlePointPrefix.None || number < 1)
                    return false;
                index = number;
                return true;
            }
        }

        private sealed class Facts : ISceneWriteHostFacts
        {
            public bool GraphInReach(string scene, string graph)
            {
                return GraphInSharedWriteReach(scene, graph);
            }

            public bool TryReadTarget(long objectId, out float x, out float y, out string zoneId, out bool personal)
            {
                x = y = 0f;
                zoneId = null;
                personal = false;
                WorldGameObject target = FindByUniqueId(objectId);
                if (target == null)
                    return false;
                Vector3 position = target.transform != null ? target.transform.position : target.pos3;
                x = position.x;
                y = position.y;
                zoneId = target.GetMyWorldZone()?.id ?? "";
                personal = IsPersonal(target);
                return true;
            }

            public bool TryReadGDPoint(string gdTag, out float x, out float y)
            {
                x = y = 0f;
                // The registry lookup refuses an unknown, empty or ambiguous tag (GDPointEventTarget.TryCapture).
                if (!GDPointEventTarget.TryCapture(gdTag, out GDPointEventTarget point))
                    return false;
                Vector3 position = point.Point.pos;
                x = position.x;
                y = position.y;
                return true;
            }

            public bool TryReadRunnerPosition(ulong runner, out float x, out float y, out string zoneId)
            {
                x = y = 0f;
                zoneId = null;
                WorldGameObject guest = OnlineCoopManager.Instance?.GetRemotePlayer(new CSteamID(runner));
                if (guest == null)
                    return false;
                Vector3 position = guest.transform.position;
                x = position.x;
                y = position.y;
                zoneId = guest.GetMyWorldZone()?.id ?? "";
                return true;
            }

        }

        // The same identity lookups the host already uses for world objects: the registry first, then the live list
        // (CombatSync.FindWgoByUniqueId, LiveWGOTransformSync.ResolveByUniqueId).
        internal static WorldGameObject FindByUniqueId(long uniqueId)
        {
            if (uniqueId == 0L)
                return null;
            if (WGORegistry.Instance != null && WGORegistry.Instance.TryGet(uniqueId, out WorldGameObject indexed))
                return indexed;
            if (WorldMap.objs == null)
                return null;
            for (int i = 0; i < WorldMap.objs.Count; i++)
            {
                WorldGameObject wgo = WorldMap.objs[i];
                if (wgo != null && wgo.unique_id == uniqueId)
                    return wgo;
            }

            return null;
        }

        // A player character's state is personal (note CS). WGOStateSync excludes the same objects from its snapshot.
        private static bool IsPersonal(WorldGameObject wgo)
        {
            return wgo.is_player || wgo.GetComponent<PlayerComponent>() != null;
        }
    }
}
