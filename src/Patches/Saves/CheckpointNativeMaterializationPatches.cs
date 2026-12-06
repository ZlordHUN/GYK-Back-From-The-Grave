using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Preserves the game's own empty-slot predicate and RedrawSlots body. The
    /// transpiler changes only the result for an exact current indexed row; a
    /// stale or unsupported indexed row aborts before native cleanup or drawing.
    /// </summary>
    [HarmonyPatch(typeof(SaveSlotsMenuGUI), "RedrawSlots")]
    internal static class CheckpointNativeMaterializationRedrawPatch
    {
        private const BindingFlags Members = BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const int AdapterUnavailable = -1;
        private const int AdapterUnknown = 0;
        private const int AdapterReady = 1;

        [ThreadStatic]
        private static List<RedrawContext> activeContexts;

        private static int adapterState;
        private static int warnedUnsupported;

        private static readonly MethodInfo ClassifyMethod = typeof(
            CheckpointNativeMaterializationRedrawPatch).GetMethod(
                nameof(ClassifyNativeEmptyResult), Members);

        private static readonly MethodInfo ContinueMethod = typeof(
            CheckpointNativeMaterializationRedrawPatch).GetMethod(
                nameof(ContinueNativeRedraw), Members);

        private static readonly MethodInfo CleanupDeleteMethod = typeof(
            CheckpointNativeMaterializationRedrawPatch).GetMethod(
                nameof(DeleteNativeEmptySlot), Members);

        private static readonly MethodInfo CleanupRemoveMethod = typeof(
            CheckpointNativeMaterializationRedrawPatch).GetMethod(
                nameof(RemoveNativeCleanupCandidate), Members);

        private sealed class SlotSnapshot
        {
            internal SaveSlotData Slot;
            internal string Basename;
        }

        private sealed class RedrawContext
        {
            private readonly List<SlotSnapshot> slots = new List<SlotSnapshot>();
            private readonly Dictionary<SaveSlotData,
                CheckpointNativeMaterializationReadReceipt> receipts =
                    new Dictionary<SaveSlotData,
                        CheckpointNativeMaterializationReadReceipt>();
            private readonly HashSet<SaveSlotData> damagedSlots =
                new HashSet<SaveSlotData>();
            private readonly HashSet<SaveSlotData> cleanupCandidates =
                new HashSet<SaveSlotData>();
            private readonly List<SaveSlotData> cleanupCandidateOrder =
                new List<SaveSlotData>();
            private int nextCleanupCandidate;

            internal SaveSlotsMenuGUI Menu;
            internal List<SaveSlotData> Slots;
            internal string NativeFolder;
            internal bool Refused;

            internal void CaptureSlot(SaveSlotData slot) => slots.Add(new SlotSnapshot
            {
                Slot = slot,
                Basename = slot?.filename_no_extension
            });

            internal bool TryGetCapturedBasename(SaveSlotData slot,
                out string basename)
            {
                for (int index = 0; index < slots.Count; index++)
                {
                    if (!ReferenceEquals(slots[index].Slot, slot)) continue;
                    basename = slots[index].Basename;
                    return true;
                }
                basename = null;
                return false;
            }

            internal void MarkCleanupCandidate(SaveSlotData slot)
            {
                if (slot != null && cleanupCandidates.Add(slot))
                    cleanupCandidateOrder.Add(slot);
            }

            internal bool IsCleanupCandidate(SaveSlotData slot) =>
                slot != null && cleanupCandidates.Contains(slot);

            internal bool IsNextCleanupCandidate(List<SaveSlotData> slots,
                SaveSlotData slot)
            {
                if (!ReferenceEquals(Slots, slots) || Refused ||
                    !ReferenceEquals(CurrentContext, this) || slot == null ||
                    nextCleanupCandidate >= cleanupCandidateOrder.Count ||
                    !ReferenceEquals(cleanupCandidateOrder[nextCleanupCandidate], slot) ||
                    !IsCleanupCandidate(slot) ||
                    !TryGetCapturedBasename(slot, out string expectedBasename) ||
                    !string.Equals(slot.filename_no_extension, expectedBasename,
                        StringComparison.Ordinal) ||
                    !IsSafeLegacyBasename(expectedBasename)) return false;
                return true;
            }

            internal void CompleteCleanupCandidateRemoval(SaveSlotData slot)
            {
                if (nextCleanupCandidate >= cleanupCandidateOrder.Count ||
                    !ReferenceEquals(cleanupCandidateOrder[nextCleanupCandidate], slot))
                {
                    Refused = true;
                    return;
                }
                nextCleanupCandidate++;
            }

            internal void Add(SaveSlotData slot,
                CheckpointNativeMaterializationReadReceipt receipt) =>
                receipts.Add(slot, receipt);

            internal bool TryGet(SaveSlotData slot,
                out CheckpointNativeMaterializationReadReceipt receipt) =>
                receipts.TryGetValue(slot, out receipt);

            internal void AddDamaged(SaveSlotData slot) => damagedSlots.Add(slot);

            internal bool IsDamaged(SaveSlotData slot) => damagedSlots.Contains(slot);

            internal bool HasReceipts => receipts.Count != 0;

            internal bool IsCurrent()
            {
                if (Refused || Menu == null || Slots == null ||
                    !ReferenceEquals(CurrentContext, this)) return false;

                string firstFolder = CaptureNativeFolder();
                if (!SameCapturedFolder(NativeFolder, firstFolder)) return false;

                foreach (KeyValuePair<SaveSlotData,
                    CheckpointNativeMaterializationReadReceipt> pair in receipts)
                {
                    if (!CheckpointNativeMaterializationPatches.TryGetDiscoveredReceipt(
                            pair.Key, NativeFolder,
                            out CheckpointNativeMaterializationReadReceipt discovered) ||
                        !ReferenceEquals(discovered, pair.Value) ||
                        !pair.Value.IsCurrent()) return false;
                }

                foreach (SaveSlotData slot in damagedSlots)
                    if (!CheckpointNativeMaterializationPatches.IsDamagedSlot(
                            slot, NativeFolder)) return false;

                // Storage callbacks above can change the platform save location
                // or retire this nested redraw. Keep this final check callback-free.
                string finalFolder = CaptureNativeFolder();
                if (!SameCapturedFolder(NativeFolder, finalFolder) ||
                    !ReferenceEquals(CurrentContext, this) || Refused) return false;

                // Folder getters and receipt reads can call back into menu code.
                // Compare every original filename only after those callbacks so
                // a queued legacy object cannot become a reserved target unnoticed.
                for (int index = 0; index < slots.Count; index++)
                    if (slots[index].Slot != null && !string.Equals(
                            slots[index].Slot.filename_no_extension,
                            slots[index].Basename, StringComparison.Ordinal))
                        return false;

                foreach (KeyValuePair<SaveSlotData,
                    CheckpointNativeMaterializationReadReceipt> pair in receipts)
                    if (!CheckpointNativeMaterializationPatches.TryGetDiscoveredReceipt(
                            pair.Key, NativeFolder,
                            out CheckpointNativeMaterializationReadReceipt discovered) ||
                        !ReferenceEquals(discovered, pair.Value)) return false;

                return true;
            }

            internal bool ReceiptsAreCurrent()
            {
                if (Refused || !ReferenceEquals(CurrentContext, this)) return false;
                foreach (KeyValuePair<SaveSlotData,
                    CheckpointNativeMaterializationReadReceipt> pair in receipts)
                {
                    if (!CheckpointNativeMaterializationPatches.TryGetDiscoveredReceipt(
                            pair.Key, NativeFolder,
                            out CheckpointNativeMaterializationReadReceipt discovered) ||
                        !ReferenceEquals(discovered, pair.Value) ||
                        !pair.Value.IsCurrent()) return false;
                }
                return true;
            }

            internal bool IsPassiveCleanupTargetCurrent(SaveSlotData slot,
                string expectedBasename)
            {
                if (Refused || !ReferenceEquals(CurrentContext, this) ||
                    !IsCleanupCandidate(slot) ||
                    !TryGetCapturedBasename(slot, out string capturedBasename) ||
                    !string.Equals(capturedBasename, expectedBasename,
                        StringComparison.Ordinal) ||
                    !string.Equals(slot?.filename_no_extension, expectedBasename,
                        StringComparison.Ordinal) ||
                    CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        expectedBasename)) return false;

                for (int index = 0; index < slots.Count; index++)
                    if (slots[index].Slot != null && !string.Equals(
                            slots[index].Slot.filename_no_extension,
                            slots[index].Basename, StringComparison.Ordinal))
                        return false;

                foreach (KeyValuePair<SaveSlotData,
                    CheckpointNativeMaterializationReadReceipt> pair in receipts)
                    if (!CheckpointNativeMaterializationPatches.TryGetDiscoveredReceipt(
                            pair.Key, NativeFolder,
                            out CheckpointNativeMaterializationReadReceipt discovered) ||
                        !ReferenceEquals(discovered, pair.Value)) return false;

                return true;
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool RedrawSlots_Prefix(SaveSlotsMenuGUI __instance,
            List<SaveSlotData> slot_datas, ref RedrawContext __state)
        {
            // The lobby host start builds no rows: the menu is opened only to
            // hand its exact selected slot to LoadingGUI and is hidden at once.
            if (SaveSlotsMenuPatches.IsHostStartMenuWarmOpen(__instance)) return true;
            if (__instance == null || slot_datas == null) return false;

            if (adapterState != AdapterReady)
            {
                WarnUnsupported("The native empty-slot adapter is not validated.");
                return false;
            }

            string folder = CaptureNativeFolder();
            bool hasReservedSlot = slot_datas.Any(slot => slot != null &&
                CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                    slot.filename_no_extension));
            if (hasReservedSlot && string.IsNullOrEmpty(folder))
                return RefuseIndexedRedraw(
                    "The platform save folder could not be captured.");

            var context = new RedrawContext
            {
                Menu = __instance,
                Slots = slot_datas,
                NativeFolder = NormalizeNativeFolder(folder)
            };

            foreach (SaveSlotData slot in slot_datas) context.CaptureSlot(slot);

            foreach (SaveSlotData slot in slot_datas)
            {
                if (slot == null ||
                    !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        slot.filename_no_extension)) continue;

                if (CheckpointNativeMaterializationPatches.IsDamagedSlot(
                        slot, folder))
                {
                    context.AddDamaged(slot);
                    continue;
                }

                if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(
                        slot, folder,
                        out CheckpointNativeMaterializationReadReceipt receipt) ||
                    !slotMetadataMatches(slot, receipt))
                    return RefuseIndexedRedraw(
                        "An indexed slot lost its exact receipt before redraw.");

                context.Add(slot, receipt);
            }

            string currentFolder = CaptureNativeFolder();
            if (!SameCapturedFolder(context.NativeFolder,
                    NormalizeNativeFolder(currentFolder)))
                return RefuseIndexedRedraw(
                    "The platform save folder changed during indexed redraw capture.");

            foreach (SaveSlotData slot in slot_datas)
            {
                if (slot == null) continue;
                if (!context.TryGetCapturedBasename(slot,
                        out string capturedBasename) ||
                    !string.Equals(slot.filename_no_extension, capturedBasename,
                        StringComparison.Ordinal))
                    return RefuseIndexedRedraw(
                        "A native slot basename changed during redraw capture.");
            }

            foreach (SaveSlotData slot in slot_datas)
            {
                if (slot == null ||
                    !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        slot.filename_no_extension)) continue;
                if (context.IsDamaged(slot))
                {
                    if (!CheckpointNativeMaterializationPatches.IsDamagedSlot(
                            slot, folder))
                        return RefuseIndexedRedraw(
                            "A damaged indexed slot lost its exact discovery marker.");
                    continue;
                }
                if (!CheckpointNativeMaterializationPatches.TryGetDiscoveredReceipt(
                        slot, folder,
                        out CheckpointNativeMaterializationReadReceipt discovered) ||
                    !context.TryGet(slot,
                        out CheckpointNativeMaterializationReadReceipt captured) ||
                    !ReferenceEquals(discovered, captured))
                    return RefuseIndexedRedraw(
                        "An indexed slot receipt changed during redraw capture.");
            }

            activeContexts ??= new List<RedrawContext>();
            activeContexts.Add(context);
            __state = context;
            return true;
        }

        [HarmonyFinalizer]
        private static Exception RedrawSlots_Finalizer(Exception __exception,
            RedrawContext __state)
        {
            if (__state != null && activeContexts != null)
            {
                int index = activeContexts.LastIndexOf(__state);
                if (index >= 0) activeContexts.RemoveAt(index);
            }
            return __exception;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, ILGenerator generator,
            MethodBase __originalMethod)
        {
            List<CodeInstruction> original = Clone(instructions);
            if (original == null || generator == null ||
                !IsRedrawMethod(__originalMethod))
            {
                MarkAdapterUnavailable("unexpected RedrawSlots target");
                return original != null ? original :
                    (IEnumerable<CodeInstruction>)Array.Empty<CodeInstruction>();
            }

            try
            {
                if (!TryFindNativeEmptyPredicate(original, __originalMethod,
                        out int predicateIndex,
                        out CodeInstruction slotLoadInstruction) ||
                    !TryFindNativeCleanupFlow(original, __originalMethod,
                        predicateIndex, slotLoadInstruction,
                        out int removeIndex, out int deleteIndex))
                {
                    MarkAdapterUnavailable("native empty predicate shape changed");
                    return original;
                }

                original[removeIndex].opcode = OpCodes.Call;
                original[removeIndex].operand = CleanupRemoveMethod;
                original[deleteIndex].operand = CleanupDeleteMethod;

                var inserted = new List<CodeInstruction>(original.Count + 2);
                for (int index = 0; index < original.Count; index++)
                {
                    inserted.Add(original[index]);
                    if (index != predicateIndex) continue;
                    inserted.Add(new CodeInstruction(slotLoadInstruction.opcode,
                        slotLoadInstruction.operand));
                    inserted.Add(new CodeInstruction(OpCodes.Call, ClassifyMethod));
                }

                if (!NativeStartupControlFlowFence.TryInject(inserted, generator,
                        __originalMethod, ContinueMethod,
                        IsFenceCall,
                        called => called == ClassifyMethod ||
                            called == CleanupRemoveMethod
                                ? called.ReturnType == typeof(bool)
                                : called.ReturnType == typeof(void),
                        requireFence: true,
                        out IList<CodeInstruction> rewritten))
                {
                    MarkAdapterUnavailable(
                        "the native foreach protected-region exit was unsupported");
                    return original;
                }

                adapterState = AdapterReady;
                return rewritten;
            }
            catch (Exception ex)
            {
                MarkAdapterUnavailable("adapter validation failed: " + ex.Message);
                return original;
            }
        }

        private static bool ClassifyNativeEmptyResult(bool nativeEmpty,
            SaveSlotData slot)
        {
            RedrawContext context = CurrentContext;
            if (context == null || slot == null ||
                !context.TryGetCapturedBasename(slot, out string capturedBasename) ||
                !string.Equals(slot.filename_no_extension, capturedBasename,
                    StringComparison.Ordinal))
            {
                if (context != null) context.Refused = true;
                return false;
            }

            if (!CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                    slot.filename_no_extension))
            {
                if (nativeEmpty) context.MarkCleanupCandidate(slot);
                return nativeEmpty;
            }

            if (context.IsDamaged(slot) &&
                CheckpointNativeMaterializationPatches.IsDamagedSlot(
                    slot, context.NativeFolder))
            {
                // A damaged typed row must remain visible for diagnosis. Keep
                // it out of native empty-slot cleanup even when its synthetic
                // game_time is zero; this path never deletes either remainder.
                return false;
            }

            if (!context.TryGet(slot,
                    out CheckpointNativeMaterializationReadReceipt receipt) ||
                !slotMetadataMatches(slot, receipt) || !receipt.IsCurrent())
            {
                context.Refused = true;
                return false;
            }

            // Preserve the native result as the classification input. A valid
            // mapped row always stays in the native list; if EqualsTo returned
            // true, this suppresses only its ordinary empty-slot deletion.
            if (!nativeEmpty) return nativeEmpty;
            return false;
        }

        private static bool ContinueNativeRedraw()
        {
            RedrawContext context = CurrentContext;
            return context == null || context.IsCurrent();
        }

        private static bool TryFindNativeEmptyPredicate(
            IList<CodeInstruction> code, MethodBase method,
            out int predicateIndex, out CodeInstruction slotLoadInstruction)
        {
            predicateIndex = -1;
            slotLoadInstruction = null;
            if (code == null || method?.GetMethodBody() == null) return false;

            var matches = new List<int>();
            for (int index = 0; index < code.Count; index++)
            {
                if (!(code[index].operand is MethodInfo called) ||
                    !IsNativeEqualsTo(called)) continue;
                matches.Add(index);
            }
            if (matches.Count != 1) return false;

            int callIndex = matches[0];
            int epsilonIndex = PreviousMeaningful(code, callIndex - 1);
            int zeroIndex = PreviousMeaningful(code, epsilonIndex - 1);
            int timeFieldIndex = PreviousMeaningful(code, zeroIndex - 1);
            int slotLoadIndex = PreviousMeaningful(code, timeFieldIndex - 1);
            if (epsilonIndex < 0 || zeroIndex < 0 || timeFieldIndex < 0 ||
                slotLoadIndex < 0 || !LoadsFloat(code[epsilonIndex], 1E-05f) ||
                !LoadsFloat(code[zeroIndex], 0f) ||
                !LoadsGameTime(code[timeFieldIndex], out FieldInfo _) ||
                code[callIndex].opcode != OpCodes.Call ||
                !IsSaveSlotLocal(code[slotLoadIndex], method) ||
                code[slotLoadIndex].blocks.Count != 0 ||
                code[timeFieldIndex].blocks.Count != 0 ||
                code[callIndex].blocks.Any(block =>
                    block.blockType == ExceptionBlockType.EndExceptionBlock))
                return false;

            predicateIndex = callIndex;
            slotLoadInstruction = code[slotLoadIndex];
            return true;
        }

        private static bool IsNativeEqualsTo(MethodInfo method)
        {
            if (method == null || method.IsStatic == false ||
                method.ReturnType != typeof(bool) || method.Name != "EqualsTo" ||
                method.DeclaringType != typeof(ExtentionTools))
                return false;
            ParameterInfo[] parameters = method.GetParameters();
            return parameters.Length == 3 && parameters.All(parameter =>
                parameter.ParameterType == typeof(float));
        }

        private static bool IsFenceCall(MethodInfo method) =>
            method == ClassifyMethod || method == CleanupRemoveMethod ||
            method == CleanupDeleteMethod;

        private static bool RemoveNativeCleanupCandidate(
            List<SaveSlotData> slots, SaveSlotData slot)
        {
            RedrawContext context = CurrentContext;
            if (context == null || !context.IsCurrent() ||
                !context.IsNextCleanupCandidate(slots, slot))
            {
                if (context != null) context.Refused = true;
                return false;
            }

            bool removed = slots.Remove(slot);
            if (removed) context.CompleteCleanupCandidateRemoval(slot);
            else context.Refused = true;
            return removed;
        }

        private static void DeleteNativeEmptySlot(SaveSlotData slot,
            PlatformSpecific.OnCompleteDelegate onComplete)
        {
            // Preserve the native diagnostic callback order. It can reenter and
            // mutate either the current object or a later queued object, so no
            // delete target is selected until after all such callbacks finish.
            UnityEngine.Debug.Log("DeleteSlot, slot = " +
                ((slot != null) ? slot.ToString() : null));

            RedrawContext context = CurrentContext;
            if (context == null || !context.TryGetCapturedBasename(slot,
                    out string expectedBasename) ||
                !context.IsCleanupCandidate(slot) ||
                !IsSafeLegacyBasename(expectedBasename) ||
                !context.ReceiptsAreCurrent())
            {
                if (context != null) context.Refused = true;
                onComplete?.Invoke();
                return;
            }

            // This is the last callback-capable native-folder probe. The
            // callback-free checks after it pin the same slot object, basename,
            // receipt mapping and folder before resolving either file path.
            string currentFolder = NormalizeNativeFolder(CaptureNativeFolder());
            if (!SameCapturedFolder(context.NativeFolder, currentFolder) ||
                !context.IsPassiveCleanupTargetCurrent(slot, expectedBasename) ||
                !TryGetPinnedLegacyPaths(context.NativeFolder, expectedBasename,
                    out string dataPath, out string infoPath))
            {
                context.Refused = true;
                onComplete?.Invoke();
                return;
            }

            // The native helper concatenates the current folder and mutable
            // filename inside DeleteSlot. Delete the exact pinned legacy leaf
            // directly so no callback can redirect either path after the check.
            File.Delete(dataPath);
            File.Delete(infoPath);
            onComplete?.Invoke();
        }

        private static bool IsNativeDeleteSlot(MethodInfo method)
        {
            if (method == null || method.DeclaringType != typeof(PlatformSpecific) ||
                method.Name != "DeleteSlot" || method.IsStatic == false ||
                method.ReturnType != typeof(void)) return false;
            ParameterInfo[] parameters = method.GetParameters();
            return parameters.Length == 2 &&
                parameters[0].ParameterType == typeof(SaveSlotData) &&
                parameters[1].ParameterType == typeof(PlatformSpecific.OnCompleteDelegate);
        }

        private static bool TryValidateNativeRedrawEntry(
            IList<CodeInstruction> code, MethodBase method,
            int candidateConstructor, int candidateStore,
            out int redrawEntry, out int clearCall)
        {
            redrawEntry = NextMeaningful(code, 0);
            clearCall = NextMeaningful(code, redrawEntry + 1);
            int constructor = NextMeaningful(code, clearCall + 1);
            int store = NextMeaningful(code, constructor + 1);
            if (redrawEntry < 0 || clearCall < 0 || constructor < 0 || store < 0 ||
                !IsArgumentLoad(code[redrawEntry], 0) ||
                code[clearCall].opcode != OpCodes.Call ||
                !(code[clearCall].operand is MethodInfo clearMethod) ||
                clearMethod.Name != "Clear" || clearMethod.IsStatic ||
                clearMethod.ReturnType != typeof(void) ||
                clearMethod.GetParameters().Length != 0 ||
                clearMethod.DeclaringType != method.DeclaringType ||
                constructor != candidateConstructor || store != candidateStore ||
                code[constructor].opcode != OpCodes.Newobj ||
                !(code[constructor].operand is ConstructorInfo listConstructor) ||
                listConstructor.DeclaringType != typeof(List<SaveSlotData>) ||
                listConstructor.GetParameters().Length != 0)
                return false;
            return true;
        }

        private static bool TryValidateCleanupExit(IList<CodeInstruction> code,
            MethodBase method, int cleanupEnd, int exitInstruction,
            int sourceArgument, int storeInstruction)
        {
            if (exitInstruction != NextMeaningful(code, cleanupEnd + 1) ||
                sourceArgument != NextMeaningful(code, exitInstruction + 1) ||
                storeInstruction != NextMeaningful(code, sourceArgument + 1) ||
                !IsArgumentLoad(code[exitInstruction], 0) ||
                !IsArgumentLoad(code[sourceArgument], 1) ||
                code[storeInstruction].opcode != OpCodes.Stfld ||
                !(code[storeInstruction].operand is FieldInfo field) ||
                field.Name != "_slot_datas" ||
                field.DeclaringType != method.DeclaringType ||
                field.FieldType != typeof(List<SaveSlotData>) || field.IsStatic)
                return false;
            return true;
        }

        private static bool HasOnlyContractInstructions(IList<CodeInstruction> code,
            int start, int end, HashSet<int> contractInstructions)
        {
            if (start < 0 || end < start || end >= code.Count ||
                contractInstructions == null) return false;
            for (int index = start; index <= end; index++)
            {
                CodeInstruction instruction = code[index];
                if (contractInstructions.Contains(index)) continue;
                if (instruction.opcode == OpCodes.Nop &&
                    instruction.labels.Count == 0 && instruction.blocks.Count == 0)
                    continue;
                return false;
            }
            return contractInstructions.All(index => index >= start && index <= end);
        }

        private static bool HasNoUnexpectedExceptionEntries(
            IList<CodeInstruction> code, int start, int end,
            int firstLoopStart, int firstLoopEnd,
            int cleanupLoopStart, int cleanupLoopEnd)
        {
            if (firstLoopStart < start || firstLoopEnd < firstLoopStart ||
                cleanupLoopStart <= firstLoopEnd || cleanupLoopEnd < cleanupLoopStart ||
                cleanupLoopEnd > end) return false;
            for (int index = start; index <= end; index++)
            {
                if ((index >= firstLoopStart && index <= firstLoopEnd) ||
                    (index >= cleanupLoopStart && index <= cleanupLoopEnd))
                    continue; // Each foreach region was checked for exact EH shape.
                if (code[index].blocks.Count != 0) return false;
            }
            return true;
        }

        private static bool TryFindNativeCleanupFlow(IList<CodeInstruction> code,
            MethodBase method, int predicateIndex,
            CodeInstruction predicateSlotLoad, out int removeIndex,
            out int deleteIndex)
        {
            removeIndex = -1;
            deleteIndex = -1;
            if (code == null || method?.GetMethodBody() == null ||
                GetLoadedLocalIndex(predicateSlotLoad) < 0) return false;

            int predicateSlot = GetLoadedLocalIndex(predicateSlotLoad);
            int predicateBranch = NextMeaningful(code, predicateIndex + 1);
            if (predicateBranch < 0 ||
                (code[predicateBranch].opcode != OpCodes.Brfalse &&
                 code[predicateBranch].opcode != OpCodes.Brfalse_S) ||
                !(code[predicateBranch].operand is Label skipAddLabel)) return false;

            int listLoad = NextMeaningful(code, predicateBranch + 1);
            int addSlotLoad = NextMeaningful(code, listLoad + 1);
            int addCall = NextMeaningful(code, addSlotLoad + 1);
            if (!IsTypedLocalLoad(code, addSlotLoad, method,
                    typeof(SaveSlotData), out int addSlot) ||
                addSlot != predicateSlot || !IsListAdd(code, addCall) ||
                FindLabelIndex(code, skipAddLabel) !=
                    NextMeaningful(code, addCall + 1) ||
                !IsTypedLocalLoad(code, listLoad, method,
                    typeof(List<SaveSlotData>), out int candidatesListLocal))
                return false;

            var deleteCalls = new List<int>();
            var removeCalls = new List<int>();
            var addCalls = new List<int>();
            for (int index = 0; index < code.Count; index++)
            {
                if (!(code[index].operand is MethodInfo called) ||
                    (code[index].opcode != OpCodes.Call &&
                     code[index].opcode != OpCodes.Callvirt)) continue;
                if (IsNativeDeleteSlot(called)) deleteCalls.Add(index);
                if (IsListRemove(called)) removeCalls.Add(index);
                if (IsListAdd(code, index)) addCalls.Add(index);
            }
            if (deleteCalls.Count != 1 || removeCalls.Count != 1 ||
                addCalls.Count != 1 || addCalls[0] != addCall)
                return false;

            var candidateConstructors = new List<int>();
            for (int index = 0; index < code.Count; index++)
                if (code[index].opcode == OpCodes.Newobj &&
                    code[index].operand is ConstructorInfo constructor &&
                    constructor.DeclaringType == typeof(List<SaveSlotData>) &&
                    constructor.GetParameters().Length == 0)
                    candidateConstructors.Add(index);
            if (candidateConstructors.Count != 1) return false;
            int candidateStore = NextMeaningful(code,
                candidateConstructors[0] + 1);
            if (!IsTypedLocalStore(code, candidateStore, method,
                    typeof(List<SaveSlotData>), out int constructedListLocal) ||
                constructedListLocal != candidatesListLocal ||
                CountLocalStores(code, candidatesListLocal) != 1 ||
                CountLocalLoads(code, candidatesListLocal) != 2)
                return false;
            if (!TryValidateNativeRedrawEntry(code, method,
                    candidateConstructors[0], candidateStore,
                    out int redrawEntry, out int clearCall)) return false;

            int firstEnumerator = FindInputEnumeratorCall(code, predicateIndex);
            int candidatesEnumerator = FindEnumeratorForLocal(code, method,
                candidatesListLocal, deleteCalls[0]);
            if (firstEnumerator < 0 || candidatesEnumerator < 0 ||
                !IsArgumentLoad(code[PreviousMeaningful(code,
                    firstEnumerator - 1)], 1) ||
                !TryValidateCandidateCollectionLoop(code, method,
                    firstEnumerator, predicateIndex, predicateBranch, addCall,
                    candidatesEnumerator, predicateSlot,
                    out int firstEndFinally,
                    out HashSet<int> collectionInstructions))
                return false;
            int candidateListLoad = PreviousMeaningful(code,
                candidatesEnumerator - 1);
            if (NextMeaningful(code, firstEndFinally + 1) != candidateListLoad)
                return false;
            if (!TryValidateNativeCleanupLoop(code, method,
                    candidatesEnumerator, removeCalls[0], deleteCalls[0],
                    candidatesListLocal, out int cleanupEnd,
                    out HashSet<int> cleanupInstructions))
                return false;

            var corridorInstructions = new HashSet<int>(collectionInstructions);
            corridorInstructions.UnionWith(cleanupInstructions);
            int constructorIndex = candidateConstructors[0];
            int cleanupExit = NextMeaningful(code, cleanupEnd + 1);
            int exitArgument = NextMeaningful(code, cleanupExit + 1);
            int exitStore = NextMeaningful(code, exitArgument + 1);
            if (!TryValidateCleanupExit(code, method, cleanupEnd,
                    cleanupExit, exitArgument, exitStore)) return false;
            corridorInstructions.Add(constructorIndex);
            corridorInstructions.Add(candidateStore);
            corridorInstructions.Add(redrawEntry);
            corridorInstructions.Add(clearCall);
            corridorInstructions.Add(PreviousMeaningful(code,
                firstEnumerator - 1));
            corridorInstructions.Add(cleanupExit);
            corridorInstructions.Add(exitArgument);
            corridorInstructions.Add(exitStore);

            int corridorEnd = exitStore;
            var expectedBranchSources = new HashSet<int>(
                corridorInstructions.Where(index => index >= 0 &&
                    index < code.Count && IsControlTransfer(code[index])));
            var expectedBranchTargets = new HashSet<int>();
            foreach (int branchSource in expectedBranchSources)
                foreach (int target in BranchTargetIndices(code, branchSource))
                    expectedBranchTargets.Add(target);
            int firstEnumeratorStore = NextMeaningful(code, firstEnumerator + 1);
            int firstLoopStart = NextMeaningful(code, firstEnumeratorStore + 1);
            int cleanupEnumeratorStore = NextMeaningful(code,
                candidatesEnumerator + 1);
            int cleanupLoopStart = NextMeaningful(code,
                cleanupEnumeratorStore + 1);
            if (!HasOnlyContractInstructions(code, redrawEntry,
                    corridorEnd, corridorInstructions) ||
                !NoUnexpectedBranchEntry(code, redrawEntry, corridorEnd,
                    expectedBranchSources, expectedBranchTargets) ||
                !HasNoUnexpectedExceptionEntries(code, redrawEntry,
                    corridorEnd, firstLoopStart, firstEndFinally,
                    cleanupLoopStart, cleanupEnd))
                return false;

            if (!OnlyExpectedSaveSlotListCalls(code, firstEnumerator,
                    cleanupEnd, addCall, removeCalls[0], firstEnumerator,
                    candidatesEnumerator))
                return false;

            removeIndex = removeCalls[0];
            deleteIndex = deleteCalls[0];
            return true;
        }

        private static int FindInputEnumeratorCall(IList<CodeInstruction> code,
            int beforeIndex)
        {
            var matches = new List<int>();
            for (int index = 0; index < beforeIndex; index++)
                if (IsListEnumeratorCall(code, index) &&
                    IsArgumentLoad(code[PreviousMeaningful(code, index - 1)], 1))
                    matches.Add(index);
            return matches.Count == 1 ? matches[0] : -1;
        }

        private static int FindEnumeratorForLocal(IList<CodeInstruction> code,
            MethodBase method, int localIndex, int beforeIndex)
        {
            var matches = new List<int>();
            for (int index = 0; index < beforeIndex; index++)
                if (IsListEnumeratorCall(code, index) &&
                    IsTypedLocalLoad(code, PreviousMeaningful(code, index - 1),
                        method, typeof(List<SaveSlotData>), out int loaded) &&
                    loaded == localIndex) matches.Add(index);
            return matches.Count == 1 ? matches[0] : -1;
        }

        private static bool TryValidateCandidateCollectionLoop(
            IList<CodeInstruction> code, MethodBase method, int enumeratorCall,
            int predicateIndex, int predicateBranch, int addCall,
            int cleanupEnumerator, int predicateSlot,
            out int endFinally, out HashSet<int> contractInstructions)
        {
            endFinally = -1;
            contractInstructions = new HashSet<int>();
            int enumeratorStore = NextMeaningful(code, enumeratorCall + 1);
            int initialBranch = NextMeaningful(code, enumeratorStore + 1);
            if (!IsTypedLocalStore(code, enumeratorStore, method,
                    typeof(List<SaveSlotData>.Enumerator),
                    out int enumeratorLocal) ||
                !IsUnconditionalBranch(code[initialBranch]))
                return false;

            int currentCall = FindCurrentForEnumerator(code, enumeratorStore,
                predicateIndex, enumeratorLocal);
            if (currentCall < 0) return false;
            int currentAddress = PreviousMeaningful(code, currentCall - 1);
            int currentStore = NextMeaningful(code, currentCall + 1);
            if (!IsLocalAddress(code, currentAddress, enumeratorLocal) ||
                !IsTypedLocalStore(code, currentStore, method,
                    typeof(SaveSlotData), out int currentSlot) ||
                currentSlot != predicateSlot) return false;

            int moveNext = FindMoveNextForEnumerator(code, addCall + 1,
                cleanupEnumerator, enumeratorLocal);
            if (moveNext < 0) return false;
            int moveNextAddress = PreviousMeaningful(code, moveNext - 1);
            int loopBranch = NextMeaningful(code, moveNext + 1);
            int leaveIndex = NextMeaningful(code, loopBranch + 1);
            if (!IsLocalAddress(code, moveNextAddress, enumeratorLocal) ||
                !IsConditionalBranchTo(code, initialBranch, moveNextAddress,
                    OpCodes.Br, OpCodes.Br_S) ||
                !IsConditionalBranchTo(code, predicateBranch, moveNextAddress,
                    OpCodes.Brfalse, OpCodes.Brfalse_S) ||
                !IsConditionalBranchTo(code, loopBranch, currentAddress,
                    OpCodes.Brtrue, OpCodes.Brtrue_S) ||
                !IsLeaveBranch(code, leaveIndex)) return false;

            endFinally = FindEndFinally(code, leaveIndex + 1);
            if (endFinally < 0 || !IsLeaveTargetAfterFinally(code,
                    leaveIndex, endFinally) ||
                !HasExactForeachExceptionShape(code, initialBranch,
                    leaveIndex, endFinally, enumeratorLocal)) return false;

            var allowedCalls = new HashSet<int>
            {
                enumeratorCall, currentCall, predicateIndex, addCall, moveNext
            };
            if (!CallsInRangeAreExpected(code, enumeratorCall, endFinally,
                    allowedCalls))
                return false;
            if (!BranchesInRangeAreExpected(code, enumeratorCall, endFinally,
                    new HashSet<int> { initialBranch, predicateBranch,
                        loopBranch, leaveIndex }))
                return false;
            if (!NoUnexpectedBranchEntry(code, enumeratorCall, endFinally,
                    new HashSet<int> { initialBranch, predicateBranch,
                        loopBranch, leaveIndex },
                    new HashSet<int> { moveNextAddress, currentAddress,
                        BranchTargetIndex(code, leaveIndex) }))
                return false;

            bool validStores = CountStoresInRange(code, enumeratorCall, endFinally) == 2;
            if (!validStores) return false;

            int inputList = PreviousMeaningful(code, enumeratorCall - 1);
            int epsilon = PreviousMeaningful(code, predicateIndex - 1);
            int zero = PreviousMeaningful(code, epsilon - 1);
            int timeField = PreviousMeaningful(code, zero - 1);
            int predicateSlotLoad = PreviousMeaningful(code, timeField - 1);
            int listLoad = NextMeaningful(code, predicateBranch + 1);
            int addSlotLoad = NextMeaningful(code, listLoad + 1);
            int finallyStart = NextMeaningful(code, leaveIndex + 1);
            int constrained = NextMeaningful(code, finallyStart + 1);
            int dispose = NextMeaningful(code, constrained + 1);
            contractInstructions = new HashSet<int>
            {
                inputList, enumeratorCall, enumeratorStore, initialBranch,
                currentAddress, currentCall, currentStore,
                predicateSlotLoad, timeField, zero, epsilon, predicateIndex,
                predicateBranch, listLoad, addSlotLoad, addCall,
                moveNextAddress, moveNext, loopBranch, leaveIndex,
                finallyStart, constrained, dispose, endFinally
            };
            return validStores;
        }

        private static bool TryValidateNativeCleanupLoop(
            IList<CodeInstruction> code, MethodBase method, int enumeratorCall,
            int removeIndex, int deleteIndex, int candidatesListLocal,
            out int endFinally, out HashSet<int> contractInstructions)
        {
            endFinally = -1;
            contractInstructions = new HashSet<int>();
            int listLoad = PreviousMeaningful(code, enumeratorCall - 1);
            int enumeratorStore = NextMeaningful(code, enumeratorCall + 1);
            int initialBranch = NextMeaningful(code, enumeratorStore + 1);
            if (!IsTypedLocalLoad(code, listLoad, method,
                    typeof(List<SaveSlotData>), out int loadedList) ||
                loadedList != candidatesListLocal ||
                !IsTypedLocalStore(code, enumeratorStore, method,
                    typeof(List<SaveSlotData>.Enumerator),
                    out int enumeratorLocal) ||
                !IsUnconditionalBranch(code[initialBranch]))
                return false;

            int currentCall = FindCurrentForEnumerator(code, enumeratorStore,
                removeIndex, enumeratorLocal);
            if (currentCall < 0) return false;
            int currentAddress = PreviousMeaningful(code, currentCall - 1);
            int currentStore = NextMeaningful(code, currentCall + 1);
            if (!IsLocalAddress(code, currentAddress, enumeratorLocal) ||
                !IsTypedLocalStore(code, currentStore, method,
                    typeof(SaveSlotData), out int currentSlot))
                return false;

            int removeList = PreviousMeaningful(code, removeIndex - 2);
            int removeSlot = PreviousMeaningful(code, removeIndex - 1);
            int afterRemove = NextMeaningful(code, removeIndex + 1);
            if (!IsArgumentLoad(code[removeList], 1) ||
                !IsTypedLocalLoad(code, removeSlot, method,
                    typeof(SaveSlotData), out int removeSlotLocal) ||
                removeSlotLocal != currentSlot ||
                !IsListRemove(code[removeIndex].operand as MethodInfo) ||
                code[removeIndex].opcode != OpCodes.Callvirt ||
                code[deleteIndex].opcode != OpCodes.Call ||
                afterRemove < 0 || code[afterRemove].opcode != OpCodes.Pop)
                return false;

            int deleteSlot = NextMeaningful(code, afterRemove + 1);
            if (!IsTypedLocalLoad(code, deleteSlot, method,
                    typeof(SaveSlotData), out int deleteSlotLocal) ||
                deleteSlotLocal != currentSlot ||
                !TryMatchEmptyNativeCompletion(code, deleteSlot, deleteIndex,
                    out int completionStart, out int cacheBranch,
                    out FieldInfo cacheField, out int cacheStore,
                    out HashSet<int> completionInstructions))
                return false;

            int moveNext = FindMoveNextForEnumerator(code, deleteIndex + 1,
                code.Count, enumeratorLocal);
            if (moveNext < 0) return false;
            int moveNextAddress = PreviousMeaningful(code, moveNext - 1);
            int loopBranch = NextMeaningful(code, moveNext + 1);
            int leaveIndex = NextMeaningful(code, loopBranch + 1);
            if (!IsLocalAddress(code, moveNextAddress, enumeratorLocal) ||
                !IsConditionalBranchTo(code, initialBranch, moveNextAddress,
                    OpCodes.Br, OpCodes.Br_S) ||
                !IsConditionalBranchTo(code, loopBranch, currentAddress,
                    OpCodes.Brtrue, OpCodes.Brtrue_S) ||
                !IsLeaveBranch(code, leaveIndex)) return false;

            endFinally = FindEndFinally(code, leaveIndex + 1);
            if (endFinally < 0 || !IsLeaveTargetAfterFinally(code,
                    leaveIndex, endFinally) ||
                !HasExactForeachExceptionShape(code, initialBranch,
                    leaveIndex, endFinally, enumeratorLocal)) return false;

            var allowedCalls = new HashSet<int>
            {
                enumeratorCall, currentCall, removeIndex, deleteIndex, moveNext
            };
            var allowedBranches = new HashSet<int>
            {
                initialBranch, loopBranch, leaveIndex
            };
            var allowedTargets = new HashSet<int>
            {
                moveNextAddress, currentAddress, BranchTargetIndex(code, leaveIndex)
            };
            if (cacheBranch >= 0)
            {
                allowedBranches.Add(cacheBranch);
                allowedTargets.Add(deleteIndex);
            }

            if (!CallsInRangeAreExpected(code, enumeratorCall, endFinally,
                    allowedCalls) ||
                !BranchesInRangeAreExpected(code, enumeratorCall, endFinally,
                    allowedBranches) ||
                !NoUnexpectedBranchEntry(code, enumeratorCall, endFinally,
                    allowedBranches, allowedTargets) ||
                !ExactRemoveToDeleteSequence(code, currentStore,
                    removeList, removeSlot, removeIndex, afterRemove,
                    deleteSlot, completionStart, deleteIndex) ||
                CountLocalLoadsInRange(code, currentSlot, currentCall,
                    endFinally) != 2 ||
                CountStoresToLocalInRange(code, currentSlot, enumeratorCall,
                    endFinally) != 1 ||
                HasUnexpectedWritesInRange(code, enumeratorCall, endFinally,
                    cacheField, cacheStore, enumeratorStore, currentStore))
                return false;

            int finallyStart = NextMeaningful(code, leaveIndex + 1);
            int constrained = NextMeaningful(code, finallyStart + 1);
            int dispose = NextMeaningful(code, constrained + 1);
            contractInstructions = new HashSet<int>(completionInstructions)
            {
                listLoad, enumeratorCall, enumeratorStore, initialBranch,
                currentAddress, currentCall, currentStore, removeList,
                removeSlot, removeIndex, afterRemove, deleteSlot, deleteIndex,
                moveNextAddress, moveNext, loopBranch, leaveIndex,
                finallyStart, constrained, dispose, endFinally
            };

            return true;
        }

        private static bool ExactRemoveToDeleteSequence(
            IList<CodeInstruction> code, int currentStore, int removeList,
            int removeSlot, int removeCall, int afterRemove, int deleteSlot,
            int completionStart, int deleteCall)
        {
            int expected = NextMeaningful(code, currentStore + 1);
            if (expected != removeList ||
                NextMeaningful(code, removeList + 1) != removeSlot ||
                NextMeaningful(code, removeSlot + 1) != removeCall ||
                NextMeaningful(code, removeCall + 1) != afterRemove ||
                NextMeaningful(code, afterRemove + 1) != deleteSlot ||
                NextMeaningful(code, deleteSlot + 1) != completionStart ||
                completionStart >= deleteCall) return false;
            return true;
        }

        private static int FindCurrentForEnumerator(IList<CodeInstruction> code,
            int afterIndex, int beforeIndex, int enumeratorLocal)
        {
            var matches = new List<int>();
            for (int index = afterIndex + 1; index < beforeIndex; index++)
                if (code[index].operand is MethodInfo called &&
                    code[index].opcode == OpCodes.Call &&
                    IsListCurrent(called) &&
                    IsLocalAddress(code, PreviousMeaningful(code, index - 1),
                        enumeratorLocal)) matches.Add(index);
            return matches.Count == 1 ? matches[0] : -1;
        }

        private static int FindMoveNextForEnumerator(IList<CodeInstruction> code,
            int afterIndex, int beforeIndex, int enumeratorLocal)
        {
            for (int index = afterIndex; index < beforeIndex; index++)
                if (code[index].operand is MethodInfo called &&
                    code[index].opcode == OpCodes.Call &&
                    IsListMoveNext(called) &&
                    IsLocalAddress(code, PreviousMeaningful(code, index - 1),
                        enumeratorLocal)) return index;
            return -1;
        }

        private static bool TryMatchEmptyNativeCompletion(
            IList<CodeInstruction> code, int slotLoad, int deleteCall,
            out int completionStart, out int cacheBranch,
            out FieldInfo cacheField, out int cacheStoreIndex,
            out HashSet<int> contractInstructions)
        {
            completionStart = -1;
            cacheBranch = -1;
            cacheField = null;
            cacheStoreIndex = -1;
            contractInstructions = new HashSet<int>();
            if (!(code[deleteCall].operand is MethodInfo deleteMethod)) return false;
            Type delegateType = deleteMethod.GetParameters()[1].ParameterType;

            int first = NextMeaningful(code, slotLoad + 1);
            int second = NextMeaningful(code, first + 1);
            int third = NextMeaningful(code, second + 1);
            if (first < 0 || second < 0 || third < 0)
                return false;

            if (code[first].opcode == OpCodes.Ldnull &&
                code[second].opcode == OpCodes.Ldftn &&
                code[second].operand is MethodInfo directMethod &&
                code[third].opcode == OpCodes.Newobj &&
                code[third].operand is ConstructorInfo directConstructor &&
                NextMeaningful(code, third + 1) == deleteCall &&
                IsCompletionDelegateConstructor(directConstructor, delegateType) &&
                IsEmptyCompletionMethod(directMethod, delegateType,
                    requireStatic: true))
            {
                completionStart = first;
                contractInstructions.UnionWith(new[] { first, second, third });
                return true;
            }

            // Exact noncapturing cached delegate emitted for `delegate { }`.
            int cacheLoad = first;
            int duplicate = second;
            int branch = third;
            int pop = NextMeaningful(code, branch + 1);
            int targetLoad = NextMeaningful(code, pop + 1);
            int function = NextMeaningful(code, targetLoad + 1);
            int constructorIndex = NextMeaningful(code, function + 1);
            int duplicateForStore = NextMeaningful(code, constructorIndex + 1);
            int cacheStore = NextMeaningful(code, duplicateForStore + 1);
            if (cacheStore < 0 || code[cacheLoad].opcode != OpCodes.Ldsfld ||
                !(code[cacheLoad].operand is FieldInfo loadedCache) ||
                code[duplicate].opcode != OpCodes.Dup ||
                !IsConditionalBranchTo(code, branch, deleteCall,
                    OpCodes.Brtrue, OpCodes.Brtrue_S) ||
                code[pop].opcode != OpCodes.Pop ||
                code[targetLoad].opcode != OpCodes.Ldsfld ||
                !(code[targetLoad].operand is FieldInfo targetField) ||
                code[function].opcode != OpCodes.Ldftn ||
                !(code[function].operand is MethodInfo callback) ||
                code[constructorIndex].opcode != OpCodes.Newobj ||
                !(code[constructorIndex].operand is ConstructorInfo constructor) ||
                !IsCompletionDelegateConstructor(constructor, delegateType) ||
                code[duplicateForStore].opcode != OpCodes.Dup ||
                code[cacheStore].opcode != OpCodes.Stsfld ||
                !(code[cacheStore].operand is FieldInfo storedCache) ||
                loadedCache != storedCache || loadedCache.FieldType != delegateType ||
                !loadedCache.IsStatic ||
                loadedCache.DeclaringType != callback.DeclaringType ||
                targetField.DeclaringType != callback.DeclaringType ||
                targetField.FieldType != callback.DeclaringType ||
                !targetField.IsStatic ||
                !IsCompilerGeneratedType(callback.DeclaringType) ||
                !IsEmptyCompletionMethod(callback, delegateType,
                    requireStatic: false) ||
                !IsCompilerGeneratedType(loadedCache.DeclaringType) ||
                code[cacheStore].blocks.Count != 0 ||
                code[cacheStore].labels.Count != 0 ||
                NextMeaningful(code, cacheStore + 1) != deleteCall) return false;

            completionStart = cacheLoad;
            cacheBranch = branch;
            cacheField = loadedCache;
            cacheStoreIndex = cacheStore;
            contractInstructions.UnionWith(new[] { cacheLoad, duplicate,
                branch, pop, targetLoad, function, constructorIndex,
                duplicateForStore, cacheStore });
            return true;
        }

        private static bool IsCompletionDelegateConstructor(
            ConstructorInfo constructor, Type delegateType)
        {
            if (constructor == null || constructor.DeclaringType != delegateType)
                return false;
            ParameterInfo[] parameters = constructor.GetParameters();
            return parameters.Length == 2 && parameters[0].ParameterType == typeof(object) &&
                parameters[1].ParameterType == typeof(IntPtr);
        }

        private static bool IsEmptyCompletionMethod(MethodInfo method,
            Type delegateType, bool requireStatic)
        {
            if (method == null || method.ReturnType != typeof(void) ||
                method.GetParameters().Length != 0 || method.IsStatic != requireStatic ||
                method.ContainsGenericParameters || method.GetMethodBody() == null)
                return false;
            MethodBody body = method.GetMethodBody();
            if (body.ExceptionHandlingClauses.Count != 0 ||
                body.LocalVariables.Count != 0) return false;
            byte[] bytes = body.GetILAsByteArray();
            if (bytes == null) return false;
            int index = 0;
            while (index < bytes.Length && bytes[index] == 0x00) index++;
            return index == bytes.Length - 1 && bytes[index] == 0x2A;
        }

        private static bool IsCompilerGeneratedType(Type type) => type != null &&
            type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute),
                inherit: false);

        private static bool IsUnconditionalBranch(CodeInstruction instruction) =>
            instruction != null && (instruction.opcode == OpCodes.Br ||
                instruction.opcode == OpCodes.Br_S) &&
            instruction.operand is Label;

        private static bool IsLeaveBranch(IList<CodeInstruction> code, int index) =>
            index >= 0 && index < code.Count &&
            (code[index].opcode == OpCodes.Leave ||
             code[index].opcode == OpCodes.Leave_S) &&
            code[index].operand is Label;

        private static bool IsConditionalBranchTo(IList<CodeInstruction> code,
            int index, int targetIndex, params OpCode[] acceptedOpcodes) =>
            index >= 0 && index < code.Count &&
            acceptedOpcodes.Contains(code[index].opcode) &&
            BranchTargetIndex(code, index) == targetIndex;

        private static int BranchTargetIndex(IList<CodeInstruction> code, int index)
        {
            if (index < 0 || index >= code.Count ||
                !(code[index].operand is Label label)) return -1;
            return FindLabelIndex(code, label);
        }

        private static int FindEndFinally(IList<CodeInstruction> code,
            int startIndex)
        {
            for (int index = startIndex; index < code.Count; index++)
                if (code[index].opcode == OpCodes.Endfinally &&
                    code[index].blocks.Any(block =>
                        block.blockType == ExceptionBlockType.EndExceptionBlock))
                    return index;
            return -1;
        }

        private static bool IsLeaveTargetAfterFinally(IList<CodeInstruction> code,
            int leaveIndex, int endFinally)
        {
            int target = BranchTargetIndex(code, leaveIndex);
            int after = NextMeaningful(code, endFinally + 1);
            return target >= 0 && after >= 0 && target == after;
        }

        private static bool HasExactForeachExceptionShape(
            IList<CodeInstruction> code, int initialBranch, int leaveIndex,
            int endFinally, int enumeratorLocal)
        {
            int finallyStart = NextMeaningful(code, leaveIndex + 1);
            int constrained = NextMeaningful(code, finallyStart + 1);
            int dispose = NextMeaningful(code, constrained + 1);
            if (finallyStart < 0 || constrained < 0 || dispose < 0 ||
                !IsLocalAddress(code, finallyStart, enumeratorLocal) ||
                code[constrained].opcode != OpCodes.Constrained ||
                !Equals(code[constrained].operand,
                    typeof(List<SaveSlotData>.Enumerator)) ||
                !IsEnumeratorDisposeCall(code, dispose)) return false;
            int beginCount = 0;
            int finallyCount = 0;
            int endCount = 0;
            for (int index = initialBranch; index <= endFinally; index++)
                foreach (ExceptionBlock block in code[index].blocks)
                {
                    if (block.blockType == ExceptionBlockType.BeginExceptionBlock &&
                        index == initialBranch) beginCount++;
                    else if (block.blockType == ExceptionBlockType.BeginFinallyBlock &&
                        index == finallyStart) finallyCount++;
                    else if (block.blockType == ExceptionBlockType.EndExceptionBlock &&
                        index == endFinally) endCount++;
                    else return false;
                }
            return beginCount == 1 && finallyCount == 1 && endCount == 1;
        }

        private static bool CallsInRangeAreExpected(IList<CodeInstruction> code,
            int start, int end, HashSet<int> allowedCallIndices)
        {
            int disposeCount = 0;
            for (int index = start; index <= end; index++)
            {
                if (!(code[index].operand is MethodInfo called) ||
                    (code[index].opcode != OpCodes.Call &&
                     code[index].opcode != OpCodes.Callvirt)) continue;
                if (IsEnumeratorDisposeCall(code, index))
                {
                    disposeCount++;
                    continue;
                }
                if (!allowedCallIndices.Contains(index)) return false;
            }
            return disposeCount == 1;
        }

        private static bool IsEnumeratorDispose(MethodInfo method) => method != null &&
            method.Name == "Dispose" && method.ReturnType == typeof(void) &&
            method.GetParameters().Length == 0 &&
            method.DeclaringType == typeof(List<SaveSlotData>.Enumerator);

        private static bool IsEnumeratorDisposeCall(IList<CodeInstruction> code,
            int index)
        {
            if (index < 0 || index >= code.Count ||
                code[index].opcode != OpCodes.Callvirt ||
                !(code[index].operand is MethodInfo method) ||
                method.Name != "Dispose" || method.ReturnType != typeof(void) ||
                method.GetParameters().Length != 0) return false;
            int previous = PreviousMeaningful(code, index - 1);
            if (previous >= 0 && code[previous].opcode == OpCodes.Constrained &&
                Equals(code[previous].operand,
                    typeof(List<SaveSlotData>.Enumerator))) return true;
            return method.DeclaringType == typeof(List<SaveSlotData>.Enumerator);
        }

        private static bool BranchesInRangeAreExpected(IList<CodeInstruction> code,
            int start, int end, HashSet<int> allowedSources)
        {
            for (int index = start; index <= end; index++)
                if (IsControlTransfer(code[index]) &&
                    !allowedSources.Contains(index)) return false;
            return true;
        }

        private static bool IsControlTransfer(CodeInstruction instruction) =>
            instruction != null &&
                (instruction.operand is Label || instruction.operand is Label[]) &&
                (instruction.opcode.FlowControl == FlowControl.Branch ||
                instruction.opcode.FlowControl == FlowControl.Cond_Branch ||
                instruction.opcode == OpCodes.Switch);

        private static bool NoUnexpectedBranchEntry(IList<CodeInstruction> code,
            int start, int end, HashSet<int> allowedSources,
            HashSet<int> allowedTargets)
        {
            for (int index = 0; index < code.Count; index++)
            {
                if (!IsControlTransfer(code[index])) continue;
                foreach (int target in BranchTargetIndices(code, index))
                {
                    if (target < start || target > end) continue;
                    if (!allowedSources.Contains(index) ||
                        !allowedTargets.Contains(target)) return false;
                }
            }
            return true;
        }

        private static IEnumerable<int> BranchTargetIndices(
            IList<CodeInstruction> code, int index)
        {
            if (index < 0 || index >= code.Count) yield break;
            if (code[index].operand is Label label)
            {
                yield return FindLabelIndex(code, label);
                yield break;
            }
            if (code[index].operand is Label[] labels)
                foreach (Label target in labels) yield return FindLabelIndex(code, target);
        }

        private static int CountLocalLoads(IList<CodeInstruction> code,
            int localIndex)
        {
            int count = 0;
            foreach (CodeInstruction instruction in code)
                if (GetLoadedLocalIndex(instruction) == localIndex) count++;
            return count;
        }

        private static int CountLocalStores(IList<CodeInstruction> code,
            int localIndex)
        {
            int count = 0;
            foreach (CodeInstruction instruction in code)
                if (GetStoredLocalIndex(instruction) == localIndex) count++;
            return count;
        }

        private static int CountLocalLoadsInRange(IList<CodeInstruction> code,
            int localIndex, int start, int end)
        {
            int count = 0;
            for (int index = start; index <= end; index++)
                if (GetLoadedLocalIndex(code[index]) == localIndex) count++;
            return count;
        }

        private static int CountStoresToLocalInRange(IList<CodeInstruction> code,
            int localIndex, int start, int end)
        {
            int count = 0;
            for (int index = start; index <= end; index++)
                if (GetStoredLocalIndex(code[index]) == localIndex) count++;
            return count;
        }

        private static int CountStoresInRange(IList<CodeInstruction> code,
            int start, int end)
        {
            int count = 0;
            for (int index = start; index <= end; index++)
                if (code[index].opcode == OpCodes.Stloc ||
                    code[index].opcode == OpCodes.Stloc_S ||
                    code[index].opcode == OpCodes.Stloc_0 ||
                    code[index].opcode == OpCodes.Stloc_1 ||
                    code[index].opcode == OpCodes.Stloc_2 ||
                    code[index].opcode == OpCodes.Stloc_3) count++;
            return count;
        }

        private static bool OnlyExpectedSaveSlotListCalls(IList<CodeInstruction> code,
            int start, int end, int addIndex, int removeIndex,
            int inputEnumerator, int candidateEnumerator)
        {
            for (int index = start; index <= end; index++)
            {
                if (!(code[index].operand is MethodInfo called) ||
                    called.DeclaringType != typeof(List<SaveSlotData>)) continue;
                if (index == addIndex && IsListAdd(code, index)) continue;
                if (index == removeIndex && IsListRemove(called)) continue;
                if ((index == inputEnumerator || index == candidateEnumerator) &&
                    IsListEnumeratorCall(called)) continue;
                if (IsListCurrent(called) || IsListMoveNext(called) ||
                    IsEnumeratorDisposeCall(code, index)) continue;
                return false;
            }
            return true;
        }

        private static bool HasUnexpectedWritesInRange(IList<CodeInstruction> code,
            int start, int end, FieldInfo allowedStaticField,
            int allowedStaticStore, int enumeratorStore, int currentStore)
        {
            for (int index = start; index <= end; index++)
            {
                CodeInstruction instruction = code[index];
                if (instruction.opcode == OpCodes.Stloc ||
                    instruction.opcode == OpCodes.Stloc_S ||
                    instruction.opcode == OpCodes.Stloc_0 ||
                    instruction.opcode == OpCodes.Stloc_1 ||
                    instruction.opcode == OpCodes.Stloc_2 ||
                    instruction.opcode == OpCodes.Stloc_3)
                {
                    if (index != enumeratorStore && index != currentStore)
                        return true;
                    continue;
                }
                if (instruction.opcode == OpCodes.Stsfld)
                {
                    if (allowedStaticField == null ||
                        instruction.operand as FieldInfo != allowedStaticField ||
                        index != allowedStaticStore) return true;
                    continue;
                }
                if (instruction.opcode == OpCodes.Stfld ||
                    instruction.opcode == OpCodes.Stobj ||
                    instruction.opcode == OpCodes.Stelem ||
                    instruction.opcode == OpCodes.Stelem_Ref ||
                    instruction.opcode == OpCodes.Stind_Ref ||
                    instruction.opcode == OpCodes.Initobj) return true;
            }
            return false;
        }

        private static bool IsSaveSlotFieldLoad(IList<CodeInstruction> code,
            int index, out FieldInfo field)
        {
            field = null;
            if (index < 0 || index >= code.Count ||
                code[index].opcode != OpCodes.Ldfld ||
                !(code[index].operand is FieldInfo candidate) ||
                candidate.FieldType != typeof(SaveSlotData)) return false;
            field = candidate;
            return true;
        }

        private static bool IsFieldStore(IList<CodeInstruction> code,
            int index, FieldInfo expected)
        {
            return index >= 0 && index < code.Count &&
                code[index].opcode == OpCodes.Stfld &&
                code[index].operand is FieldInfo field && field == expected;
        }

        private static bool IsLocalLoad(IList<CodeInstruction> code,
            int index, MethodBase method, out int localIndex)
        {
            localIndex = -1;
            if (index < 0 || index >= code.Count) return false;
            localIndex = GetLoadedLocalIndex(code[index]);
            return localIndex >= 0 && IsLocalIndexPresent(method, localIndex);
        }

        private static bool IsLocalAddress(IList<CodeInstruction> code,
            int index, int expectedLocal)
        {
            if (index < 0 || index >= code.Count ||
                (code[index].opcode != OpCodes.Ldloca &&
                 code[index].opcode != OpCodes.Ldloca_S)) return false;
            return GetLocalOperandIndex(code[index]) == expectedLocal;
        }

        private static int GetStoredLocalIndex(CodeInstruction instruction)
        {
            if (instruction == null) return -1;
            if (instruction.opcode == OpCodes.Stloc_0) return 0;
            if (instruction.opcode == OpCodes.Stloc_1) return 1;
            if (instruction.opcode == OpCodes.Stloc_2) return 2;
            if (instruction.opcode == OpCodes.Stloc_3) return 3;
            if (instruction.opcode != OpCodes.Stloc &&
                instruction.opcode != OpCodes.Stloc_S) return -1;
            return GetLocalOperandIndex(instruction);
        }

        private static int GetLocalOperandIndex(CodeInstruction instruction)
        {
            if (instruction?.operand is LocalBuilder local) return local.LocalIndex;
            if (instruction?.operand is LocalVariableInfo variable) return variable.LocalIndex;
            if (instruction?.operand is byte byteIndex) return byteIndex;
            if (instruction?.operand is short shortIndex) return shortIndex;
            if (instruction?.operand is int intIndex) return intIndex;
            return -1;
        }

        private static bool IsLocalIndexType(MethodBase method, int localIndex,
            Type expectedType)
        {
            if (method?.GetMethodBody() == null || localIndex < 0) return false;
            LocalVariableInfo[] locals = method.GetMethodBody().LocalVariables
                .Where(item => item.LocalIndex == localIndex).ToArray();
            return locals.Length == 1 && locals[0].LocalType == expectedType;
        }

        private static bool IsLocalIndexPresent(MethodBase method, int localIndex)
        {
            if (method?.GetMethodBody() == null || localIndex < 0) return false;
            return method.GetMethodBody().LocalVariables.Any(
                item => item.LocalIndex == localIndex);
        }

        private static bool IsListCurrent(MethodInfo method) => method != null &&
            method.Name == "get_Current" && method.ReturnType == typeof(SaveSlotData) &&
            method.GetParameters().Length == 0 &&
            method.DeclaringType == typeof(List<SaveSlotData>.Enumerator);

        private static bool IsListMoveNext(MethodInfo method) => method != null &&
            method.Name == "MoveNext" && method.ReturnType == typeof(bool) &&
            method.GetParameters().Length == 0 &&
            method.DeclaringType == typeof(List<SaveSlotData>.Enumerator);

        private static bool IsTypedLocalLoad(IList<CodeInstruction> code,
            int index, MethodBase method, Type expectedType, out int localIndex)
        {
            localIndex = -1;
            if (index < 0 || index >= code.Count ||
                !IsSaveSlotLocal(code[index], method) && expectedType == typeof(SaveSlotData))
                return false;
            localIndex = GetLoadedLocalIndex(code[index]);
            int resolvedLocalIndex = localIndex;
            LocalVariableInfo[] locals = method.GetMethodBody().LocalVariables
                .Where(item => item.LocalIndex == resolvedLocalIndex).ToArray();
            return locals.Length == 1 && locals[0].LocalType == expectedType;
        }

        private static bool IsTypedLocalStore(IList<CodeInstruction> code,
            int index, MethodBase method, Type expectedType, out int localIndex)
        {
            localIndex = index < 0 || index >= code.Count ? -1 :
                GetStoredLocalIndex(code[index]);
            return localIndex >= 0 && IsLocalIndexType(method, localIndex,
                expectedType);
        }

        private static bool IsListAdd(IList<CodeInstruction> code, int index) =>
            index >= 0 && index < code.Count &&
            code[index].opcode == OpCodes.Callvirt &&
            code[index].operand is MethodInfo method &&
            method.Name == "Add" && method.ReturnType == typeof(void) &&
            method.DeclaringType == typeof(List<SaveSlotData>) &&
            method.GetParameters().Length == 1 &&
            method.GetParameters()[0].ParameterType == typeof(SaveSlotData);

        private static bool IsListRemove(MethodInfo method) => method != null &&
            method.Name == "Remove" && method.ReturnType == typeof(bool) &&
            method.DeclaringType == typeof(List<SaveSlotData>) &&
            method.GetParameters().Length == 1 &&
            method.GetParameters()[0].ParameterType == typeof(SaveSlotData);

        private static bool IsListEnumeratorCall(IList<CodeInstruction> code,
            int index) => index >= 0 && index < code.Count &&
            code[index].opcode == OpCodes.Callvirt &&
            code[index].operand is MethodInfo method && IsListEnumeratorCall(method);

        private static bool IsListEnumeratorCall(MethodInfo method)
        {
            Type enumeratorDefinition = typeof(List<>).GetNestedType("Enumerator");
            return method != null && method.Name == "GetEnumerator" &&
                method.DeclaringType == typeof(List<SaveSlotData>) &&
                method.ReturnType.IsGenericType && enumeratorDefinition != null &&
                method.ReturnType.GetGenericTypeDefinition() == enumeratorDefinition &&
                method.ReturnType.GetGenericArguments().Length == 1 &&
                method.ReturnType.GetGenericArguments()[0] == typeof(SaveSlotData);
        }

        private static bool IsArgumentLoad(CodeInstruction instruction, int argument)
        {
            if (instruction == null) return false;
            if (argument == 0 && instruction.opcode == OpCodes.Ldarg_0) return true;
            if (argument == 1 && instruction.opcode == OpCodes.Ldarg_1) return true;
            if (instruction.opcode != OpCodes.Ldarg && instruction.opcode != OpCodes.Ldarg_S)
                return false;
            return instruction.operand is ParameterInfo parameter &&
                parameter.Position == argument - 1 || instruction.operand is int index && index == argument;
        }

        private static int FindLabelIndex(IList<CodeInstruction> code, Label label)
        {
            for (int index = 0; index < code.Count; index++)
                if (code[index].labels.Contains(label)) return index;
            return -1;
        }

        private static int NextMeaningful(IList<CodeInstruction> code, int index)
        {
            while (index < code.Count && code[index].opcode == OpCodes.Nop) index++;
            return index < code.Count ? index : -1;
        }

        private static bool IsSafeLegacyBasename(string basename)
        {
            if (string.IsNullOrWhiteSpace(basename) || basename == "." ||
                basename == ".." || Path.IsPathRooted(basename) ||
                basename.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 ||
                basename.IndexOf('\0') >= 0 ||
                CheckpointNativeMaterializationStore.MustUseMaterializationIndex(basename))
                return false;
            return string.Equals(Path.GetFileName(basename), basename,
                StringComparison.Ordinal);
        }

        private static bool TryGetPinnedLegacyPaths(string folder, string basename,
            out string dataPath, out string infoPath)
        {
            dataPath = null;
            infoPath = null;
            if (string.IsNullOrWhiteSpace(folder) || !IsSafeLegacyBasename(basename))
                return false;
            try
            {
                string root = NormalizeNativeFolder(folder);
                if (root == null) return false;
                string data = Path.GetFullPath(Path.Combine(root, basename + ".dat"));
                string info = Path.GetFullPath(Path.Combine(root, basename + ".info"));
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!string.Equals(Path.GetDirectoryName(data), root, comparison) ||
                    !string.Equals(Path.GetDirectoryName(info), root, comparison))
                    return false;
                dataPath = data;
                infoPath = info;
                return true;
            }
            catch { return false; }
        }

        private static bool LoadsFloat(CodeInstruction instruction, float expected)
        {
            if (instruction == null) return false;
            if (instruction.opcode == OpCodes.Ldc_R4 &&
                instruction.operand is float value) return value == expected;
            if (expected == 0f && instruction.opcode == OpCodes.Ldc_I4_0) return true;
            return false;
        }

        private static bool LoadsGameTime(CodeInstruction instruction,
            out FieldInfo field)
        {
            field = instruction?.operand as FieldInfo;
            return instruction != null && instruction.opcode == OpCodes.Ldfld &&
                field != null && field.FieldType == typeof(float) &&
                field.Name == "game_time" &&
                field.DeclaringType == typeof(SaveSlotData);
        }

        private static bool IsSaveSlotLocal(CodeInstruction instruction,
            MethodBase method)
        {
            int index = GetLoadedLocalIndex(instruction);
            if (index < 0) return false;
            LocalVariableInfo[] locals = method.GetMethodBody().LocalVariables
                .Where(item => item.LocalIndex == index).ToArray();
            return locals.Length == 1 && locals[0].LocalType == typeof(SaveSlotData);
        }

        private static int GetLoadedLocalIndex(CodeInstruction instruction)
        {
            if (instruction == null) return -1;
            if (instruction.opcode == OpCodes.Ldloc_0) return 0;
            if (instruction.opcode == OpCodes.Ldloc_1) return 1;
            if (instruction.opcode == OpCodes.Ldloc_2) return 2;
            if (instruction.opcode == OpCodes.Ldloc_3) return 3;
            if (instruction.opcode != OpCodes.Ldloc &&
                instruction.opcode != OpCodes.Ldloc_S) return -1;
            if (instruction.operand is LocalBuilder local) return local.LocalIndex;
            if (instruction.operand is byte byteIndex) return byteIndex;
            if (instruction.operand is short shortIndex) return shortIndex;
            if (instruction.operand is int intIndex) return intIndex;
            return -1;
        }

        private static int PreviousMeaningful(IList<CodeInstruction> code,
            int index)
        {
            while (index >= 0 && code[index].opcode == OpCodes.Nop) index--;
            return index;
        }

        private static bool IsRedrawMethod(MethodBase method)
        {
            if (!(method is MethodInfo info) || info.Name != "RedrawSlots" ||
                info.DeclaringType != typeof(SaveSlotsMenuGUI) || info.IsStatic ||
                info.ReturnType != typeof(void) || info.IsPublic ||
                info.ContainsGenericParameters) return false;
            ParameterInfo[] parameters = info.GetParameters();
            return parameters.Length == 2 &&
                parameters[0].ParameterType == typeof(List<SaveSlotData>) &&
                parameters[1].ParameterType == typeof(bool);
        }

        private static List<CodeInstruction> Clone(
            IEnumerable<CodeInstruction> instructions)
        {
            if (instructions == null) return null;
            var cloned = new List<CodeInstruction>();
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction == null) return null;
                cloned.Add(new CodeInstruction(instruction));
            }
            return cloned;
        }

        private static bool slotMetadataMatches(SaveSlotData slot,
            CheckpointNativeMaterializationReadReceipt receipt) =>
            slot != null && receipt != null &&
            receipt.MatchesNativeMetadata(slot.stats, slot.real_time,
                slot.game_time, slot.version);

        private static RedrawContext CurrentContext =>
            activeContexts == null || activeContexts.Count == 0 ? null :
                activeContexts[activeContexts.Count - 1];

        private static string CaptureNativeFolder()
        {
            try { return PlatformSpecific.GetSaveFolder(); }
            catch { return null; }
        }

        private static string NormalizeNativeFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            try
            {
                string full = Path.GetFullPath(folder);
                string root = Path.GetPathRoot(full);
                if (string.Equals(full, root, StringComparison.Ordinal)) return full;
                return full.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
            }
            catch { return null; }
        }

        private static bool SameCapturedFolder(string expected, string actual)
        {
            if (expected == null || actual == null) return expected == null && actual == null;
            return SameFolder(expected, actual);
        }

        private static bool SameFolder(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;
            try
            {
                string normalizedLeft = NormalizeNativeFolder(left);
                string normalizedRight = NormalizeNativeFolder(right);
                if (normalizedLeft == null || normalizedRight == null) return false;
                StringComparison comparison = System.IO.Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(normalizedLeft, normalizedRight, comparison);
            }
            catch { return false; }
        }

        private static bool RefuseIndexedRedraw(string reason)
        {
            WarnUnsupported(reason);
            return false;
        }

        private static void MarkAdapterUnavailable(string reason)
        {
            adapterState = AdapterUnavailable;
            WarnUnsupported(reason);
        }

        private static void WarnUnsupported(string reason)
        {
            if (System.Threading.Interlocked.Exchange(ref warnedUnsupported, 1) == 0)
                CoopMod.Logger.LogWarning(
                    "[NativeCheckpoint] Indexed slot redraw refused: " + reason);
        }
    }
}
