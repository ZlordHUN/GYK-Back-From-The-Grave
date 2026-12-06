using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    // IDs are a separate namespace from ContinuationSite IDs. Each target is
    // validated as a complete method body before observer movement is admitted.
    internal enum ObservedNativeMovementTranspilerTarget
    {
        GoTo = 0,
        FollowTarget = 1,
        StopMovement = 2,
        UpdateFollowing = 3,
        UpdateGoToVector = 4,
        OnCameToLastPoint = 5,
        ChangeMovementState = 6,
        OnComplete = 7,
        OnPathFailed = 8,
        UpdatePathfinding = 9,
        FixedUpdateComponent = 10,
        StopFollowByDelay = 11,
        GoToCompletionCallback = 12,
        RestoreSpeedAfterWalking = 13
    }

    internal static class ObservedNativeMovementContinuationTranspiler
    {
        private sealed class CallRule
        {
            internal readonly MethodBase Anchor;
            internal readonly string DeclaringType;
            internal readonly string Method;
            internal readonly int ExpectedCount;
            internal readonly ObservedNativeMovementContinuationSite[] Sites;

            internal CallRule(MethodBase anchor, int expectedCount,
                params ObservedNativeMovementContinuationSite[] sites)
            {
                Anchor = anchor ?? throw new InvalidOperationException("A native movement callsite signature is unavailable.");
                DeclaringType = anchor.DeclaringType?.FullName;
                Method = anchor.Name;
                ExpectedCount = expectedCount;
                Sites = sites;
            }

            internal bool ArmsPermit => Sites != null && Sites.Length != 0;
        }

        private static readonly string extensionToolsType = "ExtentionTools";
        private static readonly string worldObjectType = "WorldGameObject";

        internal static IEnumerable<CodeInstruction> Rewrite(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator generator,
            MethodBase original,
            ObservedNativeMovementTranspilerTarget target)
        {
            List<CodeInstruction> originalCode = instructions == null
                ? null : instructions.Select(code => code == null ? null : new CodeInstruction(code)).ToList();
            if (originalCode == null || generator == null || !TargetSignatureMatches(original, target))
            {
                ObservedNativeMovementCommandFence.ReportPatchValidation((int)target, false);
                return originalCode ?? Enumerable.Empty<CodeInstruction>();
            }
            if (target == ObservedNativeMovementTranspilerTarget.OnComplete &&
                !HasValidatedOnCompleteRetainedCallbackStack(originalCode, original))
            {
                ObservedNativeMovementCommandFence.ReportPatchValidation((int)target, false);
                return originalCode;
            }

            // Keep a pristine rollback copy: rewriting callsite labels/blocks is
            // speculative until every expected anchor is found.
            List<CodeInstruction> candidateCode = originalCode
                .Select(code => code == null ? null : new CodeInstruction(code)).ToList();

            try
            {
                List<CallRule> rules = RulesFor(target);
                var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
                var observed = rules.ToDictionary(rule => RuleKey(rule.DeclaringType, rule.Method), _ => 0,
                    StringComparer.Ordinal);
                var rewritten = new List<CodeInstruction>(candidateCode.Count + 48);

                for (int index = 0; index < candidateCode.Count; index++)
                {
                    CodeInstruction instruction = candidateCode[index];
                    CallRule rule = FindRule(instruction, rules);
                    if (rule == null)
                    {
                        rewritten.Add(instruction);
                        continue;
                    }

                    string key = RuleKey(rule.DeclaringType, rule.Method);
                    int occurrence = occurrences.TryGetValue(key, out int prior) ? prior : 0;
                    occurrences[key] = occurrence + 1;
                    observed[key]++;
                    if (instruction.operand is not MethodBase called || called.ReturnType() != typeof(void) ||
                        rule.ArmsPermit && called.IsStatic ||
                        instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt ||
                        rule.ArmsPermit && occurrence >= rule.Sites.Length ||
                        IsInsideProtectedRegion(originalCode, index) ||
                        !HasExpectedAnchorStack(originalCode, original, index, called,
                            target == ObservedNativeMovementTranspilerTarget.OnComplete &&
                            string.Equals(called.DeclaringType?.FullName, worldObjectType, StringComparison.Ordinal) &&
                            string.Equals(called.Name, "OnCameToGDPoint", StringComparison.Ordinal)))
                    {
                        ObservedNativeMovementCommandFence.ReportPatchValidation((int)target, false);
                        return originalCode;
                    }

                    LocalBuilder retainedCompletionCallback = null;
                    if (rule.ArmsPermit)
                        rewritten.AddRange(BuildPermitPrefix(generator, instruction, called,
                            KindFor(called), rule.Sites[occurrence]));
                    else if (target == ObservedNativeMovementTranspilerTarget.OnComplete &&
                        string.Equals(called.DeclaringType?.FullName, worldObjectType, StringComparison.Ordinal) &&
                        string.Equals(called.Name, "OnCameToGDPoint", StringComparison.Ordinal))
                        rewritten.AddRange(BuildOnCompleteRetainedCallbackPrefix(
                            generator, instruction, called, out retainedCompletionCallback));
                    else if (target == ObservedNativeMovementTranspilerTarget.OnComplete &&
                        string.Equals(called.DeclaringType?.FullName, extensionToolsType, StringComparison.Ordinal) &&
                        string.Equals(called.Name, "TryInvoke", StringComparison.Ordinal))
                        rewritten.AddRange(BuildCompletionCallbackArmPrefix(generator, instruction, called));

                    rewritten.Add(instruction);
                    if (target == ObservedNativeMovementTranspilerTarget.OnComplete &&
                        string.Equals(called.DeclaringType?.FullName, extensionToolsType, StringComparison.Ordinal) &&
                        string.Equals(called.Name, "TryInvoke", StringComparison.Ordinal))
                    {
                        rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0));
                        rewritten.Add(new CodeInstruction(OpCodes.Call,
                            AccessTools.Method(typeof(ObservedNativeMovementCommandFence),
                                nameof(ObservedNativeMovementCommandFence.ClearCompletionCallbackPermit))));
                    }
                    rewritten.AddRange(BuildContinuationGuard(
                        generator, original, retainedCompletionCallback));
                }

                foreach (CallRule rule in rules)
                {
                    string key = RuleKey(rule.DeclaringType, rule.Method);
                    int actual = observed[key];
                    if (actual != rule.ExpectedCount ||
                        rule.ArmsPermit && actual != rule.Sites.Length)
                    {
                        ObservedNativeMovementCommandFence.ReportPatchValidation((int)target, false);
                        return originalCode;
                    }
                }

                ObservedNativeMovementCommandFence.ReportPatchValidation((int)target, true);
                return rewritten;
            }
            catch
            {
                // Fail closed for observer admission; Harmony still receives
                // the exact original IL so unrelated native movement works.
                ObservedNativeMovementCommandFence.ReportPatchValidation((int)target, false);
                return originalCode;
            }
        }

        private static IEnumerable<CodeInstruction> BuildPermitPrefix(
            ILGenerator generator,
            CodeInstruction call,
            MethodBase target,
            ObservedNativeMovementEntryKind kind,
            ObservedNativeMovementContinuationSite site)
        {
            ParameterInfo[] parameters = target.GetParameters();
            var argumentLocals = new LocalBuilder[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
                argumentLocals[i] = generator.DeclareLocal(parameters[i].ParameterType);
            LocalBuilder receiver = generator.DeclareLocal(target.DeclaringType);

            var prefix = new List<CodeInstruction>();
            for (int i = argumentLocals.Length - 1; i >= 0; i--)
                prefix.Add(new CodeInstruction(OpCodes.Stloc, argumentLocals[i]));
            prefix.Add(new CodeInstruction(OpCodes.Stloc, receiver));
            prefix.Add(new CodeInstruction(OpCodes.Ldloc, receiver));
            prefix.Add(new CodeInstruction(OpCodes.Ldc_I4, (int)kind));
            prefix.Add(new CodeInstruction(OpCodes.Ldc_I4, (int)site));
            prefix.Add(new CodeInstruction(OpCodes.Call,
                AccessTools.Method(typeof(ObservedNativeMovementCommandFence),
                    nameof(ObservedNativeMovementCommandFence.TryArmInternalContinuation))));
            Label proceed = generator.DefineLabel();
            prefix.Add(new CodeInstruction(OpCodes.Brtrue, proceed));
            prefix.Add(new CodeInstruction(OpCodes.Ret));
            var resume = new CodeInstruction(OpCodes.Nop);
            resume.labels.Add(proceed);
            prefix.Add(resume);
            prefix.Add(new CodeInstruction(OpCodes.Ldloc, receiver));
            for (int i = 0; i < argumentLocals.Length; i++)
                prefix.Add(new CodeInstruction(OpCodes.Ldloc, argumentLocals[i]));

            MoveInstructionMetadataToFirst(call, prefix);
            return prefix;
        }

        private static IEnumerable<CodeInstruction> BuildCompletionCallbackArmPrefix(
            ILGenerator generator,
            CodeInstruction call,
            MethodBase target)
        {
            ParameterInfo[] parameters = target.GetParameters();
            if (!target.IsStatic || parameters.Length != 1 ||
                !typeof(Delegate).IsAssignableFrom(parameters[0].ParameterType))
                throw new InvalidOperationException("The OnComplete callback anchor has an unsupported signature.");

            LocalBuilder callback = generator.DeclareLocal(parameters[0].ParameterType);
            var prefix = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Stloc, callback),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldloc, callback),
                new CodeInstruction(OpCodes.Call,
                    AccessTools.Method(typeof(ObservedNativeMovementCommandFence),
                        nameof(ObservedNativeMovementCommandFence.TryArmCompletionCallback))),
                new CodeInstruction(OpCodes.Ldloc, callback)
            };
            MoveInstructionMetadataToFirst(call, prefix);
            return prefix;
        }

        private static IEnumerable<CodeInstruction> BuildOnCompleteRetainedCallbackPrefix(
            ILGenerator generator,
            CodeInstruction call,
            MethodBase target,
            out LocalBuilder retainedCallback)
        {
            ParameterInfo[] parameters = target.GetParameters();
            if (target.IsStatic || parameters.Length != 1 ||
                parameters[0].ParameterType != typeof(GDPoint) ||
                !string.Equals(target.DeclaringType?.FullName, worldObjectType, StringComparison.Ordinal))
                throw new InvalidOperationException("The OnComplete GD-point anchor has an unsupported stack signature.");

            LocalBuilder point = generator.DeclareLocal(parameters[0].ParameterType);
            LocalBuilder receiver = generator.DeclareLocal(target.DeclaringType);
            retainedCallback = generator.DeclareLocal(typeof(GJCommons.VoidDelegate));
            var prefix = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Stloc, point),
                new CodeInstruction(OpCodes.Stloc, receiver),
                new CodeInstruction(OpCodes.Stloc, retainedCallback),
                new CodeInstruction(OpCodes.Ldloc, receiver),
                new CodeInstruction(OpCodes.Ldloc, point)
            };
            MoveInstructionMetadataToFirst(call, prefix);
            return prefix;
        }

        // Native OnComplete keeps its saved on_complete delegate below the
        // WorldGameObject/GDPoint arguments until the later TryInvoke. Validate
        // that stack fact from the actual instruction graph before emitting a
        // spill/reload sequence; matching only the called method signature is
        // not sufficient to safely inject the early guard.
        private static bool HasValidatedOnCompleteRetainedCallbackStack(
            IList<CodeInstruction> code,
            MethodBase original)
        {
            FieldInfo completionField = typeof(MovementComponent).GetField(
                "on_complete", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            int anchorIndex = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i]?.operand is not MethodBase called ||
                    code[i].opcode != OpCodes.Call && code[i].opcode != OpCodes.Callvirt ||
                    !string.Equals(called.DeclaringType?.FullName, worldObjectType, StringComparison.Ordinal) ||
                    !string.Equals(called.Name, "OnCameToGDPoint", StringComparison.Ordinal))
                    continue;
                if (anchorIndex >= 0)
                    return false;
                anchorIndex = i;
            }
            if (completionField == null || anchorIndex < 0)
                return false;

            var labelIndexes = new Dictionary<Label, int>();
            for (int i = 0; i < code.Count; i++)
                foreach (Label label in code[i].labels)
                    labelIndexes[label] = i;

            var incoming = new List<int>[code.Count];
            var queued = new bool[code.Count];
            var work = new Queue<int>();
            incoming[0] = new List<int>();
            work.Enqueue(0);
            queued[0] = true;
            while (work.Count != 0)
            {
                int index = work.Dequeue();
                queued[index] = false;
                List<int> stack = new List<int>(incoming[index]);
                CodeInstruction instruction = code[index];
                if (instruction == null || !ApplyStackEffect(instruction, stack, original, completionField))
                    return false;

                var successors = new List<int>(2);
                if (instruction.opcode.FlowControl == FlowControl.Branch ||
                    instruction.opcode.FlowControl == FlowControl.Cond_Branch)
                {
                    if (instruction.opcode == OpCodes.Switch)
                    {
                        if (instruction.operand is not Label[] labels)
                            return false;
                        foreach (Label label in labels)
                            if (!labelIndexes.TryGetValue(label, out int destination))
                                return false;
                            else
                                successors.Add(destination);
                        if (index + 1 < code.Count)
                            successors.Add(index + 1);
                    }
                    else
                    {
                        if (instruction.operand is not Label label ||
                            !labelIndexes.TryGetValue(label, out int destination))
                            return false;
                        successors.Add(destination);
                        if (instruction.opcode.FlowControl == FlowControl.Cond_Branch && index + 1 < code.Count)
                            successors.Add(index + 1);
                    }
                }
                else if (instruction.opcode.FlowControl != FlowControl.Return &&
                    instruction.opcode.FlowControl != FlowControl.Throw && index + 1 < code.Count)
                {
                    successors.Add(index + 1);
                }

                foreach (int successor in successors)
                {
                    if (successor < 0 || successor >= code.Count)
                        return false;
                    if (incoming[successor] == null)
                    {
                        incoming[successor] = new List<int>(stack);
                        if (!queued[successor])
                        {
                            queued[successor] = true;
                            work.Enqueue(successor);
                        }
                        continue;
                    }
                    if (incoming[successor].Count != stack.Count)
                        return false;
                    bool changed = false;
                    for (int slot = 0; slot < stack.Count; slot++)
                    {
                        if (incoming[successor][slot] == stack[slot])
                            continue;
                        if (incoming[successor][slot] != 0)
                        {
                            incoming[successor][slot] = 0;
                            changed = true;
                        }
                    }
                    if (changed && !queued[successor])
                    {
                        queued[successor] = true;
                        work.Enqueue(successor);
                    }
                }
            }
            List<int> anchorStack = incoming[anchorIndex];
            MethodBase anchorMethod = (MethodBase)code[anchorIndex].operand;
            int expectedDepth = anchorMethod.GetParameters().Length +
                (anchorMethod.IsStatic ? 0 : 1) + 1;
            return anchorStack != null && anchorStack.Count == expectedDepth &&
                anchorStack.Count != 0 && anchorStack[0] == 1 && anchorStack.Count(value => value == 1) == 1;
        }

        private static bool HasExpectedAnchorStack(
            IList<CodeInstruction> code,
            MethodBase original,
            int anchorIndex,
            MethodBase anchor,
            bool retainedCompletionCallback)
        {
            FieldInfo completionField = typeof(MovementComponent).GetField(
                "on_complete", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (completionField == null || code == null || code.Count == 0 ||
                anchorIndex < 0 || anchorIndex >= code.Count)
                return false;

            var labelIndexes = new Dictionary<Label, int>();
            for (int i = 0; i < code.Count; i++)
                foreach (Label label in code[i].labels)
                    labelIndexes[label] = i;

            var incoming = new List<int>[code.Count];
            var queued = new bool[code.Count];
            var work = new Queue<int>();
            incoming[0] = new List<int>();
            work.Enqueue(0);
            queued[0] = true;
            while (work.Count != 0)
            {
                int index = work.Dequeue();
                queued[index] = false;
                List<int> stack = new List<int>(incoming[index]);
                CodeInstruction instruction = code[index];
                if (instruction == null || !ApplyStackEffect(instruction, stack, original, completionField))
                    return false;

                var successors = new List<int>(2);
                if (instruction.opcode.FlowControl == FlowControl.Branch ||
                    instruction.opcode.FlowControl == FlowControl.Cond_Branch)
                {
                    if (instruction.opcode == OpCodes.Switch)
                    {
                        if (instruction.operand is not Label[] labels)
                            return false;
                        foreach (Label label in labels)
                            if (!labelIndexes.TryGetValue(label, out int destination))
                                return false;
                            else
                                successors.Add(destination);
                        if (index + 1 < code.Count)
                            successors.Add(index + 1);
                    }
                    else
                    {
                        if (instruction.operand is not Label label ||
                            !labelIndexes.TryGetValue(label, out int destination))
                            return false;
                        successors.Add(destination);
                        if (instruction.opcode.FlowControl == FlowControl.Cond_Branch && index + 1 < code.Count)
                            successors.Add(index + 1);
                    }
                }
                else if (instruction.opcode.FlowControl != FlowControl.Return &&
                    instruction.opcode.FlowControl != FlowControl.Throw && index + 1 < code.Count)
                {
                    successors.Add(index + 1);
                }

                foreach (int successor in successors)
                {
                    if (successor < 0 || successor >= code.Count)
                        return false;
                    if (incoming[successor] == null)
                    {
                        incoming[successor] = new List<int>(stack);
                        if (!queued[successor])
                        {
                            queued[successor] = true;
                            work.Enqueue(successor);
                        }
                        continue;
                    }
                    if (incoming[successor].Count != stack.Count)
                        return false;
                    bool changed = false;
                    for (int slot = 0; slot < stack.Count; slot++)
                    {
                        if (incoming[successor][slot] == stack[slot])
                            continue;
                        if (incoming[successor][slot] != 0)
                        {
                            incoming[successor][slot] = 0;
                            changed = true;
                        }
                    }
                    if (changed && !queued[successor])
                    {
                        queued[successor] = true;
                        work.Enqueue(successor);
                    }
                }
            }

            List<int> anchorStack = incoming[anchorIndex];
            int expectedDepth = anchor.GetParameters().Length + (anchor.IsStatic ? 0 : 1);
            if (!retainedCompletionCallback)
                return anchorStack != null && anchorStack.Count == expectedDepth;
            expectedDepth++;
            return anchorStack != null && anchorStack.Count == expectedDepth && anchorStack.Count != 0 &&
                anchorStack[0] == 1 && anchorStack.Count(value => value == 1) == 1;
        }

        private static bool ApplyStackEffect(
            CodeInstruction instruction,
            IList<int> stack,
            MethodBase original,
            FieldInfo completionField)
        {
            OpCode opcode = instruction.opcode;
            if (opcode == OpCodes.Dup)
            {
                if (stack.Count == 0) return false;
                stack.Add(stack[stack.Count - 1]);
                return true;
            }
            if (opcode == OpCodes.Leave || opcode == OpCodes.Leave_S)
            {
                stack.Clear();
                return true;
            }
            if ((opcode == OpCodes.Ldfld || opcode == OpCodes.Ldflda) &&
                instruction.operand is FieldInfo field &&
                (field.Equals(completionField) || field.DeclaringType == completionField.DeclaringType &&
                    string.Equals(field.Name, completionField.Name, StringComparison.Ordinal)))
            {
                if (stack.Count < 1) return false;
                stack.RemoveAt(stack.Count - 1);
                stack.Add(opcode == OpCodes.Ldfld ? 1 : 0);
                return true;
            }
            if (opcode == OpCodes.Call || opcode == OpCodes.Callvirt || opcode == OpCodes.Newobj)
            {
                if (instruction.operand is not MethodBase called)
                    return false;
                int pop = called.GetParameters().Length +
                    (opcode == OpCodes.Newobj || called.IsStatic ? 0 : 1);
                if (stack.Count < pop) return false;
                for (int i = 0; i < pop; i++)
                    stack.RemoveAt(stack.Count - 1);
                if (opcode == OpCodes.Newobj || called is ConstructorInfo ||
                    called is MethodInfo method && method.ReturnType != typeof(void))
                    stack.Add(0);
                return true;
            }
            if (opcode == OpCodes.Calli)
                return false;

            int popCount = FixedPopCount(opcode.StackBehaviourPop);
            int pushCount = FixedPushCount(opcode.StackBehaviourPush);
            if (opcode == OpCodes.Ret)
                popCount = original is MethodInfo returnMethod &&
                    returnMethod.ReturnType != typeof(void) ? 1 : 0;
            if (popCount < 0 || pushCount < 0 || stack.Count < popCount)
                return false;
            for (int i = 0; i < popCount; i++)
                stack.RemoveAt(stack.Count - 1);
            for (int i = 0; i < pushCount; i++)
                stack.Add(0);
            if (opcode == OpCodes.Ret && stack.Count != 0)
                return false;
            return true;
        }

        private static int FixedPopCount(StackBehaviour behavior)
        {
            switch (behavior)
            {
                case StackBehaviour.Pop0: return 0;
                case StackBehaviour.Pop1:
                case StackBehaviour.Popi:
                case StackBehaviour.Popref: return 1;
                case StackBehaviour.Pop1_pop1:
                case StackBehaviour.Popi_pop1:
                case StackBehaviour.Popi_popi:
                case StackBehaviour.Popi_popi8:
                case StackBehaviour.Popi_popr4:
                case StackBehaviour.Popi_popr8:
                case StackBehaviour.Popref_pop1:
                case StackBehaviour.Popref_popi: return 2;
                case StackBehaviour.Popi_popi_popi:
                case StackBehaviour.Popref_popi_pop1:
                case StackBehaviour.Popref_popi_popi:
                case StackBehaviour.Popref_popi_popi8:
                case StackBehaviour.Popref_popi_popr4:
                case StackBehaviour.Popref_popi_popr8:
                case StackBehaviour.Popref_popi_popref: return 3;
                default: return -1;
            }
        }

        private static int FixedPushCount(StackBehaviour behavior)
        {
            switch (behavior)
            {
                case StackBehaviour.Push0: return 0;
                case StackBehaviour.Push1:
                case StackBehaviour.Pushi:
                case StackBehaviour.Pushi8:
                case StackBehaviour.Pushr4:
                case StackBehaviour.Pushr8:
                case StackBehaviour.Pushref: return 1;
                case StackBehaviour.Push1_push1: return 2;
                default: return -1;
            }
        }

        private static IEnumerable<CodeInstruction> BuildContinuationGuard(
            ILGenerator generator,
            MethodBase original,
            LocalBuilder retainedStackValue = null)
        {
            Label proceed = generator.DefineLabel();
            if (original?.DeclaringType == typeof(MovementComponent))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
            }
            else
            {
                FieldInfo movementField = GetCapturedMovementField(original?.DeclaringType);
                if (movementField == null)
                    throw new InvalidOperationException("The GoTo completion wrapper has no captured movement owner.");
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld, movementField);
            }
            yield return new CodeInstruction(OpCodes.Call,
                AccessTools.Method(typeof(ObservedNativeMovementCommandFence),
                    nameof(ObservedNativeMovementCommandFence.ShouldContinueObservedNativeCall)));
            yield return new CodeInstruction(OpCodes.Brtrue, proceed);
            yield return new CodeInstruction(OpCodes.Ret);
            var resume = new CodeInstruction(OpCodes.Nop);
            resume.labels.Add(proceed);
            yield return resume;
            if (retainedStackValue != null)
                yield return new CodeInstruction(OpCodes.Ldloc, retainedStackValue);
        }

        private static void MoveInstructionMetadataToFirst(
            CodeInstruction instruction,
            IList<CodeInstruction> prefix)
        {
            if (prefix.Count == 0) return;
            prefix[0].labels.AddRange(instruction.labels);
            instruction.labels.Clear();
            prefix[0].blocks.AddRange(instruction.blocks);
            instruction.blocks.Clear();
        }

        private static CallRule FindRule(CodeInstruction instruction, IList<CallRule> rules)
        {
            if (instruction == null || instruction.operand is not MethodBase called ||
                instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt)
                return null;
            return rules.FirstOrDefault(rule => SameMethod(called, rule.Anchor));
        }

        private static bool SameMethod(MethodBase actual, MethodBase expected)
        {
            if (actual == null || expected == null) return false;
            if (Equals(actual, expected)) return true;
            try
            {
                return actual.Module == expected.Module &&
                    actual.MetadataToken == expected.MetadataToken &&
                    actual.DeclaringType == expected.DeclaringType;
            }
            catch { return false; }
        }

        private static bool IsInsideProtectedRegion(IList<CodeInstruction> code, int anchorIndex)
        {
            int depth = 0;
            for (int index = 0; index <= anchorIndex; index++)
            {
                CodeInstruction instruction = code[index];
                if (instruction == null) return true;
                if (index == anchorIndex && depth > 0)
                    return true;
                foreach (ExceptionBlock block in instruction.blocks)
                {
                    if (block.blockType == ExceptionBlockType.BeginExceptionBlock)
                    {
                        depth++;
                        if (index == anchorIndex) return true;
                    }
                    else if (block.blockType == ExceptionBlockType.EndExceptionBlock)
                    {
                        // Conservatively reject an anchor sharing the end
                        // marker: Harmony's EH marker placement varies between
                        // versions, but the original call may still be protected.
                        if (index == anchorIndex && depth > 0) return true;
                        if (depth <= 0) return true;
                        depth--;
                    }
                }
            }
            return false;
        }

        private static string RuleKey(string declaringType, string method) => declaringType + "::" + method;

        private static ObservedNativeMovementEntryKind KindFor(MethodBase method)
        {
            switch (method.Name)
            {
                case "GoTo": return ObservedNativeMovementEntryKind.GoTo;
                case "FollowTarget": return ObservedNativeMovementEntryKind.FollowTarget;
                case "StopMovement": return ObservedNativeMovementEntryKind.StopMovement;
                case "ChangeMovementState": return ObservedNativeMovementEntryKind.ChangeMovementState;
                case "StopImmediate": return ObservedNativeMovementEntryKind.StopImmediate;
                case "UpdateMovement": return ObservedNativeMovementEntryKind.UpdateMovement;
                case "UpdatePathfinding": return ObservedNativeMovementEntryKind.UpdatePathfinding;
                case "SetMovementDir": return ObservedNativeMovementEntryKind.SetMovementDir;
                case "SetSpeed": return ObservedNativeMovementEntryKind.SetSpeed;
                case "OnComplete": return ObservedNativeMovementEntryKind.OnComplete;
                case "OnCameToLastPoint": return ObservedNativeMovementEntryKind.OnCameToLastPoint;
                case "RestoreSpeedAfterWalking": return ObservedNativeMovementEntryKind.RestoreSpeedAfterWalking;
                default: throw new InvalidOperationException("No observed-movement continuation kind is defined.");
            }
        }

        private static bool TargetSignatureMatches(
            MethodBase method,
            ObservedNativeMovementTranspilerTarget target)
        {
            if (method == null || method is not MethodInfo info || info.ReturnType != typeof(void))
                return false;
            ParameterInfo[] parameters = method.GetParameters();
            if (target == ObservedNativeMovementTranspilerTarget.GoToCompletionCallback)
            {
                Type closure = method.DeclaringType;
                return closure?.DeclaringType == typeof(MovementComponent) &&
                    closure.Name == "<>c__DisplayClass109_0" && method.Name == "<GoTo>b__1" &&
                    parameters.Length == 0 && GetCapturedMovementField(closure) != null;
            }
            if (method.DeclaringType != typeof(MovementComponent))
                return false;
            switch (target)
            {
                case ObservedNativeMovementTranspilerTarget.GoTo:
                    return method.Name == "GoTo" && parameters.Length == 10 &&
                        parameters[0].ParameterType.FullName == "UnityEngine.Vector2";
                case ObservedNativeMovementTranspilerTarget.FollowTarget:
                    return method.Name == "FollowTarget" && parameters.Length == 5 &&
                        parameters[0].ParameterType.FullName == "UnityEngine.Transform";
                case ObservedNativeMovementTranspilerTarget.StopMovement:
                    return method.Name == "StopMovement" && parameters.Length == 0;
                case ObservedNativeMovementTranspilerTarget.UpdateFollowing:
                    return method.Name == "UpdateFollowing" && parameters.Length == 1 &&
                        parameters[0].ParameterType == typeof(float);
                case ObservedNativeMovementTranspilerTarget.UpdateGoToVector:
                    return method.Name == "UpdateGoToVector" && parameters.Length == 0;
                case ObservedNativeMovementTranspilerTarget.OnCameToLastPoint:
                    return method.Name == "OnCameToLastPoint" && parameters.Length == 1 &&
                        parameters[0].ParameterType == typeof(bool);
                case ObservedNativeMovementTranspilerTarget.ChangeMovementState:
                    return method.Name == "ChangeMovementState" && parameters.Length == 3 &&
                        parameters[1].ParameterType == typeof(bool) && parameters[2].ParameterType == typeof(bool);
                case ObservedNativeMovementTranspilerTarget.OnComplete:
                case ObservedNativeMovementTranspilerTarget.OnPathFailed:
                    return method.Name == (target == ObservedNativeMovementTranspilerTarget.OnComplete
                        ? "OnComplete" : "OnPathFailed") && parameters.Length == 0;
                case ObservedNativeMovementTranspilerTarget.UpdatePathfinding:
                    return method.Name == "UpdatePathfinding" && parameters.Length == 1 &&
                        parameters[0].ParameterType == typeof(float);
                case ObservedNativeMovementTranspilerTarget.FixedUpdateComponent:
                    return method.Name == "FixedUpdateComponent" && parameters.Length == 1 &&
                        parameters[0].ParameterType == typeof(float);
                case ObservedNativeMovementTranspilerTarget.StopFollowByDelay:
                    return method.Name == "StopFollowByDelay" && parameters.Length == 1 &&
                        parameters[0].ParameterType == typeof(float);
                case ObservedNativeMovementTranspilerTarget.RestoreSpeedAfterWalking:
                    return method.Name == "RestoreSpeedAfterWalking" && parameters.Length == 0;
                default:
                    return false;
            }
        }

        internal static FieldInfo GetCapturedMovementField(Type closureType)
        {
            if (closureType == null || closureType.DeclaringType != typeof(MovementComponent) ||
                closureType.Name != "<>c__DisplayClass109_0")
                return null;
            FieldInfo field = closureType.GetField("<>4__this",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field?.FieldType == typeof(MovementComponent) ? field : null;
        }

        private static List<CallRule> RulesFor(ObservedNativeMovementTranspilerTarget target)
        {
            switch (target)
            {
                case ObservedNativeMovementTranspilerTarget.GoTo:
                    return new List<CallRule>
                    {
                        MovementCall("ChangeMovementState", 1,
                            ObservedNativeMovementContinuationSite.GoToChangeState)
                    };
                case ObservedNativeMovementTranspilerTarget.FollowTarget:
                    return new List<CallRule>
                    {
                        CallbackRule("TryInvoke", 1, typeof(GJCommons.VoidDelegate)),
                        MovementCall("ChangeMovementState", 2,
                            ObservedNativeMovementContinuationSite.FollowNearChangeState,
                            ObservedNativeMovementContinuationSite.FollowChangeState),
                        MovementCall("StopImmediate", 1,
                            ObservedNativeMovementContinuationSite.FollowNearStopImmediate)
                    };
                case ObservedNativeMovementTranspilerTarget.StopMovement:
                    return new List<CallRule>
                    {
                        MovementCall("ChangeMovementState", 1,
                            ObservedNativeMovementContinuationSite.StopMovementChangeState),
                        MovementCall("StopImmediate", 1,
                            ObservedNativeMovementContinuationSite.StopMovementStopImmediate)
                    };
                case ObservedNativeMovementTranspilerTarget.UpdateFollowing:
                    return new List<CallRule>
                    {
                        MovementCall("OnComplete", 1,
                            ObservedNativeMovementContinuationSite.UpdateFollowingComplete),
                        MovementCall("ChangeMovementState", 1,
                            ObservedNativeMovementContinuationSite.UpdateFollowingChangeState),
                        MovementCall("StopImmediate", 1,
                            ObservedNativeMovementContinuationSite.UpdateFollowingStopImmediate),
                        MovementCall("GoTo", 1,
                            ObservedNativeMovementContinuationSite.UpdateFollowingRefreshGoTo),
                        MovementCall("SetMovementDir", 2,
                            ObservedNativeMovementContinuationSite.UpdateFollowingSetMovementDirFirst,
                            ObservedNativeMovementContinuationSite.UpdateFollowingSetMovementDirSecond),
                        MovementCall("UpdatePathfinding", 1,
                            ObservedNativeMovementContinuationSite.UpdateFollowingPathfinding)
                    };
                case ObservedNativeMovementTranspilerTarget.UpdateGoToVector:
                    return new List<CallRule>
                    {
                        MovementCall("OnComplete", 1,
                            ObservedNativeMovementContinuationSite.UpdateGoToComplete),
                        MovementCall("ChangeMovementState", 1,
                            ObservedNativeMovementContinuationSite.UpdateGoToChangeState),
                        MovementCall("SetMovementDir", 1,
                            ObservedNativeMovementContinuationSite.UpdateGoToSetMovementDir)
                    };
                case ObservedNativeMovementTranspilerTarget.OnCameToLastPoint:
                    return new List<CallRule>
                    {
                        MovementCall("ChangeMovementState", 1,
                            ObservedNativeMovementContinuationSite.LastPointChangeState),
                        MovementCall("StopImmediate", 1,
                            ObservedNativeMovementContinuationSite.LastPointStopImmediate),
                        MovementCall("OnComplete", 1,
                            ObservedNativeMovementContinuationSite.LastPointComplete)
                    };
                case ObservedNativeMovementTranspilerTarget.ChangeMovementState:
                    return new List<CallRule>
                    {
                        MovementCall("SetMovementDir", 1,
                            ObservedNativeMovementContinuationSite.ChangeStateSetMovementDir),
                        MovementCall("UpdateMovement", 1,
                            ObservedNativeMovementContinuationSite.ChangeStateUpdateMovement)
                    };
                case ObservedNativeMovementTranspilerTarget.OnComplete:
                    return new List<CallRule>
                    {
                        InstanceRule(typeof(WorldGameObject), "OnCameToGDPoint", 1, typeof(GDPoint)),
                        CallbackRule("TryInvoke", 1, typeof(GJCommons.VoidDelegate)),
                        InstanceRule(typeof(WorldGameObject), "FireEvent", 1, typeof(string), typeof(float))
                    };
                case ObservedNativeMovementTranspilerTarget.OnPathFailed:
                    return new List<CallRule>
                    {
                        CallbackRule("TryInvoke", 1, typeof(GJCommons.VoidDelegate)),
                        MovementCall("ChangeMovementState", 1,
                            ObservedNativeMovementContinuationSite.OnPathFailedChangeState)
                    };
                case ObservedNativeMovementTranspilerTarget.UpdatePathfinding:
                    return new List<CallRule>
                    {
                        MovementCall("SetMovementDir", 2,
                            ObservedNativeMovementContinuationSite.UpdatePathfindingSetMovementDirFirst,
                            ObservedNativeMovementContinuationSite.UpdatePathfindingSetMovementDirSecond),
                        MovementCall("OnCameToLastPoint", 3,
                            ObservedNativeMovementContinuationSite.UpdatePathfindingLastPointFirst,
                            ObservedNativeMovementContinuationSite.UpdatePathfindingLastPointSecond,
                            ObservedNativeMovementContinuationSite.UpdatePathfindingLastPointThird)
                    };
                case ObservedNativeMovementTranspilerTarget.FixedUpdateComponent:
                    return new List<CallRule>
                    {
                        MovementCall("UpdatePathfinding", 1,
                            ObservedNativeMovementContinuationSite.FixedUpdatePathfinding),
                        MovementCall("UpdateMovement", 1,
                            ObservedNativeMovementContinuationSite.FixedUpdateUpdateMovement)
                    };
                case ObservedNativeMovementTranspilerTarget.StopFollowByDelay:
                    return new List<CallRule>
                    {
                        MovementCall("UpdateMovement", 1,
                            ObservedNativeMovementContinuationSite.StopFollowByDelayUpdateMovement)
                    };
                case ObservedNativeMovementTranspilerTarget.GoToCompletionCallback:
                    return new List<CallRule>
                    {
                        InstanceRule(typeof(GJCommons.VoidDelegate), "Invoke", 1),
                        MovementCall("RestoreSpeedAfterWalking", 1,
                            ObservedNativeMovementContinuationSite.GoToCompletionCallbackRestoreSpeed)
                    };
                case ObservedNativeMovementTranspilerTarget.RestoreSpeedAfterWalking:
                    return new List<CallRule>
                    {
                        MovementCall("SetSpeed", 1,
                            ObservedNativeMovementContinuationSite.RestoreSpeedSetSpeed)
                    };
                default:
                    throw new ArgumentOutOfRangeException(nameof(target));
            }
        }

        private static CallRule MovementCall(
            string method,
            int count,
            params ObservedNativeMovementContinuationSite[] sites) =>
            new CallRule(MovementAnchor(method), count, sites);

        private static MethodInfo MovementAnchor(string method)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type[] signature;
            switch (method)
            {
                case "GoTo":
                    signature = new[]
                    {
                        typeof(UnityEngine.Vector2), typeof(bool), typeof(GJCommons.VoidDelegate),
                        typeof(GJCommons.VoidDelegate), typeof(bool), typeof(MovementComponent.GoToMethod),
                        typeof(string), typeof(uint?), typeof(bool), typeof(GDPoint)
                    };
                    break;
                case "ChangeMovementState":
                    signature = new[] { typeof(MovementComponent.MovementState), typeof(bool), typeof(bool) };
                    break;
                case "SetMovementDir":
                    signature = new[] { typeof(UnityEngine.Vector2) };
                    break;
                case "UpdateMovement":
                    signature = new[] { typeof(UnityEngine.Vector2), typeof(float) };
                    break;
                case "UpdatePathfinding":
                    signature = new[] { typeof(float) };
                    break;
                case "OnCameToLastPoint":
                    signature = new[] { typeof(bool) };
                    break;
                case "SetSpeed":
                    signature = new[] { typeof(float) };
                    break;
                case "StopMovement":
                case "StopImmediate":
                case "OnComplete":
                case "OnPathFailed":
                case "RestoreSpeedAfterWalking":
                    signature = Type.EmptyTypes;
                    break;
                default:
                    throw new InvalidOperationException("No exact native movement callsite signature is defined: " + method);
            }

            MethodInfo anchor = typeof(MovementComponent).GetMethod(method, flags, null, signature, null);
            if (anchor == null || anchor.IsStatic || anchor.ReturnType != typeof(void))
                throw new InvalidOperationException("The exact native movement callsite is unavailable: " + method);
            return anchor;
        }

        private static CallRule CallbackRule(string method, int count, params Type[] signature)
        {
            Type callbackType = typeof(ExtentionTools);
            MethodInfo anchor = callbackType.GetMethod(method,
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, signature, null);
            if (anchor == null || !anchor.IsStatic || anchor.ReturnType != typeof(void))
                throw new InvalidOperationException("The exact native callback callsite is unavailable: " + method);
            return new CallRule(anchor, count);
        }

        private static CallRule InstanceRule(Type declaringType, string method, int count,
            params Type[] signature)
        {
            MethodInfo anchor = declaringType.GetMethod(method,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, signature ?? Type.EmptyTypes, null);
            if (anchor == null || anchor.IsStatic || anchor.ReturnType != typeof(void))
                throw new InvalidOperationException("The exact native instance callsite is unavailable: " + method);
            return new CallRule(anchor, count);
        }
    }

    internal static class ObservedNativeMovementMethodBaseExtensions
    {
        internal static Type ReturnType(this MethodBase method) =>
            method is MethodInfo info ? info.ReturnType : typeof(void);
    }
}
