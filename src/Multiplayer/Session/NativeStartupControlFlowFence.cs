using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Verifies stack depth and protected-region control flow before inserting
    /// startup continuation fences. Catch/filter entry stacks, leave edges,
    /// and cleanup regions are represented explicitly. Unsupported metadata is
    /// refused before the caller's instruction list is changed.
    /// </summary>
    internal static class NativeStartupControlFlowFence
    {
        private sealed class RegionPart
        {
            internal int RegionId;
            internal int Part;
            internal ExceptionBlockType Kind;
            internal Type CatchType;
        }

        private sealed class RegionBuilder
        {
            internal int Id;
            internal int Part;
            internal ExceptionBlockType Kind;
            internal Type CatchType;
        }

        private sealed class HandlerEntry
        {
            internal int Index;
            internal ExceptionBlockType Kind;
            internal Type CatchType;
        }

        private sealed class Analysis
        {
            internal int[] BeforeDepth;
            internal int[] AfterDepth;
            internal RegionPart[][] Regions;
            internal RegionPart[][] RegionsAfter;
            internal List<HandlerEntry> Handlers;
        }

        internal static bool TryInject(IList<CodeInstruction> original,
            ILGenerator generator, MethodBase method, MethodInfo continueMethod,
            Func<MethodInfo, bool> isFenceCall,
            Func<MethodInfo, bool> mayPreserveResult,
            bool requireFence, out IList<CodeInstruction> rewritten)
        {
            rewritten = original;
            if (original == null || generator == null || method == null ||
                continueMethod == null || isFenceCall == null ||
                !TryAnalyze(original, method, out Analysis analysis))
                return false;

            var insertionPoints = new List<int>();
            for (int i = 0; i < original.Count; i++)
            {
                CodeInstruction instruction = original[i];
                if ((instruction.opcode != OpCodes.Call &&
                     instruction.opcode != OpCodes.Callvirt) ||
                    !(instruction.operand is MethodInfo called) ||
                    !isFenceCall(called))
                    continue;

                if (IsCleanupRegion(analysis.Regions[i]))
                {
                    if (!IsRetainedListEnumeratorDispose(original, i, called))
                        return false;
                    continue;
                }

                bool returnsValue = called.ReturnType != typeof(void);
                if (returnsValue && (mayPreserveResult == null ||
                    !mayPreserveResult(called) || called.ReturnType.IsByRef ||
                    called.ReturnType.IsPointer))
                    return false;
                if (!CanSpillCallArguments(original, analysis, i, called,
                        out _, out _))
                    return false;
                if (instruction.blocks.Any(block =>
                        block.blockType == ExceptionBlockType.EndExceptionBlock))
                    return false;
                insertionPoints.Add(i);
            }

            if (insertionPoints.Count == 0) return !requireFence;
            int finalRet = original.ToList().FindLastIndex(instruction =>
                instruction.opcode == OpCodes.Ret);
            if (finalRet < 0 || !IsOutsideProtectedRegion(
                    analysis.Regions[finalRet]))
                return false;

            Type returnType = method is MethodInfo returnMethod
                ? returnMethod.ReturnType : typeof(void);
            bool returnsVoid = returnType == typeof(void);
            if (returnType.IsByRef || returnType.IsPointer ||
                returnType.ContainsGenericParameters)
                return false;

            // A local records only whether an exact fenced call is currently
            // executing. If that call throws into a native catch, the injected
            // catch-entry check rethrows the same exception while stale; it
            // never converts the callback fault into an ordinary caught error.
            LocalBuilder callbackInFlight = generator.DeclareLocal(typeof(bool));
            Label exitLabel = generator.DefineLabel();
            LocalBuilder defaultValue = returnsVoid ? null :
                generator.DeclareLocal(returnType);
            var handlersByIndex = analysis.Handlers
                .Where(handler => handler.Kind == ExceptionBlockType.BeginCatchBlock)
                .GroupBy(handler => handler.Index)
                .ToDictionary(group => group.Key, group => group.ToList());
            var callsByIndex = insertionPoints.ToDictionary(index => index,
                index => (MethodInfo)original[index].operand);

            var result = original.Select(instruction =>
                new CodeInstruction(instruction)).ToList();
                var prefix = new List<CodeInstruction>
                {
                    new CodeInstruction(OpCodes.Ldc_I4_0),
                new CodeInstruction(OpCodes.Stloc, callbackInFlight.LocalIndex)
            };
            if (result.Count != 0)
            {
                prefix[0].labels.AddRange(result[0].labels);
                result[0].labels.Clear();
                result.InsertRange(0, prefix);
                // Original instruction indices below are resolved through the
                // stable cloned-object map after prefix insertion.
            }

            var clonedByOriginalIndex = new CodeInstruction[original.Count];
            for (int i = 0; i < original.Count; i++)
                clonedByOriginalIndex[i] = result[i + prefix.Count];
            if (returnsVoid)
                clonedByOriginalIndex[finalRet].labels.Add(exitLabel);

            foreach (int handlerIndex in handlersByIndex.Keys.OrderByDescending(x => x))
            {
                CodeInstruction entry = clonedByOriginalIndex[handlerIndex];
                List<HandlerEntry> entries = handlersByIndex[handlerIndex];
                if (entries.Count != 1) return false;
                Type exceptionType = entries[0].CatchType ?? typeof(Exception);
                if (exceptionType.IsByRef || exceptionType.IsPointer ||
                    exceptionType.ContainsGenericParameters)
                    return false;
                LocalBuilder exceptionLocal = generator.DeclareLocal(exceptionType);
                Label originalHandler = generator.DefineLabel();
                var guard = new List<CodeInstruction>
                {
                    new CodeInstruction(OpCodes.Stloc, exceptionLocal.LocalIndex),
                    new CodeInstruction(OpCodes.Ldloc, callbackInFlight.LocalIndex),
                    new CodeInstruction(OpCodes.Brfalse, originalHandler),
                    new CodeInstruction(OpCodes.Call, continueMethod),
                    new CodeInstruction(OpCodes.Brtrue, originalHandler),
                    new CodeInstruction(OpCodes.Rethrow),
                    new CodeInstruction(OpCodes.Ldc_I4_0),
                    new CodeInstruction(OpCodes.Stloc, callbackInFlight.LocalIndex),
                    new CodeInstruction(OpCodes.Ldloc, exceptionLocal.LocalIndex)
                };
                // A stale boundary exception is rethrown from its original
                // catch, so native cleanup and caller exception behavior stay
                // intact. A current receipt follows the original catch body.
                guard[6].labels.Add(originalHandler);
                MoveEntryLabelsAndBlocks(entry, guard[0],
                    ExceptionBlockType.BeginCatchBlock);
                result.InsertRange(result.IndexOf(entry), guard);
            }

            foreach (int originalIndex in insertionPoints.OrderByDescending(x => x))
            {
                CodeInstruction call = clonedByOriginalIndex[originalIndex];
                int callPosition = result.IndexOf(call);
                if (callPosition < 0) return false;
                MethodInfo called = callsByIndex[originalIndex];
                if (!CanSpillCallArguments(original, analysis, originalIndex,
                        called, out List<Type> stackTypes,
                        out int retainedDepth))
                    return false;

                int prefixIndex = callPosition;
                while (prefixIndex > 0 && IsCallPrefix(result[prefixIndex - 1].opcode))
                    prefixIndex--;
                for (int i = prefixIndex; i <= callPosition; i++)
                    if (result[i].blocks.Any(block =>
                            block.blockType != ExceptionBlockType.BeginExceptionBlock &&
                            block.blockType != ExceptionBlockType.BeginCatchBlock &&
                            block.blockType != ExceptionBlockType.BeginFinallyBlock &&
                            block.blockType != ExceptionBlockType.BeginFaultBlock))
                        return false;

                var locals = new LocalBuilder[stackTypes.Count];
                for (int i = 0; i < stackTypes.Count; i++)
                    locals[i] = generator.DeclareLocal(stackTypes[i]);

                var beforeCall = new List<CodeInstruction>();
                for (int i = locals.Length - 1; i >= 0; i--)
                    beforeCall.Add(new CodeInstruction(OpCodes.Stloc, locals[i].LocalIndex));
                beforeCall.Add(new CodeInstruction(OpCodes.Ldc_I4_1));
                beforeCall.Add(new CodeInstruction(OpCodes.Stloc, callbackInFlight.LocalIndex));
                for (int i = 0; i < locals.Length; i++)
                    beforeCall.Add(new CodeInstruction(OpCodes.Ldloc, locals[i].LocalIndex));

                if (beforeCall.Count != 0)
                {
                    CodeInstruction first = beforeCall[0];
                    for (int i = prefixIndex; i <= callPosition; i++)
                    {
                        first.labels.AddRange(result[i].labels);
                        result[i].labels.Clear();
                    }
                    result.InsertRange(prefixIndex, beforeCall);
                    callPosition += beforeCall.Count;
                    call = result[callPosition];
                }

                MethodInfo actualCall = (MethodInfo)call.operand;
                LocalBuilder callResult = actualCall.ReturnType == typeof(void)
                    ? null : generator.DeclareLocal(actualCall.ReturnType);
                Label continueLabel = generator.DefineLabel();
                var afterCall = new List<CodeInstruction>();
                if (callResult != null)
                    afterCall.Add(new CodeInstruction(OpCodes.Stloc, callResult.LocalIndex));
                afterCall.Add(new CodeInstruction(OpCodes.Ldc_I4_0));
                afterCall.Add(new CodeInstruction(OpCodes.Stloc, callbackInFlight.LocalIndex));
                afterCall.Add(new CodeInstruction(OpCodes.Call, continueMethod));
                afterCall.Add(new CodeInstruction(OpCodes.Brtrue, continueLabel));
                for (int i = 0; i < retainedDepth; i++)
                    afterCall.Add(new CodeInstruction(OpCodes.Pop));
                afterCall.Add(new CodeInstruction(IsInsideProtectedRegion(
                    analysis.Regions[originalIndex]) ? OpCodes.Leave : OpCodes.Br,
                    exitLabel));
                var success = new CodeInstruction(OpCodes.Nop);
                success.labels.Add(continueLabel);
                afterCall.Add(success);
                if (callResult != null)
                    afterCall.Add(new CodeInstruction(OpCodes.Ldloc, callResult.LocalIndex));
                result.InsertRange(result.IndexOf(call) + 1, afterCall);
            }

            if (!returnsVoid)
            {
                var earlyReturn = new List<CodeInstruction>
                {
                    new CodeInstruction(OpCodes.Ldloca, defaultValue.LocalIndex),
                    new CodeInstruction(OpCodes.Initobj, returnType),
                    new CodeInstruction(OpCodes.Ldloc, defaultValue.LocalIndex),
                    new CodeInstruction(OpCodes.Ret)
                };
                earlyReturn[0].labels.Add(exitLabel);
                result.AddRange(earlyReturn);
            }

            rewritten = result;
            return true;
        }

        internal static bool TryAnalyzeStack(IList<CodeInstruction> code,
            MethodBase method, out int[] afterDepth)
        {
            afterDepth = null;
            if (!TryAnalyze(code, method, out Analysis analysis)) return false;
            afterDepth = analysis.AfterDepth;
            return true;
        }

        private static bool TryAnalyze(IList<CodeInstruction> code,
            MethodBase method, out Analysis analysis)
        {
            analysis = null;
            if (code == null || code.Count == 0 || method == null ||
                !TryReadRegions(code, method, out RegionPart[][] regions,
                    out RegionPart[][] regionsAfter, out List<HandlerEntry> handlers))
                return false;

            var labels = new Dictionary<Label, int>();
            for (int i = 0; i < code.Count; i++)
                foreach (Label label in code[i].labels)
                {
                    if (labels.ContainsKey(label)) return false;
                    labels.Add(label, i);
                }

            var before = Enumerable.Repeat(-1, code.Count).ToArray();
            var after = Enumerable.Repeat(-1, code.Count).ToArray();
            var pending = new Queue<int>();
            if (!QueueDepth(0, 0, before, pending)) return false;
            foreach (HandlerEntry handler in handlers)
            {
                int entryDepth = handler.Kind == ExceptionBlockType.BeginCatchBlock ? 1 : 0;
                if (!QueueDepth(handler.Index, entryDepth, before, pending)) return false;
            }

            while (pending.Count > 0)
            {
                int index = pending.Dequeue();
                CodeInstruction instruction = code[index];
                if (!TryStackEffect(instruction, method, out int pop, out int push,
                        out bool terminal, out bool clearsStack) ||
                    before[index] < pop)
                    return false;
                int depth = clearsStack ? 0 : before[index] - pop + push;
                after[index] = depth;

                if (instruction.opcode == OpCodes.Ret &&
                    (depth != 0 || !IsOutsideProtectedRegion(regions[index])))
                    return false;
                if (instruction.opcode == OpCodes.Rethrow &&
                    (!IsCatchRegion(regions[index]) || depth != 0))
                    return false;
                if ((instruction.opcode == OpCodes.Endfinally) &&
                    (!IsCleanupRegion(regions[index]) || depth != 0))
                    return false;
                if (instruction.opcode == OpCodes.Endfilter) return false;
                if (terminal) continue;

                if (instruction.opcode == OpCodes.Leave ||
                    instruction.opcode == OpCodes.Leave_S)
                {
                    if (depth != 0 || !(instruction.operand is Label leaveTarget) ||
                        !labels.TryGetValue(leaveTarget, out int leaveIndex) ||
                        !IsStrictPrefix(regions[leaveIndex], regions[index]) ||
                        !QueueDepth(leaveIndex, 0, before, pending))
                        return false;
                    continue;
                }

                bool hasBranchTarget = instruction.opcode.FlowControl ==
                    FlowControl.Branch || instruction.opcode.FlowControl ==
                    FlowControl.Cond_Branch;
                if (hasBranchTarget)
                {
                    if (instruction.operand is Label target)
                    {
                        if (!QueueBranchTarget(index, target, depth, labels, regions,
                                before, pending)) return false;
                    }
                    else if (instruction.operand is Label[] targets)
                    {
                        foreach (Label targetLabel in targets)
                            if (!QueueBranchTarget(index, targetLabel, depth, labels,
                                    regions, before, pending)) return false;
                    }
                    else return false;
                }

                bool hasFallthrough = instruction.opcode.FlowControl != FlowControl.Branch;
                if (hasFallthrough)
                {
                    if (index + 1 >= code.Count ||
                        !CanFallThrough(regions[index], regionsAfter[index],
                            regions[index + 1]) ||
                        !QueueDepth(index + 1, depth, before, pending))
                        return false;
                }

                if (code[index].blocks.Any(block =>
                        block.blockType == ExceptionBlockType.BeginExceptionBlock) &&
                    before[index] != 0)
                    return false;
            }

            if (after.Select((depth, index) => new { depth, index })
                    .Where(item => item.depth >= 0 &&
                        code[item.index].opcode == OpCodes.Ret)
                    .Any(item => item.depth != 0))
                return false;
            analysis = new Analysis
            {
                BeforeDepth = before,
                AfterDepth = after,
                Regions = regions,
                RegionsAfter = regionsAfter,
                Handlers = handlers
            };
            return true;
        }

        private static bool TryReadRegions(IList<CodeInstruction> code,
            MethodBase method, out RegionPart[][] regions,
            out RegionPart[][] regionsAfter, out List<HandlerEntry> handlers)
        {
            regions = null;
            regionsAfter = null;
            handlers = new List<HandlerEntry>();
            MethodBody body = method.GetMethodBody();
            int metadataClauseCount = body?.ExceptionHandlingClauses.Count ?? 0;
            if (body == null && code.Any(instruction => instruction.blocks.Count != 0))
                return false;

            var stack = new List<RegionBuilder>();
            regions = new RegionPart[code.Count][];
            regionsAfter = new RegionPart[code.Count][];
            int nextId = 0;
            var markerCounts = new Dictionary<ExceptionBlockType, int>();
            for (int i = 0; i < code.Count; i++)
            {
                foreach (ExceptionBlock block in code[i].blocks)
                {
                    if (block.blockType == ExceptionBlockType.EndExceptionBlock)
                        continue;
                    if (block.blockType == ExceptionBlockType.BeginExceptFilterBlock)
                        return false;
                    if (block.blockType == ExceptionBlockType.BeginExceptionBlock)
                    {
                        stack.Add(new RegionBuilder
                        {
                            Id = nextId++,
                            Part = 0,
                            Kind = ExceptionBlockType.BeginExceptionBlock
                        });
                        continue;
                    }
                    if (block.blockType == ExceptionBlockType.BeginCatchBlock ||
                        block.blockType == ExceptionBlockType.BeginFinallyBlock ||
                        block.blockType == ExceptionBlockType.BeginFaultBlock)
                    {
                        if (stack.Count == 0) return false;
                        RegionBuilder region = stack[stack.Count - 1];
                        if (region.Part == 0) region.Part = 1;
                        else region.Part++;
                        region.Kind = block.blockType;
                        region.CatchType = block.catchType;
                        markerCounts.TryGetValue(block.blockType, out int count);
                        markerCounts[block.blockType] = count + 1;
                        if (block.blockType == ExceptionBlockType.BeginCatchBlock &&
                            (block.catchType == null || block.catchType.IsByRef ||
                             block.catchType.IsPointer ||
                             block.catchType.ContainsGenericParameters))
                            return false;
                        handlers.Add(new HandlerEntry
                        {
                            Index = i,
                            Kind = block.blockType,
                            CatchType = block.catchType
                        });
                        continue;
                    }
                    return false;
                }

                regions[i] = stack.Select(region => new RegionPart
                {
                    RegionId = region.Id,
                    Part = region.Part,
                    Kind = region.Kind,
                    CatchType = region.CatchType
                }).ToArray();

                int ends = code[i].blocks.Count(block =>
                    block.blockType == ExceptionBlockType.EndExceptionBlock);
                for (int end = 0; end < ends; end++)
                {
                    if (stack.Count == 0) return false;
                    stack.RemoveAt(stack.Count - 1);
                }
                regionsAfter[i] = stack.Select(region => new RegionPart
                {
                    RegionId = region.Id,
                    Part = region.Part,
                    Kind = region.Kind,
                    CatchType = region.CatchType
                }).ToArray();
            }
            if (stack.Count != 0) return false;

            int markerClauseCount = handlers.Count;
            if (metadataClauseCount != markerClauseCount) return false;
            if (metadataClauseCount == 0)
                return !code.Any(instruction => instruction.blocks.Any(block =>
                    block.blockType != ExceptionBlockType.EndExceptionBlock));

            var unmatchedHandlers = new List<HandlerEntry>(handlers);
            foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
            {
                ExceptionBlockType expected = clause.Flags == ExceptionHandlingClauseOptions.Clause
                    ? ExceptionBlockType.BeginCatchBlock
                    : clause.Flags == ExceptionHandlingClauseOptions.Finally
                        ? ExceptionBlockType.BeginFinallyBlock
                        : clause.Flags == ExceptionHandlingClauseOptions.Fault
                            ? ExceptionBlockType.BeginFaultBlock :
                                ExceptionBlockType.BeginExceptFilterBlock;
                if (expected == ExceptionBlockType.BeginExceptFilterBlock ||
                    !markerCounts.TryGetValue(expected, out int count) || count == 0)
                    return false;
                markerCounts[expected] = count - 1;
                HandlerEntry matched = unmatchedHandlers.FirstOrDefault(handler =>
                    handler.Kind == expected &&
                    (expected != ExceptionBlockType.BeginCatchBlock ||
                     handler.CatchType == clause.CatchType));
                if (matched == null) return false;
                unmatchedHandlers.Remove(matched);
            }
            return markerCounts.Values.All(count => count == 0);
        }

        private static bool QueueDepth(int target, int depth,
            int[] before, Queue<int> pending)
        {
            if (target < 0 || target >= before.Length || depth < 0) return false;
            if (before[target] == -1)
            {
                before[target] = depth;
                pending.Enqueue(target);
                return true;
            }
            return before[target] == depth;
        }

        private static bool QueueBranchTarget(int sourceIndex, Label label, int depth,
            Dictionary<Label, int> labels, RegionPart[][] regions,
            int[] before, Queue<int> pending)
        {
            if (!labels.TryGetValue(label, out int target) ||
                !SameRegion(regions[target], regions[sourceIndex]))
                return false;
            return QueueDepth(target, depth, before, pending);
        }

        private static bool CanFallThrough(RegionPart[] current,
            RegionPart[] after, RegionPart[] next)
        {
            if (SameRegion(current, next) || SameRegion(after, next)) return true;
            if (next.Length <= current.Length) return false;
            if (!IsPrefix(current, next)) return false;
            for (int i = current.Length; i < next.Length; i++)
                if (next[i].Part != 0) return false;
            return true;
        }

        private static bool SameRegion(RegionPart[] left, RegionPart[] right) =>
            left.Length == right.Length && IsPrefix(left, right);

        private static bool IsPrefix(RegionPart[] prefix, RegionPart[] value)
        {
            if (prefix.Length > value.Length) return false;
            for (int i = 0; i < prefix.Length; i++)
                if (prefix[i].RegionId != value[i].RegionId ||
                    prefix[i].Part != value[i].Part) return false;
            return true;
        }

        private static bool IsStrictPrefix(RegionPart[] prefix, RegionPart[] value) =>
            prefix.Length < value.Length && IsPrefix(prefix, value);

        private static bool IsOutsideProtectedRegion(RegionPart[] regions) =>
            regions.Length == 0;

        private static bool IsInsideProtectedRegion(RegionPart[] regions) =>
            regions.Length != 0;

        private static bool IsCatchRegion(RegionPart[] regions) =>
            regions.Any(region => region.Part > 0 &&
                region.Kind == ExceptionBlockType.BeginCatchBlock);

        private static bool IsCleanupRegion(RegionPart[] regions) =>
            regions.Any(region => region.Part > 0 &&
                (region.Kind == ExceptionBlockType.BeginFinallyBlock ||
                 region.Kind == ExceptionBlockType.BeginFaultBlock));

        private static bool CanSpillCallArguments(IList<CodeInstruction> code,
            Analysis analysis, int index, MethodInfo called,
            out List<Type> stackTypes, out int retainedDepth)
        {
            stackTypes = null;
            retainedDepth = -1;
            int prefixStart = index;
            while (prefixStart > 0 && IsCallPrefix(code[prefixStart - 1].opcode))
                prefixStart--;
            // The post-call receipt check must follow this call, so a tail.
            // call cannot be rewritten without breaking its immediate-ret
            // contract. Constrained dispatch remains supported for List<T>.
            retainedDepth = analysis.BeforeDepth[index] -
                StackArgumentCount(called);
            int expectedAfterDepth = retainedDepth +
                (called.ReturnType == typeof(void) ? 0 : 1);
            if (retainedDepth < 0 ||
                analysis.AfterDepth[index] != expectedAfterDepth ||
                prefixStart != index && code.Skip(prefixStart).Take(index - prefixStart)
                    .Any(instruction => instruction.opcode != OpCodes.Constrained))
                return false;

            var types = new List<Type>();
            ParameterInfo[] parameters = called.GetParameters();
            foreach (ParameterInfo parameter in parameters)
            {
                Type type = parameter.ParameterType;
                if (!IsSpillable(type)) return false;
                types.Add(type);
            }
            if (!called.IsStatic)
            {
                Type receiver = called.DeclaringType;
                CodeInstruction constrainedPrefix = prefixStart < index
                    ? code.Skip(prefixStart).Take(index - prefixStart)
                        .FirstOrDefault(instruction =>
                            instruction.opcode == OpCodes.Constrained)
                    : null;
                if (receiver == null || receiver.IsByRef || receiver.IsPointer ||
                    receiver.ContainsGenericParameters)
                    return false;
                if (constrainedPrefix != null)
                {
                    if (!(constrainedPrefix.operand is Type constrainedType) ||
                        constrainedType.IsByRef || constrainedType.IsPointer ||
                        constrainedType.ContainsGenericParameters)
                        return false;
                    receiver = constrainedType.MakeByRefType();
                }
                else if (receiver.IsValueType && !receiver.IsByRef)
                    receiver = receiver.MakeByRefType();
                if (!IsSpillable(receiver)) return false;
                types.Insert(0, receiver);
            }
            stackTypes = types;
            return true;
        }

        private static int StackArgumentCount(MethodInfo method) =>
            method.GetParameters().Length + (method.IsStatic ? 0 : 1);

        private const string RefLikeAttributeName =
            "System.Runtime.CompilerServices.IsByRefLikeAttribute";

        private static bool IsSpillable(Type type)
        {
            if (type == null || type == typeof(void) || type.IsPointer ||
                type.ContainsGenericParameters)
                return false;

            Type valueType = type.IsByRef ? type.GetElementType() : type;
            if (valueType == null || valueType == typeof(TypedReference))
                return false;
            if (!valueType.IsValueType) return true;

            // IsByRefLike was added after the product's net46 target. Inspect
            // its emitted metadata marker instead, and conservatively reject
            // value types whose attributes cannot be inspected. Unwrap T& so
            // a managed reference to a ref struct is refused as well.
            try
            {
                return !CustomAttributeData.GetCustomAttributes(valueType).Any(
                    attribute => string.Equals(attribute.AttributeType.FullName,
                        RefLikeAttributeName, StringComparison.Ordinal));
            }
            catch
            {
                return false;
            }
        }

        private static bool IsCallPrefix(OpCode opcode) =>
            opcode == OpCodes.Constrained || opcode == OpCodes.Tailcall ||
            opcode == OpCodes.Readonly || opcode == OpCodes.Volatile ||
            opcode == OpCodes.Unaligned;

        private static bool IsRetainedListEnumeratorDispose(
            IList<CodeInstruction> code, int index, MethodInfo method)
        {
            if (method.Name != "Dispose" || method.ReturnType != typeof(void) ||
                method.GetParameters().Length != 0)
                return false;
            Type enumeratorDefinition = typeof(List<>).GetNestedType("Enumerator");
            if (enumeratorDefinition == null) return false;
            Type declaring = method.DeclaringType;
            if (declaring != null && declaring.IsGenericType &&
                declaring.GetGenericTypeDefinition() == enumeratorDefinition)
                return true;
            if (declaring != typeof(IDisposable)) return false;
            int prefix = index - 1;
            while (prefix >= 0 && code[prefix].opcode == OpCodes.Tailcall) prefix--;
            return prefix >= 0 && code[prefix].opcode == OpCodes.Constrained &&
                code[prefix].operand is Type constrained && constrained.IsGenericType &&
                constrained.GetGenericTypeDefinition() == enumeratorDefinition;
        }

        private static void MoveEntryLabelsAndBlocks(CodeInstruction source,
            CodeInstruction destination, ExceptionBlockType expected)
        {
            destination.labels.AddRange(source.labels);
            source.labels.Clear();
            for (int i = source.blocks.Count - 1; i >= 0; i--)
            {
                if (source.blocks[i].blockType != expected) continue;
                destination.blocks.Add(source.blocks[i]);
                source.blocks.RemoveAt(i);
            }
        }

        private static bool TryStackEffect(CodeInstruction instruction,
            MethodBase owner, out int pop, out int push, out bool terminal,
            out bool clearsStack)
        {
            pop = 0;
            push = 0;
            terminal = false;
            clearsStack = false;
            OpCode opCode = instruction.opcode;

            if (opCode == OpCodes.Call || opCode == OpCodes.Callvirt ||
                opCode == OpCodes.Newobj)
            {
                if (!(instruction.operand is MethodBase called)) return false;
                pop = called.GetParameters().Length;
                if (opCode != OpCodes.Newobj &&
                    (!(called is MethodInfo methodInfo) || !methodInfo.IsStatic))
                    pop++;
                if (opCode == OpCodes.Newobj ||
                    called is MethodInfo result && result.ReturnType != typeof(void))
                    push = 1;
                return true;
            }
            if (opCode == OpCodes.Calli) return false;
            if (opCode == OpCodes.Ret)
            {
                pop = owner is MethodInfo method && method.ReturnType != typeof(void)
                    ? 1 : 0;
                terminal = true;
                return true;
            }
            if (opCode == OpCodes.Leave || opCode == OpCodes.Leave_S)
            {
                clearsStack = true;
                return true;
            }
            if (opCode == OpCodes.Throw)
            {
                pop = 1;
                terminal = true;
                return true;
            }
            if (opCode == OpCodes.Rethrow || opCode == OpCodes.Endfinally ||
                opCode == OpCodes.Endfilter || opCode == OpCodes.Jmp)
            {
                terminal = true;
                return opCode != OpCodes.Endfilter;
            }

            return TryPopCount(opCode.StackBehaviourPop, out pop) &&
                TryPushCount(opCode.StackBehaviourPush, out push);
        }

        private static bool TryPopCount(StackBehaviour behavior, out int count)
        {
            switch (behavior)
            {
                case StackBehaviour.Pop0: count = 0; return true;
                case StackBehaviour.Pop1:
                case StackBehaviour.Popi:
                case StackBehaviour.Popref: count = 1; return true;
                case StackBehaviour.Pop1_pop1:
                case StackBehaviour.Popi_pop1:
                case StackBehaviour.Popi_popi:
                case StackBehaviour.Popi_popi8:
                case StackBehaviour.Popi_popr4:
                case StackBehaviour.Popi_popr8:
                case StackBehaviour.Popref_pop1:
                case StackBehaviour.Popref_popi: count = 2; return true;
                case StackBehaviour.Popi_popi_popi:
                case StackBehaviour.Popref_popi_pop1:
                case StackBehaviour.Popref_popi_popi:
                case StackBehaviour.Popref_popi_popi8:
                case StackBehaviour.Popref_popi_popr4:
                case StackBehaviour.Popref_popi_popr8:
                case StackBehaviour.Popref_popi_popref: count = 3; return true;
                default: count = 0; return false;
            }
        }

        private static bool TryPushCount(StackBehaviour behavior, out int count)
        {
            switch (behavior)
            {
                case StackBehaviour.Push0: count = 0; return true;
                case StackBehaviour.Push1:
                case StackBehaviour.Pushi:
                case StackBehaviour.Pushi8:
                case StackBehaviour.Pushr4:
                case StackBehaviour.Pushr8:
                case StackBehaviour.Pushref: count = 1; return true;
                case StackBehaviour.Push1_push1: count = 2; return true;
                default: count = 0; return false;
            }
        }
    }
}
