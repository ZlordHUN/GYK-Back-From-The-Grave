using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Carries the typed startup receipt into GameAwakenerEngine.Update. The
    /// native prewarm list is mutable global engine state and runs after the
    /// timer callback has returned, so Update must bind to the exact
    /// ScanMap/PreWarm generation instead of borrowing the ambient startup
    /// thread frame.
    /// </summary>
    internal static class NativeStartupPrewarmOwnership
    {
        private sealed class PendingScan
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly object Receipt;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly object WorldRoot;
            internal readonly object Token = new object();
            internal GameAwakenerEngine Engine;
            internal IList Objects;
            internal readonly System.Collections.Generic.List<QueueEntry> Queue =
                new System.Collections.Generic.List<QueueEntry>();

            internal PendingScan(JoinerProfileManager owner, object receipt,
                MainGame game, GameSave save, object worldRoot)
            {
                Owner = owner;
                Receipt = receipt;
                Game = game;
                Save = save;
                WorldRoot = worldRoot;
            }
        }

        private struct QueueEntry
        {
            internal readonly object SimplifiedObject;
            internal readonly float X;
            internal readonly float Y;

            internal QueueEntry(object simplifiedObject, float x, float y)
            {
                SimplifiedObject = simplifiedObject;
                X = x;
                Y = y;
            }
        }

        private sealed class PrewarmScope
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly object Receipt;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly object WorldRoot;
            internal readonly GameAwakenerEngine Engine;
            internal readonly IList Objects;
            internal readonly object QueueGeneration;
            internal readonly int InitialCount;
            internal readonly QueueEntry[] Queue;

            internal PrewarmScope(PendingScan scan, int initialCount)
            {
                Owner = scan.Owner;
                Receipt = scan.Receipt;
                Game = scan.Game;
                Save = scan.Save;
                WorldRoot = scan.WorldRoot;
                Engine = scan.Engine;
                Objects = scan.Objects;
                QueueGeneration = scan.Token;
                InitialCount = initialCount;
                Queue = scan.Queue.ToArray();
            }

            internal bool IsCurrent(GameAwakenerEngine engine = null)
            {
                if (engine != null && !ReferenceEquals(engine, Engine)) return false;
                if (!Owner.IsTypedNativeStartupReceipt(Receipt) ||
                    !ReferenceEquals(MainGame.me, Game) ||
                    !ReferenceEquals(Game?.save, Save) ||
                    !ReferenceEquals(Game?.world_root, WorldRoot) ||
                    !ReferenceEquals(EngineInstanceField?.GetValue(null), Engine) ||
                    !ReferenceEquals(ObjectsField?.GetValue(Engine), Objects))
                    return false;

                if (PrewarmFinishedField == null ||
                    WasCountField == null || LeftCountField == null ||
                    IteratorField == null ||
                    (bool)PrewarmFinishedField.GetValue(null))
                    return false;
                int iterator = (int)IteratorField.GetValue(null);
                return Objects != null && Objects.Count == InitialCount &&
                    (int)WasCountField.GetValue(null) == InitialCount &&
                    iterator >= 0 && iterator <= InitialCount &&
                    (int)LeftCountField.GetValue(null) == InitialCount - iterator &&
                    HasExactQueueContents(Objects, Queue);
            }

            internal bool IsFinished()
            {
                return Owner.IsTypedNativeStartupReceipt(Receipt) &&
                    ReferenceEquals(MainGame.me, Game) &&
                    ReferenceEquals(Game?.save, Save) &&
                    ReferenceEquals(Game?.world_root, WorldRoot) &&
                    ReferenceEquals(EngineInstanceField?.GetValue(null), Engine) &&
                    ReferenceEquals(ObjectsField?.GetValue(Engine), Objects) &&
                    PrewarmFinishedField != null &&
                    (bool)PrewarmFinishedField.GetValue(null) &&
                    Objects != null && Objects.Count == 0 &&
                    (int)LeftCountField.GetValue(null) == 0 &&
                    (int)WasCountField.GetValue(null) == InitialCount &&
                    (int)IteratorField.GetValue(null) == InitialCount;
            }
        }

        private sealed class UpdateInvocation
        {
            internal readonly GameAwakenerEngine Engine;
            internal readonly PrewarmScope Scope;
            internal readonly UpdateInvocation Parent;

            internal UpdateInvocation(GameAwakenerEngine engine,
                PrewarmScope scope, UpdateInvocation parent)
            {
                Engine = engine;
                Scope = scope;
                Parent = parent;
            }
        }

        private const BindingFlags StaticFields =
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags InstancePrivate =
            BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo EngineInstanceField =
            typeof(GameAwakenerEngine).GetField("_me", StaticFields);
        private static readonly FieldInfo ObjectsField =
            typeof(GameAwakenerEngine).GetField("_objs", InstancePrivate);
        private static readonly FieldInfo IteratorField =
            typeof(GameAwakenerEngine).GetField("_prewarm_iterator", StaticFields);
        private static readonly FieldInfo LeftCountField =
            typeof(GameAwakenerEngine).GetField("left_objects_to_prewarm", StaticFields);
        private static readonly FieldInfo WasCountField =
            typeof(GameAwakenerEngine).GetField("was_objects_to_prewarm", StaticFields);
        private static readonly FieldInfo PrewarmFinishedField =
            typeof(GameAwakenerEngine).GetField("prewarm_finished", StaticFields);
        private static readonly Type QueueEntryType =
            typeof(GameAwakenerEngine).GetNestedType("ObjectData",
                BindingFlags.NonPublic);
        private static readonly FieldInfo QueueObjectField =
            QueueEntryType?.GetField("obj", BindingFlags.Instance | BindingFlags.Public);
        private static readonly FieldInfo QueueXField =
            QueueEntryType?.GetField("x", BindingFlags.Instance | BindingFlags.Public);
        private static readonly FieldInfo QueueYField =
            QueueEntryType?.GetField("y", BindingFlags.Instance | BindingFlags.Public);

        internal static bool HasRequiredNativeMetadata(out string reason)
        {
            reason = "";
            FieldInfo list = ObjectsField;
            Type entryType = QueueEntryType;
            bool valid = EngineInstanceField != null &&
                EngineInstanceField.IsStatic &&
                EngineInstanceField.FieldType == typeof(GameAwakenerEngine) &&
                list != null && !list.IsStatic && list.IsPrivate &&
                list.FieldType.IsGenericType &&
                list.FieldType.GetGenericTypeDefinition() == typeof(System.Collections.Generic.List<>) &&
                list.FieldType.GetGenericArguments()[0] == entryType &&
                entryType != null && entryType.IsValueType &&
                QueueObjectField != null && QueueObjectField.FieldType == typeof(SimplifiedObject) &&
                QueueXField != null && QueueXField.FieldType == typeof(float) &&
                QueueYField != null && QueueYField.FieldType == typeof(float) &&
                IsStaticField(IteratorField, typeof(int), privateOnly: true) &&
                IsStaticField(LeftCountField, typeof(int), privateOnly: false) &&
                IsStaticField(WasCountField, typeof(int), privateOnly: false) &&
                IsStaticField(PrewarmFinishedField, typeof(bool), privateOnly: false) &&
                typeof(GameAwakenerEngine).GetMethod("ScanMap", StaticFields,
                    null, Type.EmptyTypes, null)?.ReturnType == typeof(void) &&
                typeof(GameAwakenerEngine).GetMethod("PreWarm", StaticFields,
                    null, Type.EmptyTypes, null)?.ReturnType == typeof(void);
            if (valid) return true;
            reason = "The native prewarm queue fields or ScanMap/PreWarm signatures are unsupported.";
            return false;
        }

        private static bool IsStaticField(FieldInfo field, Type fieldType,
            bool privateOnly) => field != null && field.IsStatic &&
            (!privateOnly || field.IsPrivate) && field.FieldType == fieldType;

        [ThreadStatic]
        private static PendingScan pendingScan;
        [ThreadStatic]
        private static UpdateInvocation currentUpdate;
        private static PrewarmScope activeScope;
        private static GameAwakenerEngine blockedEngine;
        private static object blockedGeneration;

        internal static bool BeforeScanMap(out object opaqueState)
        {
            opaqueState = null;
            if (!NativeStartupRuntimeCoordinator.HasActiveFrame)
            {
                PrewarmScope activeOffline = Volatile.Read(ref activeScope);
                if (activeOffline != null &&
                    activeOffline.Owner.IsTypedNativeStartupReceipt(activeOffline.Receipt))
                    return false;
                if (activeOffline != null)
                    Interlocked.CompareExchange(ref activeScope, null, activeOffline);
                pendingScan = null;
                Volatile.Write(ref blockedEngine, null);
                Volatile.Write(ref blockedGeneration, null);
                return true;
            }
            if (!TryGetStartup(out JoinerProfileManager owner,
                    out object receipt, out _))
                return false;

            PrewarmScope active = Volatile.Read(ref activeScope);
            if (active != null && active.Owner.IsTypedNativeStartupReceipt(active.Receipt))
            {
                if (!ReferenceEquals(active.Owner, owner) ||
                    !ReferenceEquals(active.Receipt, receipt))
                {
                    owner.RetireNativeStartupReceipt(receipt);
                    return false;
                }
                Interlocked.CompareExchange(ref activeScope, null, active);
            }
            else if (active != null)
                Interlocked.CompareExchange(ref activeScope, null, active);
            Volatile.Write(ref blockedEngine, null);
            Volatile.Write(ref blockedGeneration, null);
            pendingScan = null;

            MainGame game = MainGame.me;
            GameSave save = game?.save;
            object root = game?.world_root;
            if (!owner.IsTypedNativeStartupReceipt(receipt) || game == null ||
                save == null || root == null)
            {
                owner.RetireNativeStartupReceipt(receipt);
                return false;
            }
            var scan = new PendingScan(owner, receipt, game, save, root);
            pendingScan = scan;
            opaqueState = scan;
            return true;
        }

        internal static void AfterScanMap(object opaqueState)
        {
            PendingScan scan = opaqueState as PendingScan;
            if (scan == null) return;
            scan.Engine = EngineInstanceField?.GetValue(null) as GameAwakenerEngine;
            scan.Objects = scan.Engine == null
                ? null : ObjectsField?.GetValue(scan.Engine) as IList;
            if (!ReferenceEquals(pendingScan, scan) ||
                !IsPendingScanCurrent(scan) || scan.Engine == null ||
                scan.Objects == null || !TryCaptureQueue(scan))
            {
                if (ReferenceEquals(pendingScan, scan))
                {
                    pendingScan = null;
                    if (scan.Engine != null &&
                        ReferenceEquals(EngineInstanceField?.GetValue(null), scan.Engine))
                        Block(scan.Engine, scan.Token);
                }
                scan.Owner.RetireNativeStartupReceipt(scan.Receipt);
            }
        }

        internal static bool BeforePreWarm(out object opaqueState)
        {
            opaqueState = null;
            if (!NativeStartupRuntimeCoordinator.HasActiveFrame)
            {
                pendingScan = null;
                return true;
            }
            if (!TryGetStartup(out JoinerProfileManager owner,
                    out object receipt, out _))
                return false;
            PendingScan scan = pendingScan;
            if (scan == null || !ReferenceEquals(scan.Owner, owner) ||
                !ReferenceEquals(scan.Receipt, receipt) ||
                !IsPendingScanCurrent(scan) || scan.Engine == null ||
                scan.Objects == null ||
                !ReferenceEquals(EngineInstanceField?.GetValue(null), scan.Engine) ||
                !ReferenceEquals(ObjectsField?.GetValue(scan.Engine), scan.Objects))
            {
                owner.RetireNativeStartupReceipt(receipt);
                pendingScan = null;
                return false;
            }
            opaqueState = scan;
            return true;
        }

        internal static void AfterPreWarm(object opaqueState)
        {
            PendingScan scan = opaqueState as PendingScan;
            if (scan == null || !ReferenceEquals(pendingScan, scan)) return;
            pendingScan = null;
            if (!IsPendingScanCurrent(scan) ||
                !ReferenceEquals(EngineInstanceField?.GetValue(null), scan.Engine) ||
                !ReferenceEquals(ObjectsField?.GetValue(scan.Engine), scan.Objects) ||
                IteratorField == null || LeftCountField == null ||
                WasCountField == null || PrewarmFinishedField == null)
            {
                if (scan.Engine != null &&
                    ReferenceEquals(EngineInstanceField?.GetValue(null), scan.Engine))
                    Block(scan.Engine, scan.Token);
                if (scan != null)
                    scan.Owner.RetireNativeStartupReceipt(scan.Receipt);
                return;
            }
            int count = scan.Objects.Count;
            if (scan.Queue.Count != count ||
                (bool)PrewarmFinishedField.GetValue(null) ||
                (int)IteratorField.GetValue(null) != 0 ||
                (int)LeftCountField.GetValue(null) != count ||
                (int)WasCountField.GetValue(null) != count)
            {
                Block(scan.Engine, scan.Token);
                scan.Owner.RetireNativeStartupReceipt(scan.Receipt);
                return;
            }
            var scope = new PrewarmScope(scan, count);
            Volatile.Write(ref blockedEngine, null);
            Volatile.Write(ref blockedGeneration, null);
            Volatile.Write(ref activeScope, scope);
        }

        internal static bool BeginUpdate(GameAwakenerEngine engine,
            out object opaqueState)
        {
            opaqueState = null;
            if (pendingScan != null) return false;
            PrewarmScope scope = Volatile.Read(ref activeScope);
            if (IsBlocked(engine, scope))
                return false;
            if (scope != null && !scope.IsCurrent(engine))
            {
                Block(scope.Engine, scope.QueueGeneration);
                RetireIfStillCurrent(scope);
                return false;
            }
            var invocation = new UpdateInvocation(engine, scope, currentUpdate);
            currentUpdate = invocation;
            opaqueState = invocation;
            return true;
        }

        internal static bool CanContinueCurrentUpdate()
        {
            UpdateInvocation invocation = currentUpdate;
            if (invocation == null || invocation.Scope == null) return true;
            PrewarmScope pinnedScope = invocation.Scope;
            if (IsBlocked(invocation.Engine, pinnedScope))
                return false;
            if (ReferenceEquals(Volatile.Read(ref activeScope), pinnedScope) &&
                pinnedScope.IsCurrent(invocation.Engine))
                return true;
            Block(pinnedScope.Engine, pinnedScope.QueueGeneration);
            RetireIfStillCurrent(pinnedScope);
            return false;
        }

        internal static void EndUpdate(GameAwakenerEngine engine,
            object opaqueState)
        {
            UpdateInvocation invocation = opaqueState as UpdateInvocation;
            if (invocation == null || !ReferenceEquals(invocation.Engine, engine)) return;
            if (ReferenceEquals(currentUpdate, invocation))
                currentUpdate = invocation.Parent;
            PrewarmScope scope = invocation.Scope;
            if (scope == null || !ReferenceEquals(scope.Engine, engine) ||
                !ReferenceEquals(Volatile.Read(ref activeScope), scope)) return;
            if (scope.IsFinished())
            {
                Interlocked.CompareExchange(ref activeScope, null, scope);
                ClearCompletedGenerationBlock(scope);
            }
            else if (!scope.IsCurrent(engine))
            {
                Block(scope.Engine, scope.QueueGeneration);
                RetireIfStillCurrent(scope);
            }
        }

        internal static void NativeUpdateFailed(GameAwakenerEngine engine,
            object opaqueState)
        {
            UpdateInvocation invocation = opaqueState as UpdateInvocation;
            if (invocation == null || !ReferenceEquals(invocation.Engine, engine)) return;
            PrewarmScope scope = invocation.Scope;
            if (scope == null) return;
            Block(scope.Engine, scope.QueueGeneration);
            scope.Owner.RetireNativeStartupReceipt(scope.Receipt);
            RetireIfStillCurrent(scope);
            if (ReferenceEquals(currentUpdate, invocation))
                currentUpdate = invocation.Parent;
        }

        internal static void NativeScanFailed(object opaqueState)
        {
            PendingScan scan = opaqueState as PendingScan;
            if (scan == null || !ReferenceEquals(pendingScan, scan)) return;
            pendingScan = null;
            if (scan.Engine != null &&
                ReferenceEquals(EngineInstanceField?.GetValue(null), scan.Engine))
                Block(scan.Engine, scan.Token);
            scan.Owner.RetireNativeStartupReceipt(scan.Receipt);
        }

        internal static void NativePreWarmFailed(object opaqueState)
        {
            PendingScan scan = opaqueState as PendingScan;
            if (scan == null || !ReferenceEquals(pendingScan, scan)) return;
            pendingScan = null;
            if (scan.Engine != null &&
                ReferenceEquals(EngineInstanceField?.GetValue(null), scan.Engine))
                Block(scan.Engine, scan.Token);
            scan.Owner.RetireNativeStartupReceipt(scan.Receipt);
        }

        private static bool TryGetStartup(out JoinerProfileManager owner,
            out object receipt, out MethodBase scopeMethod)
        {
            if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out owner, out receipt, out scopeMethod))
                return false;
            if (NativeStartupRuntimeSchedulerContract
                    .IsNativeStartupContinuationMethod(scopeMethod))
                return true;
            owner.RetireNativeStartupReceipt(receipt);
            owner = null;
            receipt = null;
            scopeMethod = null;
            return false;
        }

        private static bool IsPendingScanCurrent(PendingScan scan) =>
            scan != null && scan.Owner.IsTypedNativeStartupReceipt(scan.Receipt) &&
            ReferenceEquals(MainGame.me, scan.Game) &&
            ReferenceEquals(scan.Game?.save, scan.Save) &&
            ReferenceEquals(scan.Game?.world_root, scan.WorldRoot);

        private static bool TryCaptureQueue(PendingScan scan)
        {
            if (scan == null || scan.Objects == null || QueueEntryType == null ||
                QueueObjectField == null || QueueXField == null || QueueYField == null ||
                QueueObjectField.FieldType != typeof(SimplifiedObject) ||
                QueueXField.FieldType != typeof(float) ||
                QueueYField.FieldType != typeof(float))
                return false;
            scan.Queue.Clear();
            for (int index = 0; index < scan.Objects.Count; index++)
            {
                object entry = scan.Objects[index];
                if (entry == null || entry.GetType() != QueueEntryType) return false;
                object simplifiedObject = QueueObjectField.GetValue(entry);
                if (simplifiedObject == null) return false;
                scan.Queue.Add(new QueueEntry(simplifiedObject,
                    (float)QueueXField.GetValue(entry),
                    (float)QueueYField.GetValue(entry)));
            }
            return true;
        }

        private static bool HasExactQueueContents(IList objects,
            QueueEntry[] queue)
        {
            if (objects == null || queue == null || objects.Count != queue.Length ||
                QueueObjectField == null || QueueXField == null || QueueYField == null)
                return false;
            for (int index = 0; index < queue.Length; index++)
            {
                object entry = objects[index];
                if (entry == null || entry.GetType() != QueueEntryType) return false;
                if (!ReferenceEquals(QueueObjectField.GetValue(entry),
                        queue[index].SimplifiedObject) ||
                    (float)QueueXField.GetValue(entry) != queue[index].X ||
                    (float)QueueYField.GetValue(entry) != queue[index].Y)
                    return false;
            }
            return true;
        }

        private static void RetireIfStillCurrent(PrewarmScope scope)
        {
            if (Interlocked.CompareExchange(ref activeScope, null, scope) != scope)
                return;
            scope.Owner.RetireNativeStartupReceipt(scope.Receipt);
        }

        private static bool IsBlocked(GameAwakenerEngine engine,
            PrewarmScope currentScope)
        {
            if (!ReferenceEquals(Volatile.Read(ref blockedEngine), engine))
                return false;
            object blocked = Volatile.Read(ref blockedGeneration);
            return currentScope == null ||
                !ReferenceEquals(currentScope.Engine, engine) ||
                ReferenceEquals(currentScope.QueueGeneration, blocked);
        }

        private static void Block(GameAwakenerEngine engine, object generation)
        {
            PrewarmScope successor = Volatile.Read(ref activeScope);
            if (successor != null && ReferenceEquals(successor.Engine, engine) &&
                !ReferenceEquals(successor.QueueGeneration, generation) &&
                successor.Owner.IsTypedNativeStartupReceipt(successor.Receipt))
                return;
            Volatile.Write(ref blockedGeneration, generation);
            Volatile.Write(ref blockedEngine, engine);
        }

        private static void ClearCompletedGenerationBlock(PrewarmScope completed)
        {
            if (!ReferenceEquals(Volatile.Read(ref blockedEngine), completed.Engine) ||
                ReferenceEquals(Volatile.Read(ref blockedGeneration),
                    completed.QueueGeneration))
                return;
            Volatile.Write(ref blockedGeneration, null);
            Volatile.Write(ref blockedEngine, null);
        }

    }
}
