using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class DungeonProjectileEventPatch
    {
        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods()
        {
            yield return DungeonObjectEventPatchShape.Method(typeof(ProjectileObject), "OnHitCombat", typeof(void), typeof(CombatComponent));
            yield return DungeonObjectEventPatchShape.Method(typeof(ProjectileObject), "OnStart", typeof(void));
            yield return DungeonObjectEventPatchShape.Method(typeof(ProjectileObject), "OnHitNonCombat", typeof(void), typeof(WorldGameObject));
            yield return DungeonObjectEventPatchShape.Method(typeof(ProjectileObject), "OnOutOfScreen", typeof(void));
            yield return DungeonObjectEventPatchShape.Method(typeof(ProjectileObject), "OnMaxDistReached", typeof(void));
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            bool known = false;
            foreach (MethodBase target in TargetMethods()) if (Equals(target, __originalMethod)) known = true;
            if (!known) throw DungeonObjectEventPatchShape.Unsupported("unexpected projectile event method");
            var code = DungeonObjectEventPatchShape.Read(instructions);
            MethodInfo invoke = DungeonObjectEventPatchShape.NativeInvoke();
            MethodInfo helper = typeof(DungeonObjectEventScope).GetMethod(nameof(DungeonObjectEventScope.Invoke),
                DungeonObjectEventPatchShape.Members, null,
                new[] { typeof(EventDefinition), typeof(Vector2), typeof(Animator), typeof(Action), typeof(WorldGameObject),
                    typeof(bool).MakeByRefType(), typeof(ProjectileObject) }, null);
            if (helper == null || !helper.IsStatic || helper.ReturnType != typeof(Action))
                throw DungeonObjectEventPatchShape.Unsupported("projectile event helper signature changed");
            int match = -1, count = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (!Equals(code[i].operand, invoke)) continue;
                if (code[i].opcode != OpCodes.Callvirt && code[i].opcode != OpCodes.Call)
                    throw DungeonObjectEventPatchShape.Unsupported("event invocation opcode changed");
                match = i; count++;
            }
            if (count != 1) throw DungeonObjectEventPatchShape.Unsupported("expected one projectile event invocation");
            var source = new CodeInstruction(OpCodes.Ldarg_0);
            source.labels.AddRange(code[match].labels);
            var call = new CodeInstruction(OpCodes.Call, helper);
            foreach (var block in code[match].blocks)
                if (block.blockType == ExceptionBlockType.EndExceptionBlock) call.blocks.Add(block);
                else source.blocks.Add(block);
            var result = new List<CodeInstruction>(code.Count + 1);
            for (int i = 0; i < code.Count; i++)
                if (i == match) { result.Add(source); result.Add(call); }
                else result.Add(code[i]);
            return result;
        }
    }

    [HarmonyPatch]
    internal static class DungeonEventSpawnParentPatch
    {
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            DungeonObjectEventPatchShape.NativeInvoke();
            MethodInfo result = null;
            foreach (Type nested in typeof(EventDefinition).GetNestedTypes(DungeonObjectEventPatchShape.Members))
            {
                if (!nested.IsDefined(typeof(CompilerGeneratedAttribute), false)) continue;
                foreach (MethodInfo method in nested.GetMethods(DungeonObjectEventPatchShape.Members | BindingFlags.DeclaredOnly))
                {
                    if (!method.Name.StartsWith("<Invoke>b__", StringComparison.Ordinal)) continue;
                    if (result != null || method.IsStatic || method.IsGenericMethod ||
                        method.ReturnType != typeof(void) || method.GetParameters().Length != 0 ||
                        !HasCapturedFields(nested))
                        throw DungeonObjectEventPatchShape.Unsupported("event callback closure changed");
                    result = method;
                }
            }
            if (result == null) throw DungeonObjectEventPatchShape.Unsupported("missing event callback closure");
            return result;
        }

        private static bool HasCapturedFields(Type closure)
        {
            var expected = new HashSet<Type> { typeof(EventDefinition), typeof(Action), typeof(Vector2), typeof(WorldGameObject) };
            FieldInfo[] fields = closure.GetFields(DungeonObjectEventPatchShape.Members | BindingFlags.DeclaredOnly);
            if (fields.Length != expected.Count) return false;
            foreach (FieldInfo field in fields) if (field.IsStatic || !expected.Remove(field.FieldType)) return false;
            return expected.Count == 0;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (!Equals(TargetMethod(), __originalMethod))
                throw DungeonObjectEventPatchShape.Unsupported("unexpected event callback");
            var code = DungeonObjectEventPatchShape.Read(instructions);
            var significant = new List<int>();
            for (int i = 0; i < code.Count; i++) if (code[i].opcode != OpCodes.Nop) significant.Add(i);
            ValidateCallbackFirst(code, significant);
            MethodInfo[] effects = EffectMethods();
            MethodInfo validate = typeof(DungeonObjectEventScope).GetMethod(nameof(DungeonObjectEventScope.ValidateCompletion),
                DungeonObjectEventPatchShape.Members, null, Type.EmptyTypes, null);
            if (validate == null || !validate.IsStatic || validate.ReturnType != typeof(void))
                throw DungeonObjectEventPatchShape.Unsupported("event completion helper changed");
            var effectSites = new HashSet<int>();
            foreach (MethodInfo effect in effects)
            {
                int count = 0;
                for (int i = 0; i < code.Count; i++)
                    if (Equals(code[i].operand, effect))
                    {
                        if (code[i].opcode != OpCodes.Call && (effect.IsStatic || code[i].opcode != OpCodes.Callvirt))
                            throw DungeonObjectEventPatchShape.Unsupported("event effect call opcode changed");
                        count++; effectSites.Add(i);
                    }
                if (count != 1) throw DungeonObjectEventPatchShape.Unsupported("event effect call count changed");
            }
            var flags = DungeonObjectEventPatchShape.Members;
            FieldInfo main = typeof(MainGame).GetField("me", flags);
            MethodInfo root = typeof(MainGame).GetProperty("dungeon_root", flags)?.GetGetMethod(true);
            FieldInfo loaded = typeof(TextureDrawer).GetField("dungeon_is_loaded_now", flags);
            FieldInfo world = typeof(MainGame).GetField("world_root", flags);
            MethodInfo transform = typeof(Component).GetProperty("transform", flags)?.GetGetMethod(true);
            MethodInfo helper = typeof(DungeonObjectEventScope).GetMethod(nameof(DungeonObjectEventScope.ResolveSpawnParent),
                flags, null, Type.EmptyTypes, null);
            if (main == null || !main.IsStatic || main.FieldType != typeof(MainGame) ||
                root == null || root.IsStatic || root.ReturnType != typeof(TextureDrawer) || root.GetParameters().Length != 0 ||
                loaded == null || loaded.IsStatic || loaded.FieldType != typeof(bool) ||
                world == null || world.IsStatic || world.FieldType != typeof(Transform) ||
                transform == null || transform.IsStatic || transform.ReturnType != typeof(Transform) || transform.GetParameters().Length != 0 ||
                helper == null || !helper.IsStatic || helper.ReturnType != typeof(Transform))
                throw DungeonObjectEventPatchShape.Unsupported("spawn parent member signatures changed");

            int start = -1, loads = 0, getters = 0;
            for (int p = 0; p < significant.Count; p++)
            {
                var item = code[significant[p]];
                if (Equals(item.operand, root)) getters++;
                if (!Equals(item.operand, loaded)) continue;
                loads++;
                if (p < 2 || p + 8 >= significant.Count) throw DungeonObjectEventPatchShape.Unsupported("incomplete parent expression");
                int s = p - 2;
                Func<int, CodeInstruction> at = offset => code[significant[s + offset]];
                if (!Is(at(0), OpCodes.Ldsfld, main) || !IsCall(at(1), root) || !Is(at(2), OpCodes.Ldfld, loaded) ||
                    (at(3).opcode != OpCodes.Brtrue && at(3).opcode != OpCodes.Brtrue_S) || !(at(3).operand is Label) ||
                    !Is(at(4), OpCodes.Ldsfld, main) || !Is(at(5), OpCodes.Ldfld, world) ||
                    (at(6).opcode != OpCodes.Br && at(6).opcode != OpCodes.Br_S) || !(at(6).operand is Label) ||
                    !Is(at(7), OpCodes.Ldsfld, main) || !IsCall(at(8), root) || !IsCall(at(9), transform) ||
                    !IsStoreLocal(at(10)))
                    throw DungeonObjectEventPatchShape.Unsupported("spawn parent ternary changed");
                Label dungeon = (Label)at(3).operand, join = (Label)at(6).operand;
                if (dungeon.Equals(join) || at(7).labels.Count != 1 || !at(7).labels.Contains(dungeon) ||
                    !at(10).labels.Contains(join))
                    throw DungeonObjectEventPatchShape.Unsupported("spawn parent branch targets changed");
                int begin = significant[s], end = significant[s + 9], dungeonIndex = significant[s + 7], joinIndex = significant[s + 10];
                for (int i = begin + 1; i <= end; i++)
                    if (code[i].blocks.Count != 0 || (code[i].labels.Count != 0 && i != dungeonIndex))
                        throw DungeonObjectEventPatchShape.Unsupported("interior entry in spawn parent expression");
                // No third-party branch may enter the old dungeon arm or skip
                // the new resolver by jumping directly to its local store.
                for (int i = 0; i < code.Count; i++)
                {
                    if (BranchesTo(code[i], dungeon) && i != significant[s + 3])
                        throw DungeonObjectEventPatchShape.Unsupported("external branch into spawn parent arm");
                    foreach (Label label in code[joinIndex].labels)
                        if (BranchesTo(code[i], label) && i != significant[s + 6])
                            throw DungeonObjectEventPatchShape.Unsupported("external branch bypasses spawn parent resolver");
                }
                start = s;
            }
            if (loads != 1 || getters != 2 || start < 0)
                throw DungeonObjectEventPatchShape.Unsupported("expected one complete spawn parent expression");
            for (int offset = 0; offset < 10; offset++)
            {
                int index = significant[start + offset];
                var replacement = new CodeInstruction(offset == 0 ? OpCodes.Call : OpCodes.Nop, offset == 0 ? helper : null);
                // The internal arm label stays at its original (now NOP)
                // position; its only validated incoming branch is also removed.
                replacement.labels.AddRange(code[index].labels);
                replacement.blocks.AddRange(code[index].blocks);
                code[index] = replacement;
            }
            var result = new List<CodeInstruction>(code.Count + effects.Length);
            for (int i = 0; i < code.Count; i++)
            {
                if (!effectSites.Contains(i)) { result.Add(code[i]); continue; }
                // The void check consumes none of the already-loaded native
                // arguments. It runs after constructors/logging/earlier effects
                // and before another mutation can touch a replacement world.
                var check = new CodeInstruction(OpCodes.Call, validate);
                check.labels.AddRange(code[i].labels);
                var effect = new CodeInstruction(code[i].opcode, code[i].operand);
                foreach (ExceptionBlock block in code[i].blocks)
                    if (block.blockType == ExceptionBlockType.EndExceptionBlock) effect.blocks.Add(block);
                    else check.blocks.Add(block);
                result.Add(check); result.Add(effect);
            }
            return result;
        }

        private static void ValidateCallbackFirst(List<CodeInstruction> code, List<int> significant)
        {
            FieldInfo callback = null;
            foreach (FieldInfo field in TargetMethod().DeclaringType.GetFields(DungeonObjectEventPatchShape.Members | BindingFlags.DeclaredOnly))
                if (field.FieldType == typeof(Action)) callback = field;
            MethodInfo invoke = typeof(Action).GetMethod("Invoke", Type.EmptyTypes);
            if (callback == null || significant.Count < 7)
                throw DungeonObjectEventPatchShape.Unsupported("missing guarded event callback");
            Func<int, CodeInstruction> at = offset => code[significant[offset]];
            if (at(0).opcode != OpCodes.Ldarg_0 || !Is(at(1), OpCodes.Ldfld, callback) ||
                (at(2).opcode != OpCodes.Brfalse && at(2).opcode != OpCodes.Brfalse_S) || !(at(2).operand is Label) ||
                at(3).opcode != OpCodes.Ldarg_0 || !Is(at(4), OpCodes.Ldfld, callback) || !IsCall(at(5), invoke) ||
                !at(6).labels.Contains((Label)at(2).operand))
                throw DungeonObjectEventPatchShape.Unsupported("native callback is no longer the first event action");
            int calls = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (Equals(code[i].operand, invoke)) calls++;
                if (i > significant[0] && i <= significant[5] && (code[i].labels.Count != 0 || code[i].blocks.Count != 0))
                    throw DungeonObjectEventPatchShape.Unsupported("interior entry into guarded event callback");
            }
            if (calls != 1) throw DungeonObjectEventPatchShape.Unsupported("event callback invocation count changed");
        }

        private static MethodInfo[] EffectMethods() => new[]
        {
            Effect(typeof(WorldMap), "SpawnWGO", typeof(WorldGameObject), true, typeof(Transform), typeof(string), typeof(Vector3?)),
            Effect(typeof(WorldMap), "SpawnWSO", typeof(WorldSimpleObject), true, typeof(Transform), typeof(string), typeof(Vector2?)),
            Effect(typeof(DropResGameObject), "Drop", typeof(DropResGameObject), true, typeof(Vector3), typeof(Item), typeof(Transform), typeof(Direction), typeof(float), typeof(int), typeof(bool), typeof(bool)),
            Effect(typeof(WorldGameObject), "SetParam", typeof(void), false, typeof(GameRes)),
            Effect(typeof(WorldGameObject), "FireEvent", typeof(void), false, typeof(string), typeof(float))
        };

        private static MethodInfo Effect(Type owner, string name, Type result, bool isStatic, params Type[] parameters)
        {
            var method = owner.GetMethod(name, DungeonObjectEventPatchShape.Members, null, parameters, null);
            if (method == null || method.IsStatic != isStatic || method.ReturnType != result || method.IsGenericMethod)
                throw DungeonObjectEventPatchShape.Unsupported("event effect signature changed");
            return method;
        }

        private static bool Is(CodeInstruction code, OpCode opcode, object operand) => code.opcode == opcode && Equals(code.operand, operand);
        private static bool IsCall(CodeInstruction code, MethodInfo method) =>
            (code.opcode == OpCodes.Call || code.opcode == OpCodes.Callvirt) && Equals(code.operand, method);
        private static bool IsStoreLocal(CodeInstruction code) => code.opcode == OpCodes.Stloc || code.opcode == OpCodes.Stloc_S ||
            code.opcode == OpCodes.Stloc_0 || code.opcode == OpCodes.Stloc_1 || code.opcode == OpCodes.Stloc_2 || code.opcode == OpCodes.Stloc_3;
        private static bool BranchesTo(CodeInstruction code, Label label)
        {
            if (code.operand is Label target) return target.Equals(label);
            if (code.operand is Label[] targets) foreach (Label candidate in targets) if (candidate.Equals(label)) return true;
            return false;
        }
    }

    internal static class DungeonObjectEventPatchShape
    {
        internal const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        internal static MethodInfo NativeInvoke() => Method(typeof(EventDefinition), "Invoke", typeof(Action),
            typeof(Vector2), typeof(Animator), typeof(Action), typeof(WorldGameObject), typeof(bool).MakeByRefType());

        internal static MethodInfo Method(Type owner, string name, Type result, params Type[] args)
        {
            MethodInfo method = owner.GetMethod(name, Members, null, args, null);
            if (method == null || method.IsStatic || method.IsGenericMethod || method.ReturnType != result || method.DeclaringType != owner)
                throw Unsupported("native method signature changed: " + owner.Name + "." + name);
            return method;
        }

        internal static List<CodeInstruction> Read(IEnumerable<CodeInstruction> instructions)
        {
            if (instructions == null) throw Unsupported("missing instructions");
            var code = new List<CodeInstruction>(instructions);
            foreach (var item in code)
                if (item == null || (item.opcode == OpCodes.Nop && item.operand != null))
                    throw Unsupported("invalid instruction");
            return code;
        }

        internal static InvalidOperationException Unsupported(string message) =>
            new InvalidOperationException("Unsupported native dungeon object event IL: " + message);
    }
}
