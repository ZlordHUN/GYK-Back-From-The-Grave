using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Resolves the retained native callback graph. In particular, the first
    /// SaveGame call belongs to the Action passed to CreateNewSave; it is not
    /// a direct call in SaveSlotsMenuGUI.OnNewGame.
    /// </summary>
    internal static partial class NativeCampaignBootstrapIngress
    {
        private const BindingFlags NativeMembers = BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const int DelegateConstructionLookback = 8;

        internal sealed class MemberInstruction
        {
            internal int InstructionOffset;
            internal int EndOffset;
            internal OpCode OpCode;
            internal MemberInfo Member;
            internal int LocalIndex = -1;
            internal string StringLiteral;
            internal float? FloatLiteral;
            internal object Operand;
            internal int[] BranchTargets = Array.Empty<int>();
        }

        internal sealed class NativeShapes
        {
            internal MethodInfo OnNewGame;
            internal MethodInfo CreateNewSave;
            internal MethodInfo OnNewGameCompletion;
            internal MethodInfo OnSaveComplete;
            internal MethodInfo FirstTimerCallback;
            internal MethodInfo ActionTryInvoke;
            internal MethodInfo InitPlayersInventory;
            internal MethodInfo InitQuestSystem;
            internal MethodInfo SaveGame;
            internal MethodInfo AddTimer;
            internal MethodInfo PlayerDefaultPositionGetter;
            internal MethodInfo CreateNewSaveLog;
            internal FieldInfo MainGameInstance;
            internal FieldInfo MainGameSave;
            internal FieldInfo MainGameSaveSlot;
            internal FieldInfo MainGamePlayer;
            internal FieldInfo GameSavePlayerPosition;
            internal FieldInfo GameSaveDungeonSeed;
            internal FieldInfo GameSaveInventory;
            internal FieldInfo WorldGameObjectInventory;
            internal FieldInfo OnNewGameLoadedDelegate;
            internal FieldInfo OnNewGameCachedCompletion;
            internal MethodInfo[] GeneratedCallbacks;
        }

        private static readonly Dictionary<short, OpCode> OpCodesByValue =
            CreateOpCodeMap();

        internal static bool TryResolveSupportedShapes(out NativeShapes shapes,
            out string error)
        {
            shapes = null;
            error = "retained native new-game metadata is unavailable";
            try
            {
                MethodInfo onNewGame = typeof(SaveSlotsMenuGUI).GetMethod(
                    "OnNewGame", NativeMembers, null,
                    new[] { typeof(GJCommons.VoidDelegate) }, null);
                MethodInfo createNewSave = typeof(GameSave).GetMethod(
                    "CreateNewSave", NativeMembers, null,
                    new[] { typeof(Action) }, null);
                MethodInfo initInventory = typeof(GameSave).GetMethod(
                    "InitPlayersInventory", NativeMembers, null, Type.EmptyTypes,
                    null);
                MethodInfo saveGame = typeof(PlatformSpecific).GetMethod(
                    "SaveGame", NativeMembers, null,
                    new[] { typeof(SaveSlotData), typeof(GameSave),
                        typeof(PlatformSpecific.OnSaveCompleteDelegate) }, null);
                MethodInfo addTimer = typeof(GJTimer).GetMethod("AddTimer",
                    NativeMembers, null,
                    new[] { typeof(float), typeof(GJTimer.VoidDelegate) }, null);
                MethodInfo defaultPosition = typeof(World).GetProperty(
                    "player_default_pos", NativeMembers)?.GetGetMethod(true);
                MethodInfo createNewSaveLogMethod = typeof(UnityEngine.Debug).GetMethod(
                    "Log", NativeMembers, null, new[] { typeof(object) }, null);
                MethodInfo questInit = typeof(QuestSystem).GetMethod(
                    "InitQuestSystem", NativeMembers, null, Type.EmptyTypes, null);
                MethodInfo gdPointRestore = typeof(GDPoint).GetMethod(
                    "RestoreGDPointsState", NativeMembers, null, Type.EmptyTypes, null);
                FieldInfo mapField = typeof(GameSave).GetField("map", NativeMembers);
                MethodInfo mapRestore = mapField?.FieldType.GetMethod(
                    "RestoreSceneToInitialState", NativeMembers, null,
                    Type.EmptyTypes, null);
                MethodInfo actionTryInvoke = typeof(ExtentionTools).GetMethod(
                    "TryInvoke", NativeMembers, null, new[] { typeof(Action) }, null);
                FieldInfo mainField = typeof(MainGame).GetField("me", NativeMembers);
                FieldInfo saveField = typeof(MainGame).GetField("save", NativeMembers);
                FieldInfo saveSlotField = typeof(MainGame).GetField("save_slot",
                    NativeMembers);
                FieldInfo playerField = typeof(MainGame).GetField("player",
                    NativeMembers);
                FieldInfo playerPosition = typeof(GameSave).GetField(
                    "player_position", NativeMembers);
                FieldInfo dungeonSeed = typeof(GameSave).GetField(
                    "dungeon_seed", NativeMembers);
                FieldInfo inventory = typeof(GameSave).GetField(
                    "_inventory", NativeMembers);
                FieldInfo playerInventory = typeof(WorldGameObject).GetField(
                    "_data", BindingFlags.Instance | BindingFlags.NonPublic |
                    BindingFlags.DeclaredOnly);

                if (!IsMethod(onNewGame, typeof(SaveSlotsMenuGUI), "OnNewGame",
                        typeof(void), false,
                        new[] { typeof(GJCommons.VoidDelegate) }) ||
                    !IsMethod(createNewSave, typeof(GameSave), "CreateNewSave",
                        typeof(void), true, new[] { typeof(Action) }) ||
                    !IsMethod(initInventory, typeof(GameSave),
                        "InitPlayersInventory", typeof(void), false, Type.EmptyTypes) ||
                    !IsMethod(saveGame, typeof(PlatformSpecific), "SaveGame",
                        typeof(void), true,
                        new[] { typeof(SaveSlotData), typeof(GameSave),
                            typeof(PlatformSpecific.OnSaveCompleteDelegate) }) ||
                    !IsMethod(addTimer, typeof(GJTimer), "AddTimer", typeof(GJTimer),
                        true, new[] { typeof(float), typeof(GJTimer.VoidDelegate) }) ||
                    !IsMethod(defaultPosition, typeof(World), "get_player_default_pos",
                        typeof(UnityEngine.Vector3), true, Type.EmptyTypes) ||
                    !IsMethod(createNewSaveLogMethod, typeof(UnityEngine.Debug), "Log",
                        typeof(void), true, new[] { typeof(object) }) ||
                    !IsMethod(questInit, typeof(QuestSystem), "InitQuestSystem",
                        typeof(void), false, Type.EmptyTypes) ||
                    !IsMethod(gdPointRestore, typeof(GDPoint),
                        "RestoreGDPointsState", typeof(void), true, Type.EmptyTypes) ||
                    mapField?.FieldType != typeof(SerializableGameMap) ||
                    !IsMethod(mapRestore, typeof(SerializableGameMap),
                        "RestoreSceneToInitialState", typeof(void), false,
                        Type.EmptyTypes) ||
                    !IsMethod(actionTryInvoke, typeof(ExtentionTools), "TryInvoke",
                        typeof(void), true, new[] { typeof(Action) }) ||
                    mainField?.FieldType != typeof(MainGame) || !mainField.IsStatic ||
                    saveField?.FieldType != typeof(GameSave) || saveField.IsStatic ||
                    saveSlotField?.FieldType != typeof(SaveSlotData) ||
                    saveSlotField.IsStatic ||
                    playerField?.FieldType != typeof(WorldGameObject) ||
                    playerField.IsStatic ||
                    playerPosition?.FieldType != typeof(UnityEngine.Vector3) ||
                    playerPosition.IsStatic || dungeonSeed?.FieldType != typeof(int) ||
                    dungeonSeed.IsStatic || inventory?.FieldType != typeof(Item) ||
                    inventory.IsStatic || !inventory.IsPrivate ||
                    playerInventory?.FieldType != typeof(Item) ||
                    playerInventory.IsStatic || !playerInventory.IsPrivate)
                {
                    error = "one or more retained native method or root field signatures changed";
                    return false;
                }

                if (!HasFreshInventoryProducer(initInventory, inventory))
                {
                    error = "native InitPlayersInventory no longer produces one positive fresh Item before returning";
                    return false;
                }

                if (!TryReadMemberInstructions(onNewGame,
                        out List<MemberInstruction> onNewGameBody) ||
                    !TryReadMemberInstructions(createNewSave,
                        out List<MemberInstruction> createNewSaveBody))
                {
                    error = "native OnNewGame/CreateNewSave IL could not be decoded safely";
                    return false;
                }

                int createCall = FindUniqueCall(onNewGameBody, createNewSave);
                if (createCall < 0 || CountCalls(onNewGameBody, createNewSave) != 1 ||
                    CountCalls(onNewGameBody, saveGame) != 0 ||
                    !TryReadDelegateConstructionBeforeCall(onNewGameBody,
                        createCall, typeof(Action), out MethodInfo onNewGameCompletion))
                {
                    error = "OnNewGame must pass one exact generated Action to CreateNewSave and contain no direct SaveGame call";
                    return false;
                }

                FieldInfo[] loadedFields = onNewGameCompletion.DeclaringType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic).Where(field =>
                    field.FieldType == typeof(GJCommons.VoidDelegate)).ToArray();
                FieldInfo onLoadedField = loadedFields.Length == 1
                    ? loadedFields[0] : null;
                FieldInfo[] cachedCompletionFields =
                    onNewGameCompletion.DeclaringType.GetFields(
                        BindingFlags.Instance | BindingFlags.Public |
                        BindingFlags.NonPublic).Where(field =>
                        field.FieldType == typeof(
                            PlatformSpecific.OnSaveCompleteDelegate)).ToArray();
                FieldInfo onNewGameCachedCompletion =
                    cachedCompletionFields.Length == 1
                        ? cachedCompletionFields[0] : null;
                FieldInfo[] initialClosureFields =
                    onNewGameCompletion.DeclaringType.GetFields(
                        BindingFlags.Instance | BindingFlags.Public |
                        BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                List<MemberInstruction> completionBody = null;
                bool readCompletionBody = TryReadMemberInstructions(
                    onNewGameCompletion, out completionBody);

                if (!IsGeneratedCallback(onNewGameCompletion,
                        typeof(SaveSlotsMenuGUI)) ||
                    onLoadedField == null ||
                    onNewGameCachedCompletion == null ||
                    initialClosureFields.Length != 2 ||
                    onNewGameCompletion.GetParameters().Length != 0 ||
                    onNewGameCompletion.ReturnType != typeof(void) ||
                    !readCompletionBody ||
                    CountCalls(completionBody, saveGame) != 1 ||
                    !(HasNullSlotNewSaveCallsite(completionBody, saveGame,
                          saveField, onNewGameCachedCompletion,
                          onNewGameCompletion) ||
                      HasExactInstalledNullSlotNewSaveCallsite(completionBody,
                          saveGame, saveField, onNewGameCachedCompletion,
                          onNewGameCompletion)) ||
                    !TryFindDelegateTarget(completionBody,
                        typeof(PlatformSpecific.OnSaveCompleteDelegate),
                        out MethodInfo onSaveComplete))
                {
                    error = "the CreateNewSave Action does not match an audited null-slot initial SaveGame callback form";
                    return false;
                }

                FieldInfo hudField = typeof(GUIElements).GetField("hud", NativeMembers);
                MethodInfo hideHud = hudField?.FieldType.GetMethod("Hide",
                    NativeMembers, null, Type.EmptyTypes, null);
                MethodInfo loadedInvoke = typeof(GJCommons.VoidDelegate).GetMethod(
                    "Invoke", NativeMembers);
                if (!IsGeneratedCallback(onSaveComplete,
                        typeof(SaveSlotsMenuGUI)) ||
                    !TryReadMemberInstructions(onSaveComplete,
                        out List<MemberInstruction> saveCompletionBody) ||
                    CountFieldStores(saveCompletionBody, saveSlotField) != 1 ||
                    !ContainsCall(saveCompletionBody, loadedInvoke) ||
                    hideHud == null)
                {
                    error = "the exact initial SaveGame completion no longer installs its returned slot and continues to the original on_loaded delegate";
                    return false;
                }

                int assignment = FindUniqueFieldStore(createNewSaveBody, saveField);
                int createNewSaveLogCall = FindUniqueCall(createNewSaveBody,
                    createNewSaveLogMethod);
                int getter = FindUniqueCall(createNewSaveBody, defaultPosition);
                int firstTimerCall = FindUniqueCall(createNewSaveBody, addTimer);
                int playerPositionStore = FindUniqueFieldStore(createNewSaveBody,
                    playerPosition);
                ConstructorInfo gameSaveConstructor = typeof(GameSave).GetConstructor(
                    NativeMembers, null, Type.EmptyTypes, null);
                if (assignment < 0 || createNewSaveLogCall < 0 || getter < 0 || firstTimerCall < 0 ||
                    playerPositionStore < 0 || gameSaveConstructor == null ||
                    CountFieldLoads(createNewSaveBody, saveField) != 0 ||
                    CountFieldStores(createNewSaveBody, playerPosition) != 1 ||
                    CountFieldStores(createNewSaveBody, dungeonSeed) != 1 ||
                    createNewSaveBody.Count(instruction =>
                        instruction.OpCode == OpCodes.Newobj &&
                        Equals(instruction.Member, gameSaveConstructor)) != 1 ||
                    CountCalls(createNewSaveBody, defaultPosition) != 1 ||
                    CountCalls(createNewSaveBody, addTimer) != 1 ||
                    !(createNewSaveLogCall < getter && getter < playerPositionStore &&
                      playerPositionStore < assignment &&
                      assignment < firstTimerCall) ||
                    CountCalls(createNewSaveBody, createNewSaveLogMethod) != 1)
                {
                    error = "CreateNewSave must begin with one retained Debug.Log before the audited default-position read, then assign one exact save and schedule its first native timer";
                    return false;
                }

                if (!TryReadDelegateConstructionBeforeCall(createNewSaveBody,
                        firstTimerCall, typeof(GJTimer.VoidDelegate),
                        out MethodInfo firstTimerCallback) ||
                    !IsGeneratedCallback(firstTimerCallback, typeof(GameSave)))
                {
                    error = "the exact first timer callback construction changed";
                    return false;
                }

                if (!TryReadMemberInstructions(firstTimerCallback,
                        out List<MemberInstruction> firstTimerBody))
                {
                    error = "the native first timer callback body could not be decoded";
                    return false;
                }

                int inventoryCall = FindUniqueCall(firstTimerBody, initInventory);
                int questCall = FindUniqueCall(firstTimerBody, questInit);
                int secondTimerCall = FindUniqueCall(firstTimerBody, addTimer);
                if (inventoryCall < 0 || questCall < 0 || secondTimerCall < 0 ||
                    CountCalls(firstTimerBody, initInventory) != 1 ||
                    CountCalls(firstTimerBody, questInit) != 1 ||
                    CountCalls(firstTimerBody, addTimer) != 1 ||
                    !(inventoryCall < questCall && questCall < secondTimerCall) ||
                    !ContainsCallBefore(firstTimerBody, inventoryCall,
                        gdPointRestore) ||
                    !ContainsCallBefore(firstTimerBody, inventoryCall,
                        mapRestore) ||
                    !TryFindDelegateTarget(firstTimerBody,
                        typeof(GJTimer.VoidDelegate), out MethodInfo completionTimerTarget) ||
                    !completionTimerTarget.Equals(actionTryInvoke))
                {
                    error = "the original timer order or second completion timer callback shape changed";
                    return false;
                }

                shapes = new NativeShapes
                {
                    OnNewGame = onNewGame,
                    CreateNewSave = createNewSave,
                    OnNewGameCompletion = onNewGameCompletion,
                    OnSaveComplete = onSaveComplete,
                    FirstTimerCallback = firstTimerCallback,
                    ActionTryInvoke = actionTryInvoke,
                    InitPlayersInventory = initInventory,
                    InitQuestSystem = questInit,
                    SaveGame = saveGame,
                    AddTimer = addTimer,
                    PlayerDefaultPositionGetter = defaultPosition,
                    CreateNewSaveLog = createNewSaveLogMethod,
                    MainGameInstance = mainField,
                    MainGameSave = saveField,
                    MainGameSaveSlot = saveSlotField,
                    MainGamePlayer = playerField,
                    GameSavePlayerPosition = playerPosition,
                    GameSaveDungeonSeed = dungeonSeed,
                    GameSaveInventory = inventory,
                    WorldGameObjectInventory = playerInventory,
                    OnNewGameLoadedDelegate = onLoadedField,
                    OnNewGameCachedCompletion = onNewGameCachedCompletion,
                    GeneratedCallbacks = new[] { onNewGameCompletion,
                        onSaveComplete, firstTimerCallback }
                };
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                shapes = null;
                error = "native new-game shape validation failed: " +
                    exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }

        internal static bool IsExactOnNewGameAction(NativeShapes shapes,
            Action callback, GJCommons.VoidDelegate originalLoaded,
            GameLoadSync loadSync, SteamP2PManager transport,
            ActorOperationSessionBinding session,
            WorldEntryLoadAttempt loadAttempt, object cycle, MainGame game,
            GameSave priorSave, SaveSlotData priorSlot,
            out GJCommons.VoidDelegate effectiveLoaded)
        {
            effectiveLoaded = null;
            if (shapes == null || callback == null || originalLoaded == null ||
                callback.GetInvocationList().Length != 1 ||
                !callback.Method.Equals(shapes.OnNewGameCompletion) ||
                callback.Target == null || shapes.OnNewGameLoadedDelegate == null)
                return false;
            try
            {
                GJCommons.VoidDelegate captured =
                    shapes.OnNewGameLoadedDelegate.GetValue(callback.Target) as
                        GJCommons.VoidDelegate;
                if (captured == null || captured.GetInvocationList().Length != 1)
                    return false;
                if (ReferenceEquals(captured, originalLoaded) ||
                    SaveSlotsMenuWorldGenerationActivationPatch
                        .IsExactBootstrapContinuationCallback(captured,
                            originalLoaded, loadSync, transport, session,
                            loadAttempt, cycle, game, priorSave, priorSlot))
                {
                    effectiveLoaded = captured;
                    return true;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool IsOwnedTimerCallback(NativeShapes shapes,
            MethodInfo callback, object target, Action completionAction,
            int ordinal)
        {
            if (shapes == null || callback == null || completionAction == null ||
                ordinal < 1 || ordinal > 2 || callback.ReturnType != typeof(void))
                return false;
            ParameterInfo[] parameters = callback.GetParameters();
            if (ordinal == 1)
            {
                if (parameters.Length != 0 ||
                    !callback.Equals(shapes.FirstTimerCallback) || target == null ||
                    target.GetType() != callback.DeclaringType)
                    return false;

                FieldInfo[] actionFields = callback.DeclaringType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic).Where(field => field.FieldType == typeof(Action))
                    .ToArray();
                return actionFields.Length == 1 &&
                    ReferenceEquals(actionFields[0].GetValue(target), completionAction);
            }

            // The retained native source compiles the extension call as a
            // closed static delegate: its target is the exact Action and the
            // method metadata still declares that one Action parameter.
            return callback.IsStatic && parameters.Length == 1 &&
                parameters[0].ParameterType == typeof(Action) &&
                callback.Equals(shapes.ActionTryInvoke) &&
                ReferenceEquals(target, completionAction);
        }

        internal static bool TryReadMemberInstructions(MethodBase method,
            out List<MemberInstruction> instructions)
        {
            instructions = null;
            MethodBody body;
            byte[] bytes;
            try
            {
                body = method?.GetMethodBody();
                bytes = body?.GetILAsByteArray();
            }
            catch (Exception)
            {
                return false;
            }
            if (body == null || bytes == null || bytes.Length == 0) return false;

            var decoded = new List<MemberInstruction>();
            int offset = 0;
            Type[] typeArguments = method.DeclaringType?.GetGenericArguments();
            Type[] methodArguments = method.IsGenericMethod
                ? method.GetGenericArguments() : null;
            while (offset < bytes.Length)
            {
                int instructionOffset = offset;
                int first = bytes[offset++];
                short value = (short)first;
                if (first == 0xFE)
                {
                    if (offset >= bytes.Length) return false;
                    value = (short)(0xFE00 | bytes[offset++]);
                }
                if (!OpCodesByValue.TryGetValue(value, out OpCode opcode)) return false;

                MemberInfo member = null;
                int localIndex = -1;
                object operand = null;
                int[] branchTargets = Array.Empty<int>();
                if (opcode == OpCodes.Ldc_R4)
                {
                    if (offset + sizeof(float) > bytes.Length) return false;
                    float literal = BitConverter.ToSingle(bytes, offset);
                    offset += sizeof(float);
                    decoded.Add(new MemberInstruction
                    {
                        InstructionOffset = instructionOffset,
                        EndOffset = offset,
                        OpCode = opcode,
                        FloatLiteral = literal
                    });
                    continue;
                }
                switch (opcode.OperandType)
                {
                    case OperandType.InlineString:
                        if (!TryReadToken(bytes, ref offset, out int stringToken))
                            return false;
                        try
                        {
                            decoded.Add(new MemberInstruction
                            {
                                InstructionOffset = instructionOffset,
                                EndOffset = offset,
                                OpCode = opcode,
                                StringLiteral = method.Module.ResolveString(stringToken)
                            });
                        }
                        catch (Exception)
                        {
                            return false;
                        }
                        continue;
                    case OperandType.InlineMethod:
                    case OperandType.InlineField:
                    case OperandType.InlineType:
                    case OperandType.InlineTok:
                        if (!TryReadToken(bytes, ref offset, out int token)) return false;
                        try
                        {
                            member = opcode.OperandType == OperandType.InlineType
                                ? (MemberInfo)method.Module.ResolveType(token,
                                    typeArguments, methodArguments)
                                : method.Module.ResolveMember(token, typeArguments,
                                    methodArguments);
                        }
                        catch (Exception)
                        {
                            return false;
                        }
                        break;
                    default:
                        if (IsLocalOpcode(opcode))
                        {
                            if (!TryReadLocalIndex(bytes, ref offset, opcode,
                                    out localIndex))
                                return false;
                        }
                        else if (opcode.OperandType == OperandType.ShortInlineBrTarget)
                        {
                            if (offset >= bytes.Length) return false;
                            sbyte delta = unchecked((sbyte)bytes[offset++]);
                            operand = (int)delta;
                            branchTargets = new[] { offset + delta };
                        }
                        else if (opcode.OperandType == OperandType.InlineBrTarget)
                        {
                            if (offset + sizeof(int) > bytes.Length) return false;
                            int delta = BitConverter.ToInt32(bytes, offset);
                            offset += sizeof(int);
                            operand = delta;
                            branchTargets = new[] { offset + delta };
                        }
                        else if (opcode.OperandType == OperandType.InlineSwitch)
                        {
                            if (offset + sizeof(int) > bytes.Length) return false;
                            int count = BitConverter.ToInt32(bytes, offset);
                            if (count < 0 || count >
                                (bytes.Length - offset - sizeof(int)) / sizeof(int))
                                return false;
                            offset += sizeof(int);
                            int tableEnd = offset + count * sizeof(int);
                            var targets = new int[count];
                            for (int index = 0; index < count; index++)
                            {
                                int delta = BitConverter.ToInt32(bytes, offset);
                                offset += sizeof(int);
                                targets[index] = tableEnd + delta;
                            }
                            operand = count;
                            branchTargets = targets;
                        }
                        else if (opcode.OperandType == OperandType.ShortInlineI)
                        {
                            if (offset >= bytes.Length) return false;
                            operand = unchecked((sbyte)bytes[offset++]);
                        }
                        else if (opcode.OperandType == OperandType.InlineI)
                        {
                            if (offset + sizeof(int) > bytes.Length) return false;
                            operand = BitConverter.ToInt32(bytes, offset);
                            offset += sizeof(int);
                        }
                        else if (opcode.OperandType == OperandType.InlineI8)
                        {
                            if (offset + sizeof(long) > bytes.Length) return false;
                            operand = BitConverter.ToInt64(bytes, offset);
                            offset += sizeof(long);
                        }
                        else if (opcode.OperandType == OperandType.ShortInlineR)
                        {
                            if (offset + sizeof(float) > bytes.Length) return false;
                            operand = BitConverter.ToSingle(bytes, offset);
                            offset += sizeof(float);
                        }
                        else if (opcode.OperandType == OperandType.InlineR)
                        {
                            if (offset + sizeof(double) > bytes.Length) return false;
                            operand = BitConverter.ToDouble(bytes, offset);
                            offset += sizeof(double);
                        }
                        else if (opcode.OperandType == OperandType.ShortInlineVar)
                        {
                            if (offset >= bytes.Length) return false;
                            operand = (int)bytes[offset++];
                        }
                        else if (opcode.OperandType == OperandType.InlineVar)
                        {
                            if (offset + sizeof(ushort) > bytes.Length) return false;
                            operand = (int)BitConverter.ToUInt16(bytes, offset);
                            offset += sizeof(ushort);
                        }
                        else if (!SkipOperand(bytes, ref offset, opcode.OperandType))
                            return false;
                        break;
                }
                decoded.Add(new MemberInstruction
                {
                    InstructionOffset = instructionOffset,
                    EndOffset = offset,
                    OpCode = opcode,
                    Member = member,
                    LocalIndex = localIndex,
                    Operand = operand,
                    BranchTargets = branchTargets
                });
            }
            instructions = decoded;
            return true;
        }

        private static bool HasFreshInventoryProducer(MethodInfo initInventory,
            FieldInfo inventoryField)
        {
            try
            {
                if (initInventory == null || inventoryField == null ||
                    !TryReadMemberInstructions(initInventory,
                        out List<MemberInstruction> body))
                    return false;
                ConstructorInfo itemConstructor = typeof(Item).GetConstructor(
                    NativeMembers, null, new[] { typeof(string) }, null);
                ConstructorInfo itemValueConstructor = typeof(Item).GetConstructor(
                    NativeMembers, null, new[] { typeof(string), typeof(int) }, null);
                MethodInfo setSize = typeof(Item).GetMethod("SetInventorySize",
                    NativeMembers, null, new[] { typeof(int) }, null);
                MethodInfo setParam = typeof(Item).GetMethod("SetParam",
                    NativeMembers, null, new[] { typeof(string), typeof(float) }, null);
                PropertyInfo itemHp = typeof(Item).GetProperty("hp", NativeMembers);
                MethodInfo getHp = itemHp?.GetGetMethod(true);
                MethodInfo setHp = itemHp?.GetSetMethod(true);
                return HasExactOneArgumentItemForwarder(itemConstructor,
                        itemValueConstructor) &&
                    IsMethod(setSize, typeof(Item), "SetInventorySize",
                        typeof(bool), false, new[] { typeof(int) }) &&
                    IsMethod(setParam, typeof(Item), "SetParam", typeof(void),
                        false, new[] { typeof(string), typeof(float) }) &&
                    itemHp?.PropertyType == typeof(float) &&
                    itemHp.GetIndexParameters().Length == 0 &&
                    IsMethod(getHp, typeof(Item), "get_hp", typeof(float),
                        false, Type.EmptyTypes) && getHp.IsPublic &&
                    IsMethod(setHp, typeof(Item), "set_hp", typeof(void),
                        false, new[] { typeof(float) }) && setHp.IsPublic &&
                    CountFieldStores(body, inventoryField) == 1 &&
                    body.Count(instruction => instruction.OpCode == OpCodes.Newobj &&
                        Equals(instruction.Member, itemConstructor)) == 1 &&
                    CountCalls(body, setSize) == 1 &&
                    CountCalls(body, setParam) == 3 &&
                    CountCalls(body, setHp) == 1 &&
                    body.Count(instruction => instruction.OpCode == OpCodes.Ldstr &&
                        string.Equals(instruction.StringLiteral, "inventory",
                            StringComparison.Ordinal)) == 1;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool HasExactOneArgumentItemForwarder(
            ConstructorInfo constructor, ConstructorInfo valueConstructor)
        {
            try
            {
                if (constructor == null || valueConstructor == null ||
                    constructor.DeclaringType != typeof(Item) ||
                    valueConstructor.DeclaringType != typeof(Item) ||
                    constructor.DeclaringType.Assembly != typeof(GameSave).Assembly ||
                    valueConstructor.DeclaringType.Assembly != typeof(GameSave).Assembly ||
                    !TryReadMemberInstructions(constructor,
                        out List<MemberInstruction> body) || body.Count != 5)
                    return false;
                MethodBody methodBody = constructor.GetMethodBody();
                return methodBody != null && methodBody.LocalVariables.Count == 0 &&
                    methodBody.ExceptionHandlingClauses.Count == 0 &&
                    body[0].OpCode == OpCodes.Ldarg_0 &&
                    body[1].OpCode == OpCodes.Ldarg_1 &&
                    body[2].OpCode == OpCodes.Ldc_I4_1 &&
                    body[3].OpCode == OpCodes.Call &&
                    Equals(body[3].Member, valueConstructor) &&
                    body[4].OpCode == OpCodes.Ret;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool HasNullSlotNewSaveCallsite(
            List<MemberInstruction> body, MethodInfo saveGame,
            FieldInfo saveField, FieldInfo cachedCompletionField,
            MethodInfo enclosing)
        {
            int call = FindUniqueCall(body, saveGame);
            if (call < 3 || cachedCompletionField == null ||
                !TryGetLocals(enclosing, out LocalVariableInfo[] locals))
                return false;
            int[] slotLocals = locals.Where(local =>
                local.LocalType == typeof(SaveSlotData)).Select(local =>
                local.LocalIndex).ToArray();
            int[] saveLocals = locals.Where(local =>
                local.LocalType == typeof(GameSave)).Select(local =>
                local.LocalIndex).ToArray();
            int[] callbackLocals = locals.Where(local =>
                local.LocalType == typeof(PlatformSpecific.OnSaveCompleteDelegate))
                .Select(local => local.LocalIndex).ToArray();
            if (saveLocals.Length != 1 || callbackLocals.Length != 2 ||
                slotLocals.Length > 1)
                return false;

            int introStore = FindUniqueStaticFieldStore(body,
                typeof(Intro).GetField("need_show_first_intro", NativeMembers));
            int nullSlotIndex = introStore + 1;
            if (introStore < 0 || call < 3 ||
                !IsLocalLoad(body[call - 2]) ||
                body[call - 2].LocalIndex != saveLocals[0] ||
                !IsLocalLoad(body[call - 1]) ||
                body[call - 1].LocalIndex != callbackLocals[0] ||
                !IsLocalStore(body[call - 3]) ||
                body[call - 3].LocalIndex != callbackLocals[0])
                return false;

            int[] cachedLoads = body.Select((instruction, index) =>
                    new { instruction, index })
                .Where(pair => pair.instruction.OpCode == OpCodes.Ldfld &&
                    Equals(pair.instruction.Member, cachedCompletionField))
                .Select(pair => pair.index).ToArray();
            int cachedLoad = cachedLoads.Length == 1 ? cachedLoads[0] : -1;
            int cachedStore = FindUniqueFieldStore(body, cachedCompletionField);
            int cacheBranch = cachedLoad + 3;
            int cacheCreate = cachedLoad + 4;
            ConstructorInfo delegateConstructor = typeof(
                PlatformSpecific.OnSaveCompleteDelegate).GetConstructor(
                    NativeMembers, null, new[] { typeof(object), typeof(IntPtr) }, null);
            if (cachedLoad < 1 || cachedStore < 0 || cacheBranch >= body.Count ||
                body[cachedLoad - 1].OpCode != OpCodes.Ldarg_0 ||
                body[cachedLoad + 1].OpCode != OpCodes.Dup ||
                !IsLocalStore(body[cachedLoad + 2]) ||
                body[cachedLoad + 2].LocalIndex != callbackLocals[0] ||
                body[cacheBranch].OpCode != OpCodes.Brtrue_S ||
                delegateConstructor == null || cacheCreate + 8 >= body.Count ||
                body[cacheCreate].OpCode != OpCodes.Ldarg_0 ||
                body[cacheCreate + 1].OpCode != OpCodes.Ldarg_0 ||
                body[cacheCreate + 2].OpCode != OpCodes.Ldftn ||
                body[cacheCreate + 3].OpCode != OpCodes.Newobj ||
                !Equals(body[cacheCreate + 3].Member, delegateConstructor) ||
                cacheCreate + 4 >= body.Count ||
                body[cacheCreate + 4].OpCode != OpCodes.Dup ||
                !IsLocalStore(body[cacheCreate + 5]) ||
                body[cacheCreate + 5].LocalIndex != callbackLocals[1] ||
                body[cacheCreate + 6].OpCode != OpCodes.Stfld ||
                !Equals(body[cacheCreate + 6].Member, cachedCompletionField) ||
                !IsLocalLoad(body[cacheCreate + 7]) ||
                body[cacheCreate + 7].LocalIndex != callbackLocals[1] ||
                !IsLocalStore(body[cacheCreate + 8]) ||
                body[cacheCreate + 8].LocalIndex != callbackLocals[0] ||
                body[cacheBranch].BranchTargets.Length != 1 ||
                body[cacheBranch].BranchTargets[0] != body[call - 2].InstructionOffset ||
                CountFieldLoads(body, cachedCompletionField) != 1 ||
                CountFieldStores(body, cachedCompletionField) != 1 ||
                body.Count(instruction => instruction.OpCode == OpCodes.Newobj &&
                    Equals(instruction.Member, delegateConstructor)) != 1)
                return false;

            bool nullLocalArgument = slotLocals.Length == 1 &&
                body[nullSlotIndex].OpCode == OpCodes.Ldnull &&
                IsLocalStore(body[nullSlotIndex + 1]) &&
                body[nullSlotIndex + 1].LocalIndex == slotLocals[0] &&
                IsLocalLoad(body[call - 3]) &&
                body[call - 3].LocalIndex == slotLocals[0];
            // The unoptimized retained source materializes `slot2 = null` and
            // reloads it as the first call argument. The optimized Roslyn
            // fixture instead leaves the same null directly on the stack; the
            // separate exact pattern below covers that compiler form.
            bool directNullArgument = slotLocals.Length == 0 &&
                nullSlotIndex + 3 < call &&
                body[nullSlotIndex].OpCode == OpCodes.Ldnull &&
                body[nullSlotIndex + 1].OpCode == OpCodes.Ldsfld &&
                Equals(body[nullSlotIndex + 1].Member,
                    typeof(MainGame).GetField("me", NativeMembers)) &&
                body[nullSlotIndex + 2].OpCode == OpCodes.Ldfld &&
                Equals(body[nullSlotIndex + 2].Member, saveField) &&
                IsLocalStore(body[nullSlotIndex + 3]) &&
                body[nullSlotIndex + 3].LocalIndex == saveLocals[0];
            if (!nullLocalArgument && !directNullArgument) return false;

            FieldInfo mainField = typeof(MainGame).GetField("me", NativeMembers);
            bool capturedSaveAssignment = Enumerable.Range(2, call - 2).Count(index =>
                body[index - 2].OpCode == OpCodes.Ldsfld &&
                Equals(body[index - 2].Member, mainField) &&
                body[index - 1].OpCode == OpCodes.Ldfld &&
                Equals(body[index - 1].Member, saveField) &&
                IsLocalStore(body[index]) &&
                body[index].LocalIndex == saveLocals[0]) == 1;
            return capturedSaveAssignment;
        }

        private static bool TryGetLocals(MethodInfo method,
            out LocalVariableInfo[] locals)
        {
            locals = null;
            try
            {
                MethodBody body = method?.GetMethodBody();
                locals = body?.LocalVariables.ToArray();
                return locals != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryReadDelegateConstructionBeforeCall(
            List<MemberInstruction> body, int callIndex, Type delegateType,
            out MethodInfo target)
        {
            target = null;
            if (body == null || callIndex <= 0 || callIndex >= body.Count) return false;
            ConstructorInfo constructor = delegateType.GetConstructor(NativeMembers,
                null, new[] { typeof(object), typeof(IntPtr) }, null);
            if (constructor == null || body[callIndex - 1].OpCode != OpCodes.Newobj ||
                !Equals(body[callIndex - 1].Member, constructor))
                return false;
            int targetIndex = callIndex - 2;
            if (targetIndex < 0 ||
                (body[targetIndex].OpCode != OpCodes.Ldftn &&
                 body[targetIndex].OpCode != OpCodes.Ldvirtftn) ||
                !(body[targetIndex].Member is MethodInfo method))
                return false;
            target = method;
            return true;
        }

        /// <summary>
        /// Exact installed-compiler form of the initial SaveGame Action. Keep
        /// this whole-body matcher separate from the source-fixture form above:
        /// the compiler keeps the null slot and MainGame.save root on the stack
        /// instead of materializing SaveSlotData/GameSave locals.
        /// </summary>
        private static bool HasExactInstalledNullSlotNewSaveCallsite(
            List<MemberInstruction> body, MethodInfo saveGame,
            FieldInfo saveField, FieldInfo cachedCompletionField,
            MethodInfo enclosing)
        {
            if (body == null || body.Count != 23 || saveGame == null ||
                saveField == null || cachedCompletionField == null ||
                enclosing == null || !TryGetLocals(enclosing,
                    out LocalVariableInfo[] locals) || locals.Length != 1)
                return false;

            MethodBody methodBody;
            try
            {
                methodBody = enclosing.GetMethodBody();
            }
            catch (Exception)
            {
                return false;
            }
            if (methodBody == null || !methodBody.InitLocals ||
                methodBody.MaxStackSize != 5 ||
                methodBody.ExceptionHandlingClauses.Count != 0 ||
                locals[0].LocalIndex != 0 ||
                locals[0].IsPinned ||
                locals[0].LocalType !=
                    typeof(PlatformSpecific.OnSaveCompleteDelegate))
                return false;

            FieldInfo mainGameInstance = typeof(MainGame).GetField("me",
                NativeMembers);
            FieldInfo mainGamePlayer = typeof(MainGame).GetField("player",
                NativeMembers);
            FieldInfo introNeedFirstIntro = typeof(Intro).GetField(
                "need_show_first_intro", NativeMembers);
            ConstructorInfo completionConstructor = typeof(
                PlatformSpecific.OnSaveCompleteDelegate).GetConstructor(
                    NativeMembers, null,
                    new[] { typeof(object), typeof(IntPtr) }, null);
            MethodInfo callback = body[15].Member as MethodInfo;
            Type[] callbackParameters = callback?.GetParameters()
                .Select(parameter => parameter.ParameterType).ToArray();

            return mainGameInstance != null && mainGameInstance.IsStatic &&
                mainGameInstance.FieldType == typeof(MainGame) &&
                mainGamePlayer != null && !mainGamePlayer.IsStatic &&
                mainGamePlayer.FieldType == typeof(WorldGameObject) &&
                introNeedFirstIntro != null && introNeedFirstIntro.IsStatic &&
                introNeedFirstIntro.FieldType == typeof(bool) &&
                !saveField.IsStatic && saveField.FieldType == typeof(GameSave) &&
                !cachedCompletionField.IsStatic &&
                cachedCompletionField.FieldType ==
                    typeof(PlatformSpecific.OnSaveCompleteDelegate) &&
                completionConstructor != null &&
                callback != null && !callback.IsStatic &&
                callback.DeclaringType == enclosing.DeclaringType &&
                callback.ReturnType == typeof(void) &&
                callbackParameters != null && callbackParameters.Length == 1 &&
                callbackParameters[0] == typeof(SaveSlotData) &&
                body[0].OpCode == OpCodes.Ldsfld &&
                Equals(body[0].Member, mainGameInstance) &&
                body[1].OpCode == OpCodes.Ldnull &&
                body[2].OpCode == OpCodes.Stfld &&
                Equals(body[2].Member, mainGamePlayer) &&
                body[3].OpCode == OpCodes.Ldc_I4_1 &&
                body[4].OpCode == OpCodes.Stsfld &&
                Equals(body[4].Member, introNeedFirstIntro) &&
                body[5].OpCode == OpCodes.Ldnull &&
                body[6].OpCode == OpCodes.Ldsfld &&
                Equals(body[6].Member, mainGameInstance) &&
                body[7].OpCode == OpCodes.Ldfld &&
                Equals(body[7].Member, saveField) &&
                body[8].OpCode == OpCodes.Ldarg_0 &&
                body[9].OpCode == OpCodes.Ldfld &&
                Equals(body[9].Member, cachedCompletionField) &&
                body[10].OpCode == OpCodes.Dup &&
                body[11].OpCode == OpCodes.Brtrue_S &&
                body[11].BranchTargets.Length == 1 &&
                body[11].BranchTargets[0] == body[21].InstructionOffset &&
                body[12].OpCode == OpCodes.Pop &&
                body[13].OpCode == OpCodes.Ldarg_0 &&
                body[14].OpCode == OpCodes.Ldarg_0 &&
                body[15].OpCode == OpCodes.Ldftn &&
                body[16].OpCode == OpCodes.Newobj &&
                Equals(body[16].Member, completionConstructor) &&
                body[17].OpCode == OpCodes.Dup &&
                body[18].OpCode == OpCodes.Stloc_0 &&
                body[18].LocalIndex == 0 &&
                body[19].OpCode == OpCodes.Stfld &&
                Equals(body[19].Member, cachedCompletionField) &&
                body[20].OpCode == OpCodes.Ldloc_0 &&
                body[20].LocalIndex == 0 &&
                body[21].OpCode == OpCodes.Call &&
                Equals(body[21].Member, saveGame) &&
                body[22].OpCode == OpCodes.Ret;
        }

        private static bool TryFindDelegateTarget(List<MemberInstruction> body,
            Type delegateType, out MethodInfo target)
        {
            target = null;
            if (body == null) return false;
            ConstructorInfo constructor = delegateType.GetConstructor(NativeMembers,
                null, new[] { typeof(object), typeof(IntPtr) }, null);
            if (constructor == null) return false;
            MethodInfo[] matches = body.Select((instruction, index) =>
                    new { instruction, index })
                .Where(pair => pair.instruction.OpCode == OpCodes.Newobj &&
                    Equals(pair.instruction.Member, constructor) && pair.index > 0 &&
                    (body[pair.index - 1].OpCode == OpCodes.Ldftn ||
                     body[pair.index - 1].OpCode == OpCodes.Ldvirtftn))
                .Select(pair => body[pair.index - 1].Member as MethodInfo)
                .Where(method => method != null).Distinct().ToArray();
            if (matches.Length != 1) return false;
            target = matches[0];
            return true;
        }

        private static bool IsGeneratedCallback(MethodInfo method,
            Type enclosingType)
        {
            if (method == null || method.ReturnType != typeof(void) ||
                method.GetMethodBody() == null || method.Module != enclosingType.Module)
                return false;
            Type declaring = method.DeclaringType;
            bool compilerGenerated = Attribute.IsDefined(method,
                    typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute)) ||
                (declaring != null && Attribute.IsDefined(declaring,
                    typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute)));
            return compilerGenerated && declaring != null &&
                (declaring == enclosingType || declaring.DeclaringType == enclosingType ||
                 declaring.DeclaringType?.DeclaringType == enclosingType);
        }

        private static int FindUniqueCall(IEnumerable<MemberInstruction> body,
            MethodInfo target)
        {
            int[] matches = body.Select((instruction, index) =>
                    new { instruction, index })
                .Where(pair => IsCall(pair.instruction) &&
                    Equals(pair.instruction.Member, target))
                .Select(pair => pair.index).ToArray();
            return matches.Length == 1 ? matches[0] : -1;
        }

        private static int FindUniqueFieldStore(IEnumerable<MemberInstruction> body,
            FieldInfo field)
        {
            int[] matches = body.Select((instruction, index) =>
                    new { instruction, index })
                .Where(pair => pair.instruction.OpCode == OpCodes.Stfld &&
                    Equals(pair.instruction.Member, field))
                .Select(pair => pair.index).ToArray();
            return matches.Length == 1 ? matches[0] : -1;
        }

        private static int CountCalls(IEnumerable<MemberInstruction> body,
            MethodInfo target) => body.Count(instruction => IsCall(instruction) &&
                Equals(instruction.Member, target));

        private static int CountFieldStores(IEnumerable<MemberInstruction> body,
            FieldInfo target) => body.Count(instruction =>
                instruction.OpCode == OpCodes.Stfld &&
                Equals(instruction.Member, target));

        private static int CountFieldLoads(IEnumerable<MemberInstruction> body,
            FieldInfo target) => body.Count(instruction =>
                instruction.OpCode == OpCodes.Ldfld &&
                Equals(instruction.Member, target));

        private static bool ContainsCall(IEnumerable<MemberInstruction> body,
            MethodInfo target) => target != null && body.Any(instruction =>
                IsCall(instruction) && Equals(instruction.Member, target));

        private static bool ContainsCallBefore(
            IEnumerable<MemberInstruction> body, int before, MethodInfo target) =>
            body.Take(before).Any(instruction => IsCall(instruction) &&
                Equals(instruction.Member, target));

        private static bool IsLocalLoad(MemberInstruction instruction) =>
            instruction.OpCode == OpCodes.Ldloc ||
            instruction.OpCode == OpCodes.Ldloc_S ||
            instruction.OpCode == OpCodes.Ldloc_0 ||
            instruction.OpCode == OpCodes.Ldloc_1 ||
            instruction.OpCode == OpCodes.Ldloc_2 ||
            instruction.OpCode == OpCodes.Ldloc_3;

        private static bool IsLocalStore(MemberInstruction instruction) =>
            instruction.OpCode == OpCodes.Stloc ||
            instruction.OpCode == OpCodes.Stloc_S ||
            instruction.OpCode == OpCodes.Stloc_0 ||
            instruction.OpCode == OpCodes.Stloc_1 ||
            instruction.OpCode == OpCodes.Stloc_2 ||
            instruction.OpCode == OpCodes.Stloc_3;

        private static bool IsLocalOpcode(OpCode opcode) =>
            opcode == OpCodes.Ldloc || opcode == OpCodes.Ldloc_S ||
            opcode == OpCodes.Ldloca || opcode == OpCodes.Ldloca_S ||
            opcode == OpCodes.Stloc || opcode == OpCodes.Stloc_S ||
            opcode == OpCodes.Ldloc_0 || opcode == OpCodes.Ldloc_1 ||
            opcode == OpCodes.Ldloc_2 || opcode == OpCodes.Ldloc_3 ||
            opcode == OpCodes.Stloc_0 || opcode == OpCodes.Stloc_1 ||
            opcode == OpCodes.Stloc_2 || opcode == OpCodes.Stloc_3;

        private static bool TryReadLocalIndex(byte[] bytes, ref int offset,
            OpCode opcode, out int index)
        {
            switch (opcode.Value)
            {
                case 0x06: index = 0; return true; // ldloc.0
                case 0x07: index = 1; return true;
                case 0x08: index = 2; return true;
                case 0x09: index = 3; return true;
                case 0x0A: index = 0; return true; // stloc.0
                case 0x0B: index = 1; return true;
                case 0x0C: index = 2; return true;
                case 0x0D: index = 3; return true;
            }
            index = -1;
            if (opcode.OperandType == OperandType.ShortInlineVar)
            {
                if (offset >= bytes.Length) return false;
                index = bytes[offset++];
                return true;
            }
            if (opcode.OperandType == OperandType.InlineVar)
            {
                if (offset + sizeof(ushort) > bytes.Length) return false;
                index = BitConverter.ToUInt16(bytes, offset);
                offset += sizeof(ushort);
                return true;
            }
            return false;
        }

        private static bool IsCall(MemberInstruction instruction) =>
            instruction.OpCode == OpCodes.Call ||
            instruction.OpCode == OpCodes.Callvirt;

        private static bool IsMethod(MethodInfo method, Type declaringType,
            string name, Type returnType, bool isStatic, Type[] parameters)
        {
            if (method == null || method.DeclaringType != declaringType ||
                method.Name != name || method.ReturnType != returnType ||
                method.IsStatic != isStatic) return false;
            ParameterInfo[] actual = method.GetParameters();
            if (actual.Length != parameters.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != parameters[i]) return false;
            return true;
        }

        private static bool TryReadToken(byte[] bytes, ref int offset,
            out int token)
        {
            token = 0;
            if (offset + sizeof(int) > bytes.Length) return false;
            token = BitConverter.ToInt32(bytes, offset);
            offset += sizeof(int);
            return true;
        }

        private static bool SkipOperand(byte[] bytes, ref int offset,
            OperandType operandType)
        {
            int size;
            switch (operandType)
            {
                case OperandType.InlineNone: size = 0; break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: size = 1; break;
                case OperandType.InlineVar: size = 2; break;
                case OperandType.InlineI:
                case OperandType.InlineBrTarget:
                case OperandType.InlineString:
                case OperandType.InlineSig:
                case OperandType.InlineType: size = 4; break;
                case OperandType.ShortInlineR: size = 4; break;
                case OperandType.InlineI8:
                case OperandType.InlineR: size = 8; break;
                case OperandType.InlineSwitch:
                    if (offset + sizeof(int) > bytes.Length) return false;
                    int count = BitConverter.ToInt32(bytes, offset);
                    if (count < 0 || count >
                        (bytes.Length - offset - sizeof(int)) / sizeof(int)) return false;
                    size = sizeof(int) + count * sizeof(int);
                    break;
                default: return false;
            }
            if (offset + size > bytes.Length) return false;
            offset += size;
            return true;
        }

        private static Dictionary<short, OpCode> CreateOpCodeMap()
        {
            var result = new Dictionary<short, OpCode>();
            foreach (FieldInfo field in typeof(OpCodes).GetFields(
                         BindingFlags.Public | BindingFlags.Static))
            {
                if (field.FieldType != typeof(OpCode)) continue;
                OpCode opcode = (OpCode)field.GetValue(null);
                result[(short)opcode.Value] = opcode;
            }
            return result;
        }
    }
}
