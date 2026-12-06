using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class PlayerDeathTransitionPatches
    {
        private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DoZeroHPActivity), new Type[0])]
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (instructions == null || !Method(__originalMethod as MethodInfo, typeof(WorldGameObject),
                nameof(WorldGameObject.DoZeroHPActivity), typeof(void), false, Type.EmptyTypes))
                throw Unsupported("unexpected zero-HP target");
            MethodInfo died = typeof(MainGame).GetMethod(nameof(MainGame.OnPlayerDied), Members, null, Type.EmptyTypes, null);
            MethodInfo isPlayer = typeof(WorldGameObject).GetProperty(nameof(WorldGameObject.is_player), Members)?.GetGetMethod(true);
            MethodInfo unlink = typeof(WorldGameObject).GetMethod("UnlinkWithSpawnerIfExists", Members, null, Type.EmptyTypes, null);
            FieldInfo game = typeof(MainGame).GetField(nameof(MainGame.me), Members);
            MethodInfo dispatch = typeof(PlayerDeathTransition).GetMethod(nameof(PlayerDeathTransition.Dispatch), Members, null,
                new[] { typeof(MainGame), typeof(WorldGameObject) }, null);
            if (!Method(died, typeof(MainGame), nameof(MainGame.OnPlayerDied), typeof(void), false, Type.EmptyTypes) ||
                !Method(isPlayer, typeof(WorldGameObject), "get_is_player", typeof(bool), false, Type.EmptyTypes) ||
                !Method(unlink, typeof(WorldGameObject), "UnlinkWithSpawnerIfExists", typeof(void), false, Type.EmptyTypes) ||
                game == null || !game.IsStatic || game.DeclaringType != typeof(MainGame) || game.FieldType != typeof(MainGame) ||
                !Method(dispatch, typeof(PlayerDeathTransition), nameof(PlayerDeathTransition.Dispatch), typeof(void), true,
                    new[] { typeof(MainGame), typeof(WorldGameObject) }))
                throw Unsupported("native or dispatch signature changed");

            var code = new List<CodeInstruction>();
            var significant = new List<int>();
            int site = -1, calls = 0;
            foreach (var instruction in instructions)
            {
                if (instruction == null || (instruction.opcode == OpCodes.Nop && instruction.operand != null))
                    throw Unsupported("null instruction or malformed NOP");
                var copy = new CodeInstruction(instruction.opcode, instruction.operand);
                copy.labels.AddRange(instruction.labels); copy.blocks.AddRange(instruction.blocks);
                if (copy.operand is MethodInfo method)
                {
                    if (method.DeclaringType == typeof(PlayerDeathTransition) && method.Name == nameof(PlayerDeathTransition.Dispatch))
                        throw Unsupported("already patched death call");
                    if (method.DeclaringType == typeof(MainGame) && method.Name == nameof(MainGame.OnPlayerDied))
                    { site = significant.Count; calls++; }
                }
                if (copy.opcode != OpCodes.Nop) significant.Add(code.Count);
                code.Add(copy);
            }
            if (calls != 1 || site < 4 || site + 3 >= significant.Count)
                throw Unsupported("expected one guarded player-death call");
            Require(code[significant[site - 4]], OpCodes.Ldarg_0);
            Require(code[significant[site - 3]], OpCodes.Call, isPlayer);
            CodeInstruction branch = code[significant[site - 2]];
            if ((branch.opcode != OpCodes.Brfalse && branch.opcode != OpCodes.Brfalse_S) || !(branch.operand is Label))
                throw Unsupported("player guard branch changed");
            Require(code[significant[site - 1]], OpCodes.Ldsfld, game);
            Require(code[significant[site]], OpCodes.Callvirt, died);
            Require(code[significant[site + 1]], OpCodes.Ret);
            Require(code[significant[site + 2]], OpCodes.Ldarg_0);
            Require(code[significant[site + 3]], OpCodes.Call, unlink);

            // The false edge must land immediately after the player return,
            // entering the unchanged non-player branch. No interior entry may
            // skip the player proof, singleton receiver or added victim load.
            Label target = (Label)branch.operand;
            int targetIndex = -1, definitions = 0;
            for (int i = 0; i < code.Count; i++)
                foreach (Label label in code[i].labels)
                    if (label.Equals(target)) { targetIndex = i; definitions++; }
            if (definitions != 1 || targetIndex <= significant[site + 1] || targetIndex > significant[site + 2])
                throw Unsupported("player guard no longer enters native non-player branch");
            for (int i = significant[site - 4] + 1; i <= significant[site + 1]; i++)
                if (code[i].labels.Count != 0 || code[i].blocks.Count != 0)
                    throw Unsupported("interior branch or exception boundary");

            var result = new List<CodeInstruction>(code.Count + 1);
            for (int i = 0; i < code.Count; i++)
            {
                if (i == significant[site])
                {
                    result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    code[i].opcode = OpCodes.Call;
                    code[i].operand = dispatch;
                }
                result.Add(code[i]);
            }
            return result;
        }

        [HarmonyPatch(typeof(BaseCharacterComponent), nameof(BaseCharacterComponent.control_enabled), MethodType.Setter)]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void ControlWritePrefix(BaseCharacterComponent __instance) => PlayerDeathTransition.ObserveControlWrite(__instance);

        [HarmonyPatch(typeof(CameraTools), nameof(CameraTools.PlayFade),
            new[] { typeof(bool), typeof(GJCommons.VoidDelegate), typeof(float?), typeof(Color?) })]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void FadePrefix() => PlayerDeathTransition.ObserveFade();

        [HarmonyPatch(typeof(DialogGUI), nameof(DialogGUI.OpenDialog), new[] {
            typeof(string), typeof(string), typeof(GJCommons.VoidDelegate), typeof(string), typeof(GJCommons.VoidDelegate),
            typeof(GJCommons.VoidDelegate), typeof(GameKey), typeof(GameKey), typeof(string), typeof(Item), typeof(bool), typeof(string) })]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void DialogOpenPrefix(DialogGUI __instance, out PlayerDeathTransition.DialogCallState __state)
        {
            __state = null;
            __state = PlayerDeathTransition.EnterDialogOpen(__instance);
        }

        [HarmonyPatch(typeof(DialogGUI), nameof(DialogGUI.OpenDialog), new[] {
            typeof(string), typeof(string), typeof(GJCommons.VoidDelegate), typeof(string), typeof(GJCommons.VoidDelegate),
            typeof(GJCommons.VoidDelegate), typeof(GameKey), typeof(GameKey), typeof(string), typeof(Item), typeof(bool), typeof(string) })]
        [HarmonyPostfix]
        internal static void DialogOpenPostfix(PlayerDeathTransition.DialogCallState __state) => __state?.Dispose();

        [HarmonyPatch(typeof(DialogGUI), nameof(DialogGUI.OpenDialog), new[] {
            typeof(string), typeof(string), typeof(GJCommons.VoidDelegate), typeof(string), typeof(GJCommons.VoidDelegate),
            typeof(GJCommons.VoidDelegate), typeof(GameKey), typeof(GameKey), typeof(string), typeof(Item), typeof(bool), typeof(string) })]
        [HarmonyFinalizer]
        internal static Exception DialogOpenFinalizer(Exception __exception, PlayerDeathTransition.DialogCallState __state)
        {
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(DialogButtonsGUI), nameof(DialogButtonsGUI.Set), new[] {
            typeof(string), typeof(GJCommons.VoidDelegate), typeof(string), typeof(GJCommons.VoidDelegate),
            typeof(string), typeof(GJCommons.VoidDelegate), typeof(GameKey), typeof(GameKey) })]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void DialogButtonsPrefix(DialogButtonsGUI __instance, ref GJCommons.VoidDelegate delegate_1,
            ref GJCommons.VoidDelegate delegate_2, ref GJCommons.VoidDelegate delegate_3) =>
            PlayerDeathTransition.BindDialogButtons(__instance, ref delegate_1, ref delegate_2, ref delegate_3);

        [HarmonyPatch(typeof(GS), nameof(GS.SetPlayerEnable), new[] { typeof(bool), typeof(bool) })]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void PlayerEnablePrefix() => PlayerDeathTransition.ObservePlayerEnableCall();

        [HarmonyPatch(typeof(GS), nameof(GS.SetPlayerEnable), new[] { typeof(bool), typeof(bool) })]
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> PlayerEnableTranspiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (instructions == null || !Method(__originalMethod as MethodInfo, typeof(GS), nameof(GS.SetPlayerEnable),
                typeof(void), true, new[] { typeof(bool), typeof(bool) })) throw Unsupported("unexpected player-enable target");
            var code = new List<CodeInstruction>(); var significant = new List<int>();
            foreach (var instruction in instructions)
            {
                // The complete audited method has no exception regions. Added
                // regions require their own unwind proof, not guessed semantics.
                if (instruction == null || instruction.blocks.Count != 0 ||
                    (instruction.opcode == OpCodes.Nop && instruction.operand != null))
                    throw Unsupported("player-enable null instruction, EH or malformed NOP");
                var copy = new CodeInstruction(instruction.opcode, instruction.operand);
                copy.labels.AddRange(instruction.labels);
                if (copy.opcode != OpCodes.Nop) significant.Add(code.Count);
                code.Add(copy);
            }
            string[] opcodes = ("ldstr ldarg.0 brtrue ldstr br ldstr ldstr ldarga call call call ldsfld ldfld ldarg.0 callvirt " +
                "ldarg.0 ldarg.1 call ldarg.0 call call ldfld callvirt ldarg.0 callvirt ldsfld ldfld callvirt callvirt callvirt " +
                "ldarg.0 brtrue ldc.i4.2 br ldc.i4.0 callvirt ldarg.1 brfalse ldarg.0 ldc.i4.0 ceq call ldarg.1 ldarg.0 or " +
                "brfalse call ldfld ldarg.0 ldc.i4.0 callvirt call ldfld callvirt ret").Split(' ');
            if (significant.Count != opcodes.Length) throw Unsupported("complete player-enable body changed");
            var members = new Dictionary<int, string>
            {
                {8, "I System.String System.Boolean.ToString()"},
                {9, "S System.String System.String.Concat(System.String,System.String,System.String,System.String)"},
                {10, "S System.Void UnityEngine.Debug.Log(System.Object)"},
                {11, "S MainGame MainGame.me"}, {12, "I BaseCharacterComponent MainGame.player_char"},
                {14, "I System.Void BaseCharacterComponent.set_control_enabled(System.Boolean)"},
                {17, "S System.Void GUIElements.ChangeHUDAlpha(System.Boolean,System.Boolean)"},
                {19, "S System.Void GUIElements.ChangeBubblesVisibility(System.Boolean)"},
                {20, "S GUIElements GUIElements.get_me()"}, {21, "I UIPanel GUIElements.overhead_panel"},
                {22, "I UnityEngine.GameObject UnityEngine.Component.get_gameObject()"},
                {24, "I System.Void UnityEngine.GameObject.SetActive(System.Boolean)"},
                {25, "S MainGame MainGame.me"}, {26, "I WorldGameObject MainGame.player"},
                {27, "I ComponentsManager WorldGameObject.get_components()"},
                {28, "I BaseCharacterComponent ComponentsManager.get_character()"},
                {29, "I UnityEngine.Rigidbody2D WorldGameObjectComponent.get_body()"},
                {35, "I System.Void UnityEngine.Rigidbody2D.set_bodyType(UnityEngine.RigidbodyType2D)"},
                {41, "S System.Void CameraTools.TweenLetterbox(System.Boolean)"},
                {46, "S GUIElements GUIElements.get_me()"}, {47, "I RelationGUI GUIElements.relation"},
                {50, "I System.Void RelationGUI.ChangeHUDAlpha(System.Boolean,System.Boolean)"},
                {51, "S GUIElements GUIElements.get_me()"}, {52, "I RelationGUI GUIElements.relation"},
                {53, "I System.Void RelationGUI.Update()"}
            };
            var branches = new Dictionary<int, int> { {2, 5}, {4, 6}, {31, 34}, {33, 35}, {37, 42}, {45, 51} };
            var literals = new Dictionary<int, string> { {0, "Set player "}, {3, "disabled"}, {5, "enabled"}, {6, ", affect_cinematic = "} };
            for (int i = 0; i < significant.Count; i++)
            {
                var instruction = code[significant[i]];
                string opcode = instruction.opcode.Name;
                if (opcode.EndsWith(".s", StringComparison.Ordinal)) opcode = opcode.Substring(0, opcode.Length - 2);
                if (opcode != opcodes[i]) throw Unsupported("player-enable opcode order changed");
                if (members.TryGetValue(i, out var expected))
                {
                    if (MemberIdentity(instruction.operand) != expected) throw Unsupported("player-enable native member changed");
                }
                else if (branches.TryGetValue(i, out var target))
                {
                    if (!(instruction.operand is Label label)) throw Unsupported("player-enable branch target missing");
                    int definitions = 0, found = -1;
                    for (int at = 0; at < code.Count; at++) foreach (var candidate in code[at].labels)
                        if (candidate.Equals(label)) { definitions++; found = at; }
                    if (definitions != 1 || found <= significant[target - 1] || found > significant[target])
                        throw Unsupported("player-enable branch target changed");
                }
                else if (literals.TryGetValue(i, out var literal))
                {
                    if (!Equals(instruction.operand, literal)) throw Unsupported("player-enable literal changed");
                }
                else if (i == 7)
                {
                    object argument = instruction.operand;
                    bool correct = argument is byte small ? small == 1 : argument is short medium ? medium == 1 :
                        argument is int index ? index == 1 : argument is ParameterInfo parameter &&
                        Equals(parameter.Member, __originalMethod) && parameter.Position == 1;
                    if (!correct) throw Unsupported("player-enable Boolean formatting argument changed");
                }
                else if (instruction.operand != null) throw Unsupported("unexpected player-enable operand");
            }
            MethodInfo validate = typeof(PlayerDeathTransition).GetMethod(nameof(PlayerDeathTransition.ValidatePlayerEnableStep), Members, null, Type.EmptyTypes, null);
            if (!Method(validate, typeof(PlayerDeathTransition), nameof(PlayerDeathTransition.ValidatePlayerEnableStep), typeof(void), true, Type.EmptyTypes))
                throw Unsupported("player-enable guard signature changed");
            var result = new List<CodeInstruction>();
            for (int i = 0; i < code.Count; i++)
            {
                var instruction = code[i];
                bool call = instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt;
                if (i == 0 || call || instruction.opcode == OpCodes.Ret)
                {
                    var before = new CodeInstruction(OpCodes.Call, validate);
                    before.labels.AddRange(instruction.labels); instruction.labels.Clear();
                    result.Add(before);
                }
                result.Add(instruction);
                if (call) result.Add(new CodeInstruction(OpCodes.Call, validate));
            }
            return result;
        }

        private static string MemberIdentity(object operand)
        {
            if (operand is FieldInfo field)
                return (field.IsStatic ? "S " : "I ") + field.FieldType.FullName + " " + field.DeclaringType.FullName + "." + field.Name;
            if (operand is MethodInfo method && !method.ContainsGenericParameters)
            {
                var parameters = method.GetParameters(); var names = new string[parameters.Length];
                for (int i = 0; i < names.Length; i++) names[i] = parameters[i].ParameterType.FullName;
                return (method.IsStatic ? "S " : "I ") + method.ReturnType.FullName + " " + method.DeclaringType.FullName + "." +
                    method.Name + "(" + string.Join(",", names) + ")";
            }
            return null;
        }

        private static void Require(CodeInstruction instruction, OpCode opcode, object operand = null)
        {
            if (instruction.opcode != opcode || !Equals(instruction.operand, operand))
                throw Unsupported("native player-death expression changed");
        }

        private static bool Method(MethodInfo method, Type owner, string name, Type result, bool isStatic, Type[] parameters)
        {
            if (method == null || method.DeclaringType != owner || method.Name != name || method.ReturnType != result ||
                method.IsStatic != isStatic || method.ContainsGenericParameters) return false;
            var actual = method.GetParameters();
            if (actual.Length != parameters.Length) return false;
            for (int i = 0; i < actual.Length; i++) if (actual[i].ParameterType != parameters[i]) return false;
            return true;
        }

        private static InvalidOperationException Unsupported(string reason) =>
            new InvalidOperationException("Unsupported native player-death caller IL: " + reason);
    }
}
