using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        internal enum H1InventoryWriteKind
        {
            InventorySize,
            Health,
            Parameter,
        }

        [ThreadStatic]
        private static H1GameSaveFrame CurrentH1GameSaveFrame;
        [ThreadStatic]
        private static H1InventoryFrame CurrentH1InventoryFrame;

        /// <summary>
        /// One exact CreateNewSave -> new GameSave edge. This is an allocation
        /// capability only; the outer Attempt/H1 receipt remains the authority
        /// for whether the root may be retained or published.
        /// </summary>
        internal sealed class H1GameSaveFrame
        {
            private readonly Attempt owner;
            private readonly NativeFreshPersonalStateSource source;
            private readonly int threadId;
            private readonly bool privateProbe;
            private int placeholderState;
            private Item placeholder;
            private int closed;

            internal H1GameSaveFrame(Attempt exactOwner,
                NativeFreshPersonalStateSource exactSource,
                bool privateSerializerProbe = false)
            {
                owner = exactOwner;
                source = exactSource;
                threadId = Thread.CurrentThread.ManagedThreadId;
                privateProbe = privateSerializerProbe;
            }

            internal bool TryConsumePlaceholderAllocation(
                NativeFreshPersonalStateSource candidateSource)
            {
                if (!ReferenceEquals(candidateSource, source) ||
                    threadId != Thread.CurrentThread.ManagedThreadId ||
                    Volatile.Read(ref closed) != 0 ||
                    Interlocked.CompareExchange(ref placeholderState, 1, 0) != 0 ||
                    !ReferenceEquals(CurrentH1GameSaveFrame, this))
                    return false;

                // The one-shot allocation is consumed before this callback-
                // capable owner fence, so reentrant constructors cannot borrow
                // a second placeholder from this frame.
                return owner.IsNativeBootstrapH1GameSaveFrameCurrent(this);
            }

            internal bool BindPlaceholder(Item candidate)
            {
                if (candidate == null || candidate.GetType() != typeof(Item) ||
                    threadId != Thread.CurrentThread.ManagedThreadId ||
                    Volatile.Read(ref closed) != 0 ||
                    Volatile.Read(ref placeholderState) != 1 ||
                    !ReferenceEquals(CurrentH1GameSaveFrame, this) ||
                    Interlocked.CompareExchange(ref placeholderState, 2, 1) != 1)
                    return false;
                placeholder = candidate;
                return true;
            }

            internal bool IsExactPlaceholder(Item candidate) =>
                candidate != null && ReferenceEquals(placeholder, candidate) &&
                Volatile.Read(ref placeholderState) == 2 &&
                Volatile.Read(ref closed) == 0 &&
                threadId == Thread.CurrentThread.ManagedThreadId &&
                ReferenceEquals(CurrentH1GameSaveFrame, this);

            internal bool IsCurrentOwner => owner != null &&
                threadId == Thread.CurrentThread.ManagedThreadId &&
                Volatile.Read(ref closed) == 0 &&
                ReferenceEquals(CurrentH1GameSaveFrame, this) &&
                owner.IsNativeBootstrapH1GameSaveFrameCurrent(this);

            internal bool IsPlaceholderAllocationInProgress =>
                Volatile.Read(ref placeholderState) == 1;
            internal bool IsPrivateSerializerProbe => privateProbe;

            internal bool Close() =>
                Interlocked.Exchange(ref closed, 1) == 0;

            internal Attempt Owner => owner;
            internal NativeFreshPersonalStateSource Source => source;
        }

        /// <summary>
        /// Exact InitPlayersInventory owner frame. The diagnostic callback is
        /// retained and runs before arming. The owned candidate remains in its
        /// constructor-time state until each exact native write site is
        /// observed and applied in order.
        /// </summary>
        internal sealed class H1InventoryFrame
        {
            private readonly Attempt owner;
            private readonly NativeFreshPersonalStateSource source;
            private readonly GameSave save;
            private readonly object previousInventory;
            private readonly int threadId;
            private readonly int maximumHealth;
            private readonly int maximumSanity;
            private readonly int maximumEnergy;
            private int armState;
            private int allocationState;
            private int writesCompleted;
            private int writeInProgress;
            private int closed;
            private Item inventoryCandidate;
            private GameRes inventoryParameters;
            private List<string> inventoryTypes;
            private List<float> inventoryValues;

            internal H1InventoryFrame(Attempt exactOwner,
                NativeFreshPersonalStateSource exactSource, GameSave exactSave,
                object priorInventory, int capturedMaximumHealth,
                int capturedMaximumSanity, int capturedMaximumEnergy)
            {
                owner = exactOwner;
                source = exactSource;
                save = exactSave;
                previousInventory = priorInventory;
                threadId = Thread.CurrentThread.ManagedThreadId;
                maximumHealth = capturedMaximumHealth;
                maximumSanity = capturedMaximumSanity;
                maximumEnergy = capturedMaximumEnergy;
            }

            internal bool ArmAfterDiagnostic()
            {
                if (threadId != Thread.CurrentThread.ManagedThreadId ||
                    Volatile.Read(ref closed) != 0 ||
                    !ReferenceEquals(CurrentH1InventoryFrame, this) ||
                    Interlocked.CompareExchange(ref armState, 2, 0) != 0)
                    return false;

                // State 2 is an in-progress arm and therefore rejects nested
                // use while currentness reaches session/folder/native fences.
                if (!owner.IsNativeBootstrapH1InventoryFrameCurrent(this, null))
                {
                    Volatile.Write(ref armState, -1);
                    return false;
                }
                Volatile.Write(ref armState, 1);
                return true;
            }

            internal bool TryConsumeInventoryAllocation(
                NativeFreshPersonalStateSource candidateSource)
            {
                if (!ReferenceEquals(candidateSource, source) ||
                    threadId != Thread.CurrentThread.ManagedThreadId ||
                    Volatile.Read(ref closed) != 0 ||
                    Volatile.Read(ref armState) != 1 ||
                    !ReferenceEquals(CurrentH1InventoryFrame, this) ||
                    Interlocked.CompareExchange(ref allocationState, 1, 0) != 0)
                    return false;

                // Consume before callback-capable owner checks or source
                // currentness; an allocation callback cannot reenter this slot.
                return owner.IsNativeBootstrapH1InventoryFrameCurrent(this, null);
            }

            internal bool BindInventoryCandidate(Item candidate,
                GameRes exactParameters, List<string> exactTypes,
                List<float> exactValues)
            {
                if (candidate == null || candidate.GetType() != typeof(Item) ||
                    exactParameters == null || exactParameters.GetType() != typeof(GameRes) ||
                    exactTypes == null || exactTypes.GetType() != typeof(List<string>) ||
                    exactValues == null || exactValues.GetType() != typeof(List<float>) ||
                    threadId != Thread.CurrentThread.ManagedThreadId ||
                    Volatile.Read(ref closed) != 0 ||
                    Volatile.Read(ref armState) != 1 ||
                    Volatile.Read(ref allocationState) != 1 ||
                    !ReferenceEquals(CurrentH1InventoryFrame, this) ||
                    Interlocked.CompareExchange(ref allocationState, 2, 1) != 1)
                    return false;
                inventoryCandidate = candidate;
                inventoryParameters = exactParameters;
                inventoryTypes = exactTypes;
                inventoryValues = exactValues;
                return true;
            }

            internal bool TryBeginWrite(NativeFreshPersonalStateSource candidateSource,
                Item candidate, H1InventoryWriteKind kind, string parameter,
                float value, out int step)
            {
                step = -1;
                if (!ReferenceEquals(candidateSource, source) ||
                    threadId != Thread.CurrentThread.ManagedThreadId ||
                    Volatile.Read(ref closed) != 0 ||
                    Volatile.Read(ref armState) != 1 ||
                    Volatile.Read(ref allocationState) != 2 ||
                    !ReferenceEquals(inventoryCandidate, candidate) ||
                    !ReferenceEquals(CurrentH1InventoryFrame, this) ||
                    Volatile.Read(ref writesCompleted) > 9 ||
                    Interlocked.CompareExchange(ref writeInProgress, 1, 0) != 0)
                    return false;

                int expected = Volatile.Read(ref writesCompleted);
                if ((expected == 1 && kind == H1InventoryWriteKind.Health &&
                        !SameFloat(value, maximumHealth)) ||
                    (expected == 2 && kind == H1InventoryWriteKind.Parameter &&
                        (!string.Equals(parameter, "sanity", StringComparison.Ordinal) ||
                         !SameFloat(value, maximumSanity))) ||
                    (expected == 3 && kind == H1InventoryWriteKind.Parameter &&
                        (!string.Equals(parameter, "energy", StringComparison.Ordinal) ||
                         !SameFloat(value, maximumEnergy))) ||
                    !source.IsExpectedH1InventoryWrite(kind, parameter, value, expected))
                {
                    Volatile.Write(ref writeInProgress, 0);
                    return false;
                }
                step = expected;
                return true;
            }

            internal bool IsBoundInventoryCandidate(
                NativeFreshPersonalStateSource candidateSource, Item candidate,
                int expectedStep) =>
                ReferenceEquals(candidateSource, source) &&
                ReferenceEquals(candidate, inventoryCandidate) &&
                expectedStep == Volatile.Read(ref writesCompleted) &&
                Volatile.Read(ref writeInProgress) == 1 &&
                Volatile.Read(ref closed) == 0 &&
                threadId == Thread.CurrentThread.ManagedThreadId &&
                ReferenceEquals(CurrentH1InventoryFrame, this);

            internal bool IsBoundInventoryRootsCurrent(
                NativeFreshPersonalStateSource candidateSource, Item candidate,
                int expectedStep) =>
                IsBoundInventoryCandidate(candidateSource, candidate, expectedStep) &&
                inventoryParameters != null && inventoryTypes != null &&
                inventoryValues != null &&
                candidateSource.HasExactOwnedH1InventoryRoots(this, candidate,
                    inventoryParameters, inventoryTypes, inventoryValues) &&
                owner.IsNativeBootstrapH1InventoryCandidatePublished(this, candidate);

            internal bool CommitWrite(int expectedStep)
            {
                if (expectedStep != Volatile.Read(ref writesCompleted) ||
                    Interlocked.CompareExchange(ref writeInProgress, 0, 1) != 1 ||
                    Interlocked.CompareExchange(ref writesCompleted,
                        expectedStep + 1, expectedStep) != expectedStep)
                    return false;
                return true;
            }

            internal bool IsReadyToCapture(GameSave exactSave,
                object exactPreviousInventory, Item candidate, bool originalRan,
                FieldInfo inventoryField)
            {
                if (!originalRan || !ReferenceEquals(save, exactSave) ||
                    !ReferenceEquals(previousInventory, exactPreviousInventory) ||
                    candidate == null || !ReferenceEquals(candidate, inventoryCandidate) ||
                    Volatile.Read(ref closed) != 0 ||
                    Volatile.Read(ref armState) != 1 ||
                    Volatile.Read(ref allocationState) != 2 ||
                    Volatile.Read(ref writesCompleted) != 10 ||
                    Volatile.Read(ref writeInProgress) != 0 ||
                    threadId != Thread.CurrentThread.ManagedThreadId ||
                    !ReferenceEquals(CurrentH1InventoryFrame, this) ||
                    inventoryField == null || inventoryField.FieldType != typeof(Item))
                    return false;
                try
                {
                    return ReferenceEquals(inventoryField.GetValue(save), candidate) &&
                        !ReferenceEquals(candidate, previousInventory) &&
                        !ReferenceEquals(owner, null) &&
                        owner.IsNativeBootstrapH1InventoryFramePassiveCurrent(this,
                            candidate);
                }
                catch (Exception) { return false; }
            }

            internal bool Close() =>
                Interlocked.Exchange(ref closed, 1) == 0;

            internal bool IsExactSave(GameSave candidate) =>
                ReferenceEquals(save, candidate) &&
                threadId == Thread.CurrentThread.ManagedThreadId &&
                Volatile.Read(ref closed) == 0 &&
                ReferenceEquals(CurrentH1InventoryFrame, this);

            internal Attempt Owner => owner;
            internal GameSave Save => save;
            internal object PreviousInventory => previousInventory;
            internal Item InventoryCandidate => inventoryCandidate;
            internal GameRes InventoryParameters => inventoryParameters;
            internal List<string> InventoryTypes => inventoryTypes;
            internal List<float> InventoryValues => inventoryValues;
            internal NativeFreshPersonalStateSource Source => source;

            private static bool SameFloat(float left, float right) =>
                NativeFreshPersonalStateProducer.FloatBits(left) ==
                NativeFreshPersonalStateProducer.FloatBits(right);
        }

        internal static GameSave CreateNativeBootstrapH1GameSave()
        {
            Attempt owner = CurrentCreateNewSave?.OwnerToken as Attempt;
            if (owner == null)
            {
                if (CurrentOnNewGame != null || CurrentTimer != null)
                {
                    (CurrentOnNewGame?.OwnerToken as Attempt ?? CurrentTimer?.Owner)
                        ?.Fail("the exact H1 GameSave constructor edge lost its CreateNewSave owner");
                    return null;
                }
                return new GameSave();
            }

            NativeFreshPersonalStateSource source = owner.NativeH1FreshSource;
            if (source == null || CurrentH1GameSaveFrame != null ||
                !owner.IsNativeBootstrapH1GameSaveRootCurrent())
            {
                owner.Fail("the exact H1 GameSave root had no current single-use constructor frame");
                return null;
            }

            var frame = new H1GameSaveFrame(owner, source);
            CurrentH1GameSaveFrame = frame;
            try
            {
                GameSave candidate = AllocateNativeBootstrapH1GameSave();
                NativeCampaignBootstrapIngress.NativeShapes shapes = nativeShapes;
                Item placeholder = shapes?.GameSaveInventory?.GetValue(candidate) as Item;
                if (candidate == null || candidate.GetType() != typeof(GameSave) ||
                    shapes?.GameSaveInventory == null ||
                    !frame.IsExactPlaceholder(placeholder) ||
                    !owner.IsNativeBootstrapH1GameSaveRootCurrent())
                {
                    owner.Fail("the exact native GameSave constructor did not return its one owned empty inventory placeholder");
                    return null;
                }
                return candidate;
            }
            catch (Exception)
            {
                owner.Fail("the exact native GameSave constructor could not complete under its owned H1 frame");
                return null;
            }
            finally
            {
                frame.Close();
                if (ReferenceEquals(CurrentH1GameSaveFrame, frame))
                    CurrentH1GameSaveFrame = null;
            }
        }

        /// <summary>
        /// Makes the one detached code-owned serializer fixture. This separate
        /// path is available only while the exact Attempt-bound H1 payload
        /// owner is proving its fixed initial root; it does not install or
        /// publish a native save.
        /// </summary>
        internal static GameSave CreateNativeBootstrapH1ProbeFixture()
        {
            MethodInfo caller = (MethodInfo)MethodBase.GetCurrentMethod();
            if (!TryConsumeNativeBootstrapH1ProbeFixtureDispatchClaim(caller))
                return null;
            NativePayloadOwner payloadOwner = executingNativePayloadDelay;
            Attempt owner = payloadOwner?.AttemptOwner;
            if (owner == null || CurrentH1GameSaveFrame != null ||
                !owner.IsNativeBootstrapH1PrivateProbeCurrent() ||
                !payloadOwner.IsH1ProbeFixtureAllocationCurrent())
                return null;

            var frame = new H1GameSaveFrame(owner, owner.NativeH1FreshSource,
                privateSerializerProbe: true);
            CurrentH1GameSaveFrame = frame;
            bool accepted = false;
            try
            {
                GameSave fixture = AllocateNativeBootstrapH1GameSave();
                Item placeholder = nativeShapes?.GameSaveInventory?.GetValue(fixture) as Item;
                if (fixture == null || fixture.GetType() != typeof(GameSave) ||
                    !frame.IsExactPlaceholder(placeholder) ||
                    !owner.IsNativeBootstrapH1PrivateProbeCurrent())
                    return null;
                accepted = true;
                return fixture;
            }
            catch (Exception) { return null; }
            finally
            {
                frame.Close();
                if (ReferenceEquals(CurrentH1GameSaveFrame, frame))
                    CurrentH1GameSaveFrame = null;
                payloadOwner.CompleteH1ProbeFixtureAllocation(accepted &&
                    owner.IsNativeBootstrapH1PrivateProbeCurrent());
            }
        }

        internal static bool TryArmNativeBootstrapH1ProbeFixtureDispatchClaim(
            MethodInfo exactFactory)
        {
            NativePayloadOwner payloadOwner = executingNativePayloadDelay;
            return payloadOwner != null &&
                payloadOwner.TryArmH1ProbeFixtureAllocation(exactFactory);
        }

        internal static bool TryConsumeNativeBootstrapH1ProbeFixtureDispatchClaim(
            MethodInfo caller)
        {
            NativePayloadOwner payloadOwner = executingNativePayloadDelay;
            return payloadOwner != null &&
                payloadOwner.TryConsumeH1ProbeFixtureAllocation(caller);
        }

        /// <summary>
        /// Factory used only by the fixed serializer's claimed GameSave slot.
        /// The helper's one-shot dispatch claim is consumed before touching the
        /// Attempt or opening a constructor frame.
        /// </summary>
        internal static GameSave CreateNativeBootstrapH1ProbeGameSave()
        {
            if (!NativeBootstrapH1PrivateSerializerProbe
                    .TryConsumeFactoryDispatchClaim(
                        (MethodInfo)MethodBase.GetCurrentMethod(), typeof(GameSave)))
                return null;
            NativePayloadOwner payloadOwner = executingNativePayloadDelay;
            Attempt owner = payloadOwner?.AttemptOwner;
            if (owner == null ||
                CurrentH1GameSaveFrame != null ||
                !payloadOwner.IsH1PrivateSerializerProbeCurrent() ||
                !owner.IsNativeBootstrapH1PrivateProbeCurrent())
                return null;

            var frame = new H1GameSaveFrame(owner, owner.NativeH1FreshSource,
                privateSerializerProbe: true);
            CurrentH1GameSaveFrame = frame;
            try
            {
                GameSave candidate = AllocateNativeBootstrapH1GameSave();
                Item placeholder = nativeShapes?.GameSaveInventory?.GetValue(candidate) as Item;
                if (candidate == null || candidate.GetType() != typeof(GameSave) ||
                    !frame.IsExactPlaceholder(placeholder) ||
                    !owner.IsNativeBootstrapH1PrivateProbeCurrent())
                    return null;
                return candidate;
            }
            catch (Exception) { return null; }
            finally
            {
                frame.Close();
                if (ReferenceEquals(CurrentH1GameSaveFrame, frame))
                    CurrentH1GameSaveFrame = null;
            }
        }

        /// <summary>
        /// Factory used only by the fixed serializer's claimed Item slot. The
        /// result is a detached constructor-semantic placeholder, never an
        /// Item supplied by the caller or read from live save state.
        /// </summary>
        internal static Item CreateNativeBootstrapH1ProbeItem()
        {
            if (!NativeBootstrapH1PrivateSerializerProbe
                    .TryConsumeFactoryDispatchClaim(
                        (MethodInfo)MethodBase.GetCurrentMethod(), typeof(Item)))
                return null;
            NativePayloadOwner payloadOwner = executingNativePayloadDelay;
            Attempt owner = payloadOwner?.AttemptOwner;
            if (owner == null ||
                CurrentH1GameSaveFrame != null ||
                !payloadOwner.IsH1PrivateSerializerProbeCurrent() ||
                !owner.IsNativeBootstrapH1PrivateProbeCurrent())
                return null;

            var frame = new H1GameSaveFrame(owner, owner.NativeH1FreshSource,
                privateSerializerProbe: true);
            CurrentH1GameSaveFrame = frame;
            try
            {
                if (!frame.Source.TryCreateOwnedH1EmptyInventory(frame,
                        out Item candidate) ||
                    !frame.IsExactPlaceholder(candidate) ||
                    !owner.IsNativeBootstrapH1PrivateProbeCurrent())
                    return null;
                return candidate;
            }
            catch (Exception) { return null; }
            finally
            {
                frame.Close();
                if (ReferenceEquals(CurrentH1GameSaveFrame, frame))
                    CurrentH1GameSaveFrame = null;
            }
        }

        internal static Item CreateNativeBootstrapH1EmptyInventory()
        {
            H1GameSaveFrame frame = CurrentH1GameSaveFrame;
            if (frame == null)
            {
                Attempt active = CurrentCreateNewSave?.OwnerToken as Attempt ??
                    CurrentTimer?.Owner ?? CurrentOnNewGame?.OwnerToken as Attempt;
                if (active?.IsNativeBootstrapH1Attempt == true)
                {
                    active.Fail("a native GameSave constructor reached the H1 placeholder adapter without its exact frame");
                    return null;
                }
                return new Item();
            }

            if (!ReferenceEquals(CurrentH1GameSaveFrame, frame) ||
                frame.Source?.TryCreateOwnedH1EmptyInventory(frame,
                    out Item placeholder) != true ||
                !frame.IsExactPlaceholder(placeholder))
            {
                frame.Owner?.Fail("the exact H1 GameSave constructor placeholder allocation was refused");
                return null;
            }
            return placeholder;
        }

        internal static Item CreateNativeBootstrapH1Inventory(string itemId)
        {
            H1InventoryFrame frame = CurrentH1InventoryFrame;
            if (frame == null)
            {
                Attempt active = CurrentTimer?.Owner;
                if (active?.IsNativeBootstrapH1Attempt == true)
                {
                    active.Fail("the exact H1 inventory allocation reached its adapter without the first-timer frame");
                    return null;
                }
                return new Item(itemId);
            }
            if (!string.Equals(itemId, "inventory", StringComparison.Ordinal) ||
                frame.Source?.TryCreateOwnedH1InventoryCandidate(frame,
                    out Item inventory) != true || inventory == null)
            {
                frame.Owner?.Fail("the exact H1 inventory allocation did not match its owned recipe");
                return null;
            }
            return inventory;
        }

        internal static bool SetNativeBootstrapH1InventorySize(Item target, int size)
        {
            H1InventoryFrame frame = CurrentH1InventoryFrame;
            if (frame == null)
            {
                if (CurrentTimer?.Owner?.IsNativeBootstrapH1Attempt == true)
                {
                    CurrentTimer.Owner.Fail("the exact H1 inventory-size write lost its write frame");
                    return false;
                }
                return target != null && target.SetInventorySize(size);
            }
            return ApplyH1InventoryWrite(frame, target,
                H1InventoryWriteKind.InventorySize, null, size);
        }

        internal static void SetNativeBootstrapH1ItemHp(Item target, float value)
        {
            H1InventoryFrame frame = CurrentH1InventoryFrame;
            if (frame == null)
            {
                if (CurrentTimer?.Owner?.IsNativeBootstrapH1Attempt == true)
                {
                    CurrentTimer.Owner.Fail("the exact H1 inventory health write lost its write frame");
                    return;
                }
                if (target != null) target.hp = value;
                return;
            }
            ApplyH1InventoryWrite(frame, target,
                H1InventoryWriteKind.Health, null, value);
        }

        internal static void SetNativeBootstrapH1Parameter(Item target,
            string parameter, float value)
        {
            H1InventoryFrame frame = CurrentH1InventoryFrame;
            if (frame == null)
            {
                if (CurrentTimer?.Owner?.IsNativeBootstrapH1Attempt == true)
                {
                    CurrentTimer.Owner.Fail("the exact H1 inventory parameter write lost its write frame");
                    return;
                }
                if (target != null) target.SetParam(parameter, value);
                return;
            }
            ApplyH1InventoryWrite(frame, target,
                H1InventoryWriteKind.Parameter, parameter, value);
        }

        internal static void ArmNativeBootstrapH1InventoryWrites()
        {
            H1InventoryFrame frame = CurrentH1InventoryFrame;
            if (frame == null)
            {
                if (CurrentTimer?.Owner?.IsNativeBootstrapH1Attempt == true)
                    CurrentTimer.Owner.Fail("the exact H1 inventory diagnostic fence had no inventory frame");
                return;
            }
            if (!frame.ArmAfterDiagnostic())
                frame.Owner?.Fail("the exact H1 inventory frame could not be armed after its native diagnostic");
        }

        private static bool ApplyH1InventoryWrite(H1InventoryFrame frame,
            Item target, H1InventoryWriteKind kind, string parameter, float value)
        {
            if (frame == null || target == null ||
                !frame.TryBeginWrite(frame.Source, target, kind, parameter, value,
                    out int step))
            {
                frame?.Owner?.Fail("the exact H1 inventory write was missing, reordered, duplicated, or redirected");
                return false;
            }

            // The frame marks this step in-progress before the following
            // callback-capable owner and immutable-source fences. A nested
            // adapter therefore refuses instead of borrowing this step.
            if (!frame.Owner.IsNativeBootstrapH1InventoryFrameCurrent(frame,
                    target) ||
                !frame.Source.TryApplyOwnedH1InventoryWrite(frame, target, kind,
                    parameter, value, step) || !frame.CommitWrite(step))
            {
                frame.Owner.Fail("the exact H1 inventory owner, source, or ordered write changed before mutation");
                return false;
            }
            return true;
        }

        internal static bool TryAttachNativeBootstrapH1InventoryFrame(
            Attempt owner, GameSave save, object previousInventory,
            int maximumHealth, int maximumSanity, int maximumEnergy,
            out H1InventoryFrame frame)
        {
            frame = null;
            if (owner == null || !owner.IsNativeBootstrapH1Attempt)
                return true;
            if (CurrentH1InventoryFrame != null ||
                owner.NativeH1FreshSource == null ||
                !owner.IsNativeBootstrapH1InventoryRootCurrent(save,
                    previousInventory))
                return owner.Fail("the exact H1 first-timer inventory frame could not be attached");

            frame = new H1InventoryFrame(owner, owner.NativeH1FreshSource,
                save, previousInventory, maximumHealth, maximumSanity,
                maximumEnergy);
            CurrentH1InventoryFrame = frame;
            return true;
        }

        internal static bool CompleteNativeBootstrapH1InventoryFrame(
            InventoryInitScope scope, GameSave save, object previousInventory,
            bool originalRan, Item candidate, FieldInfo inventoryField)
        {
            H1InventoryFrame frame = scope?.H1Frame;
            if (frame == null)
            {
                Attempt owner = scope?.OwnerToken as Attempt;
                if (owner?.IsNativeBootstrapH1Attempt == true)
                    owner.Fail("the exact H1 inventory return boundary lost its write frame");
                return owner?.IsNativeBootstrapH1Attempt != true;
            }

            bool accepted = frame.IsReadyToCapture(save, previousInventory,
                candidate, originalRan, inventoryField) &&
                frame.Source.MatchesNativeFreshInventoryAtCaptureBoundary(candidate);
            frame.Close();
            if (ReferenceEquals(CurrentH1InventoryFrame, frame))
                CurrentH1InventoryFrame = null;
            return accepted;
        }

        internal static void CloseNativeBootstrapH1InventoryFrame(
            InventoryInitScope scope)
        {
            H1InventoryFrame frame = scope?.H1Frame;
            if (frame == null) return;
            frame.Close();
            if (ReferenceEquals(CurrentH1InventoryFrame, frame))
                CurrentH1InventoryFrame = null;
        }

        internal sealed partial class Attempt
        {
            private NativeFreshPersonalStateSource nativeH1FreshSource;
            private NativeBootstrapH1PayloadAdmissionReceipt nativeH1PayloadAdmission;

            internal NativeFreshPersonalStateSource NativeH1FreshSource =>
                nativeH1FreshSource;
            internal NativeBootstrapH1PayloadAdmissionReceipt NativeH1PayloadAdmission =>
                nativeH1PayloadAdmission;
            internal bool IsNativeBootstrapH1Attempt =>
                nativeH1PayloadAdmission != null ||
                nativeH1Namespace != null || nativeH1Reservation != null;

            internal bool IsNativeCallbackGraphCurrent(out string error)
            {
                if (nativeH1PayloadAdmission != null)
                    return IsNativeBootstrapH1PayloadAdmissionCurrent(
                        nativeH1PayloadAdmission, out error);
                return NativeCampaignBootstrapPatches
                    .IsInstalledNativePayloadPatchGraphCurrent(out error);
            }

            internal bool IsNativeBootstrapH1EncodeShapeCurrent(
                NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
                    evidence, long generation)
            {
                NativeBootstrapH1PayloadAdmissionReceipt admission =
                    nativeH1PayloadAdmission;
                return admission != null &&
                    ReferenceEquals(admission.EncodeShapeEvidence, evidence) &&
                    admission.ShapeCacheGeneration == generation &&
                    IsNativeBootstrapH1PayloadAdmissionCurrent(admission, out _);
            }

            internal bool IsNativeInitialRootProfileCurrent(
                NativeSerializerInitialGameSaveProfile profile)
            {
                if (profile == null) return false;
                if (!IsNativeBootstrapH1Attempt)
                    return profile.H1PrivateProbeReceipt == null &&
                        profile.IsCurrentSerializer();
                NativeBootstrapH1PayloadAdmissionReceipt admission =
                    nativeH1PayloadAdmission;
                return admission != null && profile.IsCurrentH1PrivateProbe(
                    admission.SerializerClosure);
            }

            /// <summary>
            /// Callback-free identity portion of the retained H1 root capture.
            /// The caller separately runs one full profile/closure check and
            /// repeats this identity comparison afterward.
            /// </summary>
            internal bool IsNativeBootstrapH1RootCaptureIdentityCurrent(
                NativeBootstrapH1PayloadAdmissionReceipt admission,
                NativePayloadCapture capture,
                NativeSerializerInitialGameSaveProfile profile,
                NativeBootstrapH1PrivateSerializerProbe.ProbeReceipt probe,
                NativeSaveBinaryPreflight.Profile scannerProfile)
            {
                return admission != null && capture != null && profile != null &&
                    probe != null && scannerProfile != null &&
                    ReferenceEquals(nativeH1PayloadAdmission, admission) &&
                    ReferenceEquals(NativePayloadCaptureSnapshot, capture) &&
                    ReferenceEquals(capture.RootProfile, profile) &&
                    ReferenceEquals(capture.H1PrivateProbeReceipt, probe) &&
                    ReferenceEquals(profile.H1PrivateProbeReceipt, probe) &&
                    ReferenceEquals(probe.ScannerProfileIdentity, scannerProfile) &&
                    ReferenceEquals(probe.SerializerClosure,
                        admission.SerializerClosure) &&
                    probe.DecodedRoot != null &&
                    probe.DecodedRoot.GetType() == typeof(GameSave) &&
                    capture.InitialFrame != null;
            }

            internal bool IsNativeBootstrapH1RootCaptureCurrent()
            {
                NativeBootstrapH1PayloadAdmissionReceipt admission =
                    nativeH1PayloadAdmission;
                NativePayloadCapture capture = NativePayloadCaptureSnapshot;
                NativeBootstrapH1PrivateSerializerProbe.ProbeReceipt probe =
                    capture?.H1PrivateProbeReceipt;
                return admission != null && capture != null &&
                    capture.InitialFrame != null && capture.RootProfile != null &&
                    probe != null &&
                    IsNativeInitialRootProfileCurrent(capture.RootProfile) &&
                    ReferenceEquals(probe,
                        capture.RootProfile.H1PrivateProbeReceipt) &&
                    ReferenceEquals(probe.SerializerClosure,
                        admission.SerializerClosure) &&
                    ReferenceEquals(probe.DecodedRoot,
                        capture.RootProfile.H1PrivateProbeReceipt.DecodedRoot);
            }

            private void DisposeNativeBootstrapH1Resources()
            {
                H1GameSaveFrame gameSaveFrame = CurrentH1GameSaveFrame;
                if (gameSaveFrame != null && ReferenceEquals(gameSaveFrame.Owner, this))
                {
                    try { gameSaveFrame.Close(); }
                    catch (Exception) { }
                    finally
                    {
                        if (ReferenceEquals(CurrentH1GameSaveFrame, gameSaveFrame))
                            CurrentH1GameSaveFrame = null;
                    }
                }
                H1InventoryFrame inventoryFrame = CurrentH1InventoryFrame;
                if (inventoryFrame != null && ReferenceEquals(inventoryFrame.Owner, this))
                {
                    try { inventoryFrame.Close(); }
                    catch (Exception) { }
                    finally
                    {
                        if (ReferenceEquals(CurrentH1InventoryFrame, inventoryFrame))
                            CurrentH1InventoryFrame = null;
                    }
                }
                nativeH1PayloadAdmission = null;
                NativeFreshPersonalStateSource source =
                    Interlocked.Exchange(ref nativeH1FreshSource, null);
                try { source?.Dispose(); }
                catch (Exception) { }

                // The receipt's durable reference and anchor stay attached to
                // this retired Attempt, but its reopened live snapshot must not
                // outlive retirement. Dispose is idempotent and self-fencing.
                try { nativeH1Receipt?.Dispose(); }
                catch (Exception) { }
                try { DisposeNativeBootstrapH2Resources(); }
                catch (Exception) { }
            }

            partial void DisposeNativeBootstrapH2Resources();

            internal bool IsNativeBootstrapH1GameSaveRootCurrent()
            {
                try
                {
                    return CurrentCreateNewSave != null &&
                        ReferenceEquals(CurrentCreateNewSave.OwnerToken, this) &&
                        CurrentOnNewGame != null &&
                        ReferenceEquals(CurrentOnNewGame.OwnerToken, this) &&
                        Volatile.Read(ref retired) == 0 &&
                        ReferenceEquals(CurrentSnapshot(), this) &&
                        nativeH1FreshSource != null &&
                        nativeH1PayloadAdmission != null &&
                        IsNativeBootstrapH1PayloadAdmissionCurrent(
                            nativeH1PayloadAdmission, out _) &&
                        IsCurrentBeforeAssignment &&
                        session.Role == ActorOperationSessionRole.Host &&
                        session.LocalActorSteamId != 0UL &&
                        session.LocalActorSteamId == session.HostSteamId &&
                        lobby.IsHost && lobby.IsInLobby && lobbyId != 0UL &&
                        lobby.CurrentLobbyID.m_SteamID == lobbyId &&
                        NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes;
                }
                catch (Exception) { return false; }
            }

            /// <summary>
            /// Callback-free identity fence used by private constructor and
            /// allocation frames while the fixed serializer recipe is armed.
            /// The surrounding probe calls its active owner fence before
            /// arming and after cleanup; this check never queries Steam or the
            /// save-folder provider while native decode is in progress.
            /// </summary>
            internal bool IsNativeBootstrapH1PrivateProbeCurrent()
            {
                try
                {
                    NativePayloadOwner owner = nativePayloadOwner;
                    H1GameSaveFrame frame = CurrentH1GameSaveFrame;
                    return IsNativeBootstrapH1Attempt &&
                        Volatile.Read(ref retired) == 0 &&
                        ReferenceEquals(CurrentSnapshot(), this) &&
                        nativeH1FreshSource != null &&
                        nativeH1FreshSource.IsStillCurrent() &&
                        nativeH1PayloadAdmission != null &&
                        IsNativeBootstrapH1PayloadAdmissionCurrent(
                            nativeH1PayloadAdmission, out _) &&
                        owner != null &&
                        ReferenceEquals(owner.AttemptOwner, this) &&
                        owner.IsH1PrivateSerializerProbeCurrent() &&
                        IsNativePayloadOwnerPassiveCurrent(owner, newSave,
                            freshInventory, requireEncoderEvidence: false) &&
                        (frame == null || (ReferenceEquals(frame.Owner, this) &&
                            frame.IsPrivateSerializerProbe)) &&
                        CurrentH1InventoryFrame == null &&
                        NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes;
                }
                catch (Exception) { return false; }
            }

            internal bool TryBeginNativeBootstrapH1PrivateProbeScope(
                out IDisposable scope)
            {
                scope = null;
                NativePayloadOwner owner = nativePayloadOwner;
                return IsNativeBootstrapH1Attempt && owner != null &&
                    ReferenceEquals(owner.AttemptOwner, this) &&
                    owner.TryBeginH1PrivateSerializerProbe(out scope);
            }

            internal bool IsNativeBootstrapH1GameSaveFrameCurrent(
                H1GameSaveFrame frame) =>
                frame != null && ReferenceEquals(frame.Owner, this) &&
                ReferenceEquals(frame.Source, nativeH1FreshSource) &&
                ReferenceEquals(CurrentH1GameSaveFrame, frame) &&
                frame.IsPlaceholderAllocationInProgress &&
                (frame.IsPrivateSerializerProbe
                    ? IsNativeBootstrapH1PrivateProbeCurrent()
                    : IsNativeBootstrapH1GameSaveRootCurrent());

            internal bool IsNativeBootstrapH1InventoryRootCurrent(GameSave save,
                object previousInventory)
            {
                try
                {
                    return IsNativeBootstrapH1Attempt && nativeH1FreshSource != null &&
                        nativeH1PayloadAdmission != null &&
                        ReferenceEquals(CurrentSnapshot(), this) &&
                        ReferenceEquals(CurrentTimer?.Owner, this) &&
                        CurrentTimer.Ordinal == 1 && ReferenceEquals(save, newSave) &&
                        ReferenceEquals(game.save, save) &&
                        ReferenceEquals(nativeShapes?.GameSaveInventory,
                            NativeSaveInventoryField) &&
                        Volatile.Read(ref inventoryCaptured) == 0 &&
                        nativeH1FreshSource.IsStillCurrent() &&
                        IsNativeBootstrapH1PayloadAdmissionCurrent(
                            nativeH1PayloadAdmission, out _) &&
                        PriorInventoryRootsCurrent(previousInventory as Item) &&
                        NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes;
                }
                catch (Exception) { return false; }
            }

            internal bool IsNativeBootstrapH1InventoryFrameCurrent(
                H1InventoryFrame frame, Item candidate)
            {
                try
                {
                    return frame != null && ReferenceEquals(frame.Owner, this) &&
                        ReferenceEquals(frame.Source, nativeH1FreshSource) &&
                        frame.IsExactSave(frame.Save) &&
                        ReferenceEquals(CurrentH1InventoryFrame, frame) &&
                        ReferenceEquals(CurrentTimer?.Owner, this) &&
                        CurrentTimer.Ordinal == 1 && IsCurrent &&
                        ReferenceEquals(game.save, frame.Save) &&
                        ReferenceEquals(newSave, frame.Save) &&
                        PriorInventoryRootsCurrent(candidate) &&
                        nativeH1FreshSource.IsStillCurrent() &&
                        IsNativeBootstrapH1PayloadAdmissionCurrent(
                            nativeH1PayloadAdmission, out _) &&
                        NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes;
                }
                catch (Exception) { return false; }
            }

            internal bool IsNativeBootstrapH1InventoryFramePassiveCurrent(
                H1InventoryFrame frame, Item candidate)
            {
                try
                {
                    return frame != null && ReferenceEquals(frame.Owner, this) &&
                        ReferenceEquals(frame.Source, nativeH1FreshSource) &&
                        ReferenceEquals(CurrentH1InventoryFrame, frame) &&
                        ReferenceEquals(CurrentTimer?.Owner, this) &&
                        CurrentTimer.Ordinal == 1 && Volatile.Read(ref retired) == 0 &&
                        ReferenceEquals(CurrentSnapshot(), this) &&
                        ReferenceEquals(game.save, frame.Save) &&
                        ReferenceEquals(newSave, frame.Save) &&
                        !ReferenceEquals(candidate, frame.PreviousInventory) &&
                        PriorInventoryRootsCurrent(candidate) &&
                        NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes;
                }
                catch (Exception) { return false; }
            }

            internal bool IsNativeBootstrapH1InventoryCandidatePublished(
                H1InventoryFrame frame, Item candidate)
            {
                try
                {
                    FieldInfo inventory = nativeShapes?.GameSaveInventory;
                    return frame != null && candidate != null &&
                        ReferenceEquals(frame.Owner, this) &&
                        ReferenceEquals(frame.InventoryCandidate, candidate) &&
                        ReferenceEquals(CurrentH1InventoryFrame, frame) &&
                        ReferenceEquals(inventory, NativeSaveInventoryField) &&
                        ReferenceEquals(MainGame.me, game) &&
                        ReferenceEquals(MainGame.me?.save, frame.Save) &&
                        ReferenceEquals(inventory.GetValue(frame.Save), candidate) &&
                        ReferenceEquals(game.save, frame.Save) &&
                        ReferenceEquals(newSave, frame.Save);
                }
                catch (Exception) { return false; }
            }
        }
    }
}
