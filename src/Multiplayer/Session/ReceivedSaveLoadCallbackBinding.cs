using System;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Carries one received-save admission through LoadingGUI's delayed native
    /// callback. The dispatch scope is active only while the received slot is
    /// synchronously handed to the game's save menu; each captured callback then
    /// restores its own scope while the native callback runs.
    /// </summary>
    internal sealed partial class ReceivedSaveLoadCallbackBinding
    {
        [ThreadStatic]
        private static ReceivedSaveLoadCallbackBinding dispatchBinding;
        [ThreadStatic]
        private static ReceivedSaveLoadCallbackBinding callbackBinding;

        private readonly object menu;
        private readonly object slot;
        private readonly string filename;
        private readonly string folder;
        private readonly ReceivedSaveContentProof contentProof;
        private readonly SaveTransferManager.ReceivedTypedEntryMaterialization
            receivedTypedMaterialization;
        private readonly Func<bool> isCurrent;
        private readonly Func<bool> ownsPreparation;
        private readonly Func<bool> isTargetCurrent;
        private readonly Func<bool> isPublished;
        private readonly Func<bool> isNativeReadRecoveryOwner;
        private readonly GameLoadSync capturedLoadSync;
        private readonly WorldEntryLoadAttempt capturedWorldEntryAttempt;
        private readonly object capturedWorldEntryCycle;
        private readonly Action cancelCapturedPreparation;
        private readonly Action<Func<bool>, string> reportCurrentFailure;
        private readonly Func<Func<bool>, string, bool> reportNativeReadFailure;
        private int callbackClaimed;
        // 0 = active, 1 = terminal/refused, 2 = native load admitted.
        // One CAS arbitrates refusal against admission, including reentrancy.
        private int lifecycleState;
        private int loadingShows;
        private int callbackBindings;
        private int nativeReadClaimed;
        // 0 = pending pre-handoff, 1 = failed, 2 = handed off to native.
        private int nativeReadTerminal;
        // The native completion handoff above is irreversible. This separate
        // gate owns only the exact first map timer admitted by that completion:
        // 0 = not captured, 1 = waiting for the first map callback,
        // 2 = failed or abandoned, 3 = map callback started.
        private int postHandoffMapState;

        internal ReceivedSaveLoadCallbackBinding(
            object menu,
            object slot,
            string filename,
            string folder,
            Func<bool> isCurrent,
            Func<bool> ownsPreparation,
            Func<bool> isTargetCurrent,
            Func<bool> isPublished,
            Action cancelCapturedPreparation,
            Action<Func<bool>, string> reportCurrentFailure,
            ReceivedSaveContentProof contentProof = null,
            GameLoadSync capturedLoadSync = null,
            WorldEntryLoadAttempt capturedWorldEntryAttempt = null,
            object capturedWorldEntryCycle = null,
            Func<bool> isNativeReadRecoveryOwner = null,
            Func<Func<bool>, string, bool> reportNativeReadFailure = null)
        {
            this.menu = menu;
            this.slot = slot;
            this.filename = filename;
            this.folder = folder;
            this.isCurrent = isCurrent;
            this.ownsPreparation = ownsPreparation;
            this.isTargetCurrent = isTargetCurrent;
            this.isPublished = isPublished;
            this.isNativeReadRecoveryOwner = isNativeReadRecoveryOwner;
            this.cancelCapturedPreparation = cancelCapturedPreparation;
            this.reportCurrentFailure = reportCurrentFailure;
            this.reportNativeReadFailure = reportNativeReadFailure;
            this.contentProof = contentProof;
            this.capturedLoadSync = capturedLoadSync;
            this.capturedWorldEntryAttempt = capturedWorldEntryAttempt;
            this.capturedWorldEntryCycle = capturedWorldEntryCycle;
        }

        /// <summary>
        /// Creates the distinct received typed-entry binding. Unlike the
        /// legacy proof constructor, this overload requires the closed result
        /// from the exact worker materialization completion. A missing token
        /// cannot fall through to legacy proof or native decoding.
        /// </summary>
        internal ReceivedSaveLoadCallbackBinding(
            SaveTransferManager.ReceivedTypedEntryMaterialization exactMaterialization,
            object menu,
            object slot,
            string filename,
            string folder,
            Func<bool> ownsPreparation,
            Func<bool> isTargetCurrent,
            Func<bool> isPublished,
            Action cancelCapturedPreparation,
            Action<Func<bool>, string> reportCurrentFailure,
            GameLoadSync capturedLoadSync,
            WorldEntryLoadAttempt capturedWorldEntryAttempt,
            object capturedWorldEntryCycle,
            Func<bool> isNativeReadRecoveryOwner = null,
            Func<Func<bool>, string, bool> reportNativeReadFailure = null)
            : this(menu, slot, filename, folder,
                () => exactMaterialization != null &&
                    SaveTransferManager.IsReceivedTypedMaterializationCurrent(
                        exactMaterialization),
                ownsPreparation,
                isTargetCurrent,
                isPublished,
                cancelCapturedPreparation,
                reportCurrentFailure,
                null,
                capturedLoadSync,
                capturedWorldEntryAttempt,
                capturedWorldEntryCycle,
                isNativeReadRecoveryOwner,
                reportNativeReadFailure)
        {
            if (exactMaterialization == null)
                throw new ArgumentNullException(nameof(exactMaterialization));
            receivedTypedMaterialization = exactMaterialization;
        }

        internal static ReceivedSaveLoadCallbackBinding CurrentCallback => callbackBinding;
        internal static ReceivedSaveLoadCallbackBinding CurrentDispatch => dispatchBinding;
        internal int LoadingShows => Volatile.Read(ref loadingShows);
        internal int CallbackBindings => Volatile.Read(ref callbackBindings);
        internal bool NativeLoadAdmitted => Volatile.Read(ref lifecycleState) == 2;
        internal object CapturedMenu => menu;
        internal object CapturedSlot => slot;
        internal string CapturedFilename => filename;
        internal string CapturedFolder => folder;
        internal ReceivedSaveContentProof ContentProof => contentProof;
        internal SaveTransferManager.ReceivedTypedEntryMaterialization
            ReceivedTypedMaterialization => receivedTypedMaterialization;
        internal bool IsReceivedTypedMaterializationBinding =>
            receivedTypedMaterialization != null;
        internal GameLoadSync CapturedLoadSync => capturedLoadSync;
        internal WorldEntryLoadAttempt CapturedWorldEntryAttempt => capturedWorldEntryAttempt;
        internal object CapturedWorldEntryCycle => capturedWorldEntryCycle;

        internal bool IsCurrentAndPublished()
        {
            return IsOwnedCurrentAttempt() && IsTargetCurrent() && IsPublished() &&
                IsOwnedCurrentAttempt() && IsTargetCurrent();
        }

        internal void MarkNativeLoadAdmitted()
        {
            if (receivedTypedMaterialization != null &&
                !SaveTransferManager.MarkReceivedNativeLoadAdmitted(
                    receivedTypedMaterialization))
            {
                FailCurrentAttempt(
                    "The received checkpoint lost its exact native-load owner.");
                return;
            }
            Interlocked.CompareExchange(ref lifecycleState, 2, 0);
        }

        internal static IDisposable EnterDispatch(ReceivedSaveLoadCallbackBinding binding)
        {
            ReceivedSaveLoadCallbackBinding previous = dispatchBinding;
            dispatchBinding = binding;
            return new Scope(() => dispatchBinding = previous);
        }

        /// <summary>
        /// Called by the LoadingGUI.Show prefix before either its normal path or
        /// the existing transfer-screen reuse path consumes the delegate.
        /// </summary>
        internal static Action BindCurrentLoadingCallback(Action callback)
        {
            ReceivedSaveLoadCallbackBinding binding = dispatchBinding;
            if (binding == null)
                return callback;

            Interlocked.Increment(ref binding.loadingShows);
            if (callback == null)
                return null;

            Interlocked.Increment(ref binding.callbackBindings);
            return () => binding.InvokeNativeCallback(callback);
        }

        internal bool TryAuthorizeNativeLoad(
            object actualMenu,
            object actualSlot,
            string actualFilename,
            string actualFolder)
        {
            if (Volatile.Read(ref lifecycleState) != 0)
                return false;
            if (!IsOwnedCurrentAttempt())
            {
                CancelCapturedPreparation();
                return false;
            }

            if (!ReferenceEquals(menu, actualMenu) || !ReferenceEquals(slot, actualSlot) ||
                !string.Equals(filename, actualFilename, StringComparison.Ordinal) ||
                !string.Equals(folder, actualFolder, StringComparison.Ordinal) ||
                !IsTargetCurrent())
            {
                CancelCapturedPreparation();
                return false;
            }

            if (!IsPublished())
            {
                FailCurrentAttempt(
                    "The received save no longer passes load admission or readable-data checks.");
                return false;
            }

            // Publication and native target checks can run game or filesystem
            // code. Recheck all captured owners immediately before native entry.
            if (!IsOwnedCurrentAttempt() || !IsTargetCurrent())
            {
                CancelCapturedPreparation();
                return false;
            }
            if (!IsPublished())
            {
                FailCurrentAttempt(
                    "The received save no longer passes load admission or readable-data checks.");
                return false;
            }

            return Volatile.Read(ref lifecycleState) == 0;
        }

        /// <summary>
        /// First indexed-slot gate for the actual received typed dispatch.
        /// It accepts only this exact worker-minted materialization, target
        /// slot, basename and folder; it never performs storage IO.
        /// </summary>
        internal bool TryAuthorizeReceivedTypedSelection(
            object actualMenu, object actualSlot, string actualFilename,
            string actualFolder, out string error)
        {
            error = "The indexed slot is not bound to an accepted received materialization.";
            if (receivedTypedMaterialization == null ||
                Volatile.Read(ref lifecycleState) != 0)
                return false;
            if (!ReferenceEquals(menu, actualMenu) || !ReferenceEquals(slot, actualSlot) ||
                !string.Equals(filename, actualFilename, StringComparison.Ordinal) ||
                !string.Equals(folder, actualFolder, StringComparison.Ordinal) ||
                !IsOwnedCurrentAttempt() || !IsTargetCurrent() || !IsPublished())
            {
                error = "The received materialization or selected slot became stale.";
                CancelCapturedPreparation();
                return false;
            }
            error = string.Empty;
            return Volatile.Read(ref lifecycleState) == 0;
        }

        internal void FailIfCurrent(string reason)
        {
            if (NativeLoadAdmitted)
                return;
            FailCurrentAttempt(reason);
        }

        /// <summary>Claims the one deferred native read associated with this admitted callback.</summary>
        internal bool TryBeginNativeRead()
        {
            if (!NativeLoadAdmitted ||
                (contentProof == null && receivedTypedMaterialization == null) ||
                Interlocked.CompareExchange(ref nativeReadClaimed, 1, 0) != 0)
                return false;
            // Ownership is checked separately so a just-revoked attempt can
            // enter its recovery-only cleanup path without a duplicate caller
            // being mistaken for the owner of this read.
            return true;
        }

        /// <summary>
        /// Rechecks only the captured owners and target. Content is checked by
        /// TryReadMatchingBytes against the one buffer that will be decoded.
        /// </summary>
        internal bool IsNativeReadOwnerAndTargetCurrent()
        {
            if (!NativeLoadAdmitted || Volatile.Read(ref nativeReadTerminal) != 0 ||
                !IsOwnedCurrentAttempt() || !IsTargetCurrent())
                return false;

            // Ownership and target delegates can enter game/UI code.
            return NativeLoadAdmitted && Volatile.Read(ref nativeReadTerminal) == 0 &&
                IsOwnedCurrentAttempt() && IsTargetCurrent();
        }

        /// <summary>
        /// Recovery-only ownership for a pre-handoff read after an exact
        /// transport revocation. This never authorizes reading or installation.
        /// </summary>
        internal bool IsNativeReadRecoveryOwnerAndTargetCurrent(
            Func<bool> additionalTargetCurrent = null)
        {
            if (!NativeLoadAdmitted || Volatile.Read(ref nativeReadTerminal) != 0 ||
                !OwnsPreparedCharacterLoad() || !IsTargetCurrent() ||
                isNativeReadRecoveryOwner == null || !InvokeRecoveryOwner())
                return false;

            return NativeLoadAdmitted && Volatile.Read(ref nativeReadTerminal) == 0 &&
                OwnsPreparedCharacterLoad() && IsTargetCurrent() && InvokeRecoveryOwner() &&
                (additionalTargetCurrent == null || additionalTargetCurrent());
        }

        /// <summary>
        /// Claims failure cleanup using recovery-only ownership, then invokes a
        /// separately scoped reporter. Strict live-load ownership remains
        /// required by IsNativeReadOwnerAndTargetCurrent and cannot use this path.
        /// </summary>
        internal bool TryFailNativeReadForWorldEntry(string reason,
            Func<bool> additionalTargetCurrent = null)
        {
            if (reportNativeReadFailure == null ||
                !IsNativeReadRecoveryOwnerAndTargetCurrent(additionalTargetCurrent))
                return false;

            Func<bool> currentTarget = () => IsTargetCurrent() &&
                (additionalTargetCurrent == null || additionalTargetCurrent());
            if (Interlocked.CompareExchange(ref nativeReadTerminal, 1, 0) != 0)
                return false;

            Interlocked.Exchange(ref callbackClaimed, 1);
            CancelCapturedPreparation();
            if (!NativeLoadAdmitted || !IsCurrentFailureUiOwner(currentTarget,
                    allowLegacyRecoveryOwner: true))
                return false;

            try
            {
                return reportNativeReadFailure(currentTarget, reason);
            }
            catch (Exception ex)
            {
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Could not report captured world-entry native-read failure: " +
                        ex.Message);
                }
                catch { }
                return false;
            }
        }

        private bool OwnsPreparedCharacterLoad()
        {
            try { return ownsPreparation != null && ownsPreparation(); }
            catch { return false; }
        }

        private bool InvokeRecoveryOwner()
        {
            try { return isNativeReadRecoveryOwner(); }
            catch { return false; }
        }

        internal bool TryReadMatchingBytes(Func<bool> additionalGuard,
            out byte[] bytes)
        {
            bytes = null;
            if (contentProof == null || receivedTypedMaterialization != null)
                return false;

            bool Guard()
            {
                return IsNativeReadOwnerAndTargetCurrent() &&
                    (additionalGuard == null || additionalGuard());
            }

            return contentProof.TryReadMatchingBytes(folder, filename, Guard, out bytes);
        }

        /// <summary>
        /// Ends a received read before native handoff through its captured
        /// failure reporter. Unlike FailIfCurrent, this remains available after
        /// OnLoadSlot admitted the native callback.
        /// </summary>
        internal void FailNativeReadIfCurrent(string reason,
            Func<bool> additionalTargetCurrent = null)
        {
            if (!NativeLoadAdmitted || Volatile.Read(ref nativeReadTerminal) != 0)
                return;

            Func<bool> currentTarget = () => IsTargetCurrent() &&
                (additionalTargetCurrent == null || additionalTargetCurrent());
            // Tombstone before invoking any captured owner, target, cancellation,
            // or UI callbacks. A reentrant duplicate can no longer report or
            // consume this operation a second time.
            if (Interlocked.CompareExchange(ref nativeReadTerminal, 1, 0) != 0)
                return;

            Interlocked.Exchange(ref callbackClaimed, 1);
            bool wasCurrent = IsOwnedCurrentAttempt() && currentTarget();
            if (!wasCurrent)
                return;

            CancelCapturedPreparation();
            if (!IsCurrentFailureUiOwner(currentTarget))
                return;
            try { reportCurrentFailure?.Invoke(currentTarget, reason); }
            catch (Exception ex)
            {
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Could not report deferred native-read failure: " + ex.Message);
                }
                catch { }
            }
        }

        /// <summary>Irrevocably consumes the binding immediately before native success handoff.</summary>
        internal bool TryConsumeNativeRead(Func<bool> additionalGuard,
            Func<bool> finalPassiveGuard)
        {
            if (!IsNativeReadOwnerAndTargetCurrent() || additionalGuard == null ||
                !additionalGuard() || !IsNativeReadOwnerAndTargetCurrent() ||
                finalPassiveGuard == null || !finalPassiveGuard())
                return false;
            return Interlocked.CompareExchange(ref nativeReadTerminal, 2, 0) == 0;
        }

        /// <summary>
        /// Opens the separate post-handoff map wait only for the exact current
        /// received attempt. This does not change the pre-handoff terminal.
        /// </summary>
        internal bool TryReservePostHandoffMapWait(Func<bool> capturedTargetCurrent)
        {
            if (reportNativeReadFailure == null || capturedTargetCurrent == null ||
                Volatile.Read(ref nativeReadTerminal) != 2 ||
                !IsPostHandoffMapOwnerAndTargetCurrent(capturedTargetCurrent, 0))
                return false;

            if (Interlocked.CompareExchange(ref postHandoffMapState, 1, 0) != 0)
                return false;

            if (IsPostHandoffMapOwnerAndTargetCurrent(capturedTargetCurrent, 1))
                return true;

            Interlocked.CompareExchange(ref postHandoffMapState, 2, 1);
            return false;
        }

        internal bool IsPostHandoffMapWaitCurrent(Func<bool> capturedTargetCurrent) =>
            capturedTargetCurrent != null &&
            IsPostHandoffMapOwnerAndTargetCurrent(capturedTargetCurrent, 1);

        internal bool IsPostHandoffMapRecoveryOwnerAndTargetCurrent(
            Func<bool> capturedTargetCurrent) =>
            capturedTargetCurrent != null &&
            IsPostHandoffMapOwnerAndTargetCurrent(capturedTargetCurrent, 1,
                allowRecoveryOwner: true);

        /// <summary>
        /// Retires the wait before the original native map callback runs. Once
        /// this succeeds, no timeout or failure path may roll back native state.
        /// </summary>
        internal bool TryBeginPostHandoffMapCallback(Func<bool> capturedTargetCurrent,
            Func<bool> finalBoundaryCurrent)
        {
            if (capturedTargetCurrent == null || finalBoundaryCurrent == null ||
                !IsPostHandoffMapOwnerAndTargetCurrent(capturedTargetCurrent, 1))
                return false;

            // All callback-capable owner checks have completed. The captured
            // target predicate is passive, so the terminal CAS is immediately
            // adjacent to entry into the original map callback.
            return capturedTargetCurrent() && finalBoundaryCurrent() &&
                Interlocked.CompareExchange(ref postHandoffMapState, 3, 1) == 1;
        }

        /// <summary>Claims the one post-handoff failure before timer/UI callbacks.</summary>
        internal bool TryClaimPostHandoffMapFailure() =>
            Interlocked.CompareExchange(ref postHandoffMapState, 2, 1) == 1;

        /// <summary>Tombstones an exact timer rejected before its wait was reserved.</summary>
        internal bool TryTombstoneUnreservedPostHandoffMapTimer() =>
            Interlocked.CompareExchange(ref postHandoffMapState, 2, 0) == 0;

        internal bool IsPostHandoffReporterTargetCurrent(Func<bool> passiveTargetCurrent)
        {
            if (passiveTargetCurrent == null || !NativeLoadAdmitted ||
                Volatile.Read(ref nativeReadTerminal) != 2 ||
                Volatile.Read(ref postHandoffMapState) != 2)
                return false;

            if (receivedTypedMaterialization == null)
                return IsTargetCurrent() && passiveTargetCurrent();

            // Map failure restores the exact pre-load references before it
            // reports. The received recovery owner accepts that captured
            // restored target after doing callback-capable actor/session checks;
            // the second passive target close catches any reentrant successor.
            return InvokeRecoveryOwner() && passiveTargetCurrent() &&
                NativeLoadAdmitted && Volatile.Read(ref nativeReadTerminal) == 2 &&
                Volatile.Read(ref postHandoffMapState) == 2 &&
                InvokeRecoveryOwner() && passiveTargetCurrent();
        }

        /// <summary>
        /// Cancels only this attempt's prepared profile, then restores the
        /// caller's exact reference snapshot and reports through the captured
        /// lobby/session scope. The caller must already have claimed state 2.
        /// </summary>
        internal bool TryReportPostHandoffMapFailure(
            Func<bool> expectedInstalledReferences,
            Action restoreCapturedReferences,
            Func<bool> restoredReferencesCurrent,
            string reason)
        {
            if (expectedInstalledReferences == null || restoreCapturedReferences == null ||
                restoredReferencesCurrent == null ||
                Volatile.Read(ref postHandoffMapState) != 2 ||
                !IsPostHandoffMapOwnerAndTargetCurrent(expectedInstalledReferences, 2,
                    allowRecoveryOwner: true))
                return false;

            CancelCapturedPreparation();
            if (!IsNativeMapFailureOwnerAndTargetCurrent(expectedInstalledReferences))
                return false;

            // The final guard has already run all callback-capable ownership
            // queries. From here through the three reference assignments the
            // caller supplies only passive ReferenceEquals checks.
            if (!expectedInstalledReferences())
                return false;
            try { restoreCapturedReferences(); }
            catch (Exception ex)
            {
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Could not restore captured references after map wait failure: " +
                        ex.Message);
                }
                catch { }
                return false;
            }

            if (!restoredReferencesCurrent())
                return false;
            try { return reportNativeReadFailure(restoredReferencesCurrent, reason); }
            catch (Exception ex)
            {
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Could not report captured post-handoff map-wait failure: " +
                        ex.Message);
                }
                catch { }
                return false;
            }
        }

        private bool IsPostHandoffMapOwnerAndTargetCurrent(
            Func<bool> capturedTargetCurrent, int expectedState,
            bool allowRecoveryOwner = false)
        {
            if (capturedTargetCurrent == null ||
                !NativeLoadAdmitted || Volatile.Read(ref nativeReadTerminal) != 2 ||
                Volatile.Read(ref postHandoffMapState) != expectedState ||
                !OwnsPreparedCharacterLoad() || !IsTargetCurrent() ||
                !IsPostHandoffMapOwnerCurrent(allowRecoveryOwner) ||
                !capturedTargetCurrent())
                return false;

            // Revalidate after callback-capable profile, target and transport
            // queries. The supplied captured-target predicate is passive.
            return NativeLoadAdmitted && Volatile.Read(ref nativeReadTerminal) == 2 &&
                Volatile.Read(ref postHandoffMapState) == expectedState &&
                OwnsPreparedCharacterLoad() && IsTargetCurrent() &&
                IsPostHandoffMapOwnerCurrent(allowRecoveryOwner) &&
                capturedTargetCurrent();
        }

        private bool IsPostHandoffMapOwnerCurrent(bool allowRecoveryOwner)
        {
            if (allowRecoveryOwner)
                return IsOwnedCurrentAttempt() || InvokeRecoveryOwner();
            return IsOwnedCurrentAttempt();
        }

        private bool IsNativeMapFailureOwnerAndTargetCurrent(
            Func<bool> expectedInstalledReferences)
        {
            if (!NativeLoadAdmitted || Volatile.Read(ref nativeReadTerminal) != 2 ||
                Volatile.Read(ref postHandoffMapState) != 2 ||
                !(IsOwnedCurrentAttempt() || InvokeRecoveryOwner()) ||
                !IsTargetCurrent() ||
                !(IsOwnedCurrentAttempt() || InvokeRecoveryOwner()) ||
                !expectedInstalledReferences())
                return false;

            return NativeLoadAdmitted && Volatile.Read(ref nativeReadTerminal) == 2 &&
                Volatile.Read(ref postHandoffMapState) == 2 &&
                (IsOwnedCurrentAttempt() || InvokeRecoveryOwner()) &&
                IsTargetCurrent() &&
                (IsOwnedCurrentAttempt() || InvokeRecoveryOwner()) &&
                expectedInstalledReferences();
        }

        private void InvokeNativeCallback(Action callback)
        {
            if (Interlocked.CompareExchange(ref callbackClaimed, 1, 0) != 0)
                return;
            if (Volatile.Read(ref lifecycleState) != 0)
                return;

            if (!TryAuthorizeCapturedTarget())
                return;

            ReceivedSaveLoadCallbackBinding previous = callbackBinding;
            callbackBinding = this;
            try
            {
                callback();
            }
            catch (Exception ex)
            {
                if (!NativeLoadAdmitted)
                    FailCurrentAttempt(
                        "The game could not start the received campaign load.");
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogError(
                        "[SaveTransfer] Received-load callback failed: " + ex.Message);
                }
                catch { }
            }
            finally
            {
                callbackBinding = previous;
            }
        }

        private bool TryAuthorizeCapturedTarget()
        {
            if (!IsOwnedCurrentAttempt() || !IsTargetCurrent())
            {
                CancelCapturedPreparation();
                return false;
            }

            if (!IsPublished())
            {
                FailCurrentAttempt(
                    "The received save no longer passes load admission or readable-data checks.");
                return false;
            }

            if (!IsOwnedCurrentAttempt() || !IsTargetCurrent())
            {
                CancelCapturedPreparation();
                return false;
            }
            if (!IsPublished())
            {
                FailCurrentAttempt(
                    "The received save no longer passes load admission or readable-data checks.");
                return false;
            }
            return Volatile.Read(ref lifecycleState) == 0;
        }

        private bool IsOwnedCurrentAttempt()
        {
            try
            {
                if (receivedTypedMaterialization != null)
                    return SaveTransferManager.IsReceivedTypedMaterializationCurrent(
                        receivedTypedMaterialization);
                return isCurrent != null && isCurrent() &&
                    ownsPreparation != null && ownsPreparation();
            }
            catch (Exception ex)
            {
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Received-load ownership check failed: " + ex.Message);
                }
                catch { }
                return false;
            }
        }

        private bool IsTargetCurrent()
        {
            try { return isTargetCurrent != null && isTargetCurrent(); }
            catch { return false; }
        }

        private bool IsPublished()
        {
            try
            {
                return isPublished != null && isPublished() &&
                    (receivedTypedMaterialization == null ||
                     SaveTransferManager.IsReceivedTypedMaterializationPublished(
                        receivedTypedMaterialization));
            }
            catch { return false; }
        }

        internal bool HasExactCapturedSource(
            ReceivedSaveContentProof expectedProof,
            SaveTransferManager.ReceivedTypedEntryMaterialization expectedMaterialization)
        {
            if (receivedTypedMaterialization != null)
                return expectedProof == null &&
                    ReferenceEquals(receivedTypedMaterialization, expectedMaterialization);
            return expectedMaterialization == null &&
                ReferenceEquals(contentProof, expectedProof);
        }

        private void CancelCapturedPreparation()
        {
            if (!OwnsCapturedPreparation())
                return;
            try { cancelCapturedPreparation?.Invoke(); }
            catch (Exception ex)
            {
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Could not cancel captured character preparation: " + ex.Message);
                }
                catch { }
            }
        }

        private bool OwnsCapturedPreparation()
        {
            try { return ownsPreparation != null && ownsPreparation(); }
            catch { return false; }
        }

        private void FailCurrentAttempt(string reason)
        {
            if (Interlocked.CompareExchange(ref lifecycleState, 1, 0) != 0)
                return;
            Interlocked.Exchange(ref callbackClaimed, 1);
            bool wasCurrent = IsOwnedCurrentAttempt() && IsTargetCurrent();
            CancelCapturedPreparation();
            if (!wasCurrent || !IsCurrentFailureUiOwner())
                return;
            try { reportCurrentFailure?.Invoke(IsTargetCurrent, reason); }
            catch (Exception ex)
            {
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Could not report received-load failure: " + ex.Message);
                }
                catch { }
            }
        }

        private bool IsCurrentUiOwner(Func<bool> additionalTargetCurrent = null)
        {
            try
            {
                return isCurrent != null && isCurrent() && IsTargetCurrent() &&
                    (additionalTargetCurrent == null || additionalTargetCurrent());
            }
            catch { return false; }
        }

        private bool IsCurrentFailureUiOwner(
            Func<bool> additionalTargetCurrent = null,
            bool allowLegacyRecoveryOwner = false)
        {
            if (receivedTypedMaterialization == null)
            {
                if (!allowLegacyRecoveryOwner)
                    return IsCurrentUiOwner(additionalTargetCurrent);

                // Legacy world-entry recovery deliberately remains available
                // after the exact attempt is revoked for peer departure. This
                // explicit recovery path is failure reporting only; native
                // reads and installation still require strict currentness.
                if (isNativeReadRecoveryOwner == null || !InvokeRecoveryOwner() ||
                    !IsTargetCurrent() ||
                    (additionalTargetCurrent != null && !additionalTargetCurrent()))
                    return false;

                return InvokeRecoveryOwner() && IsTargetCurrent() &&
                    (additionalTargetCurrent == null || additionalTargetCurrent());
            }

            if (isNativeReadRecoveryOwner == null || !InvokeRecoveryOwner() ||
                !IsTargetCurrent() ||
                (additionalTargetCurrent != null && !additionalTargetCurrent()))
                return false;

            // Cancellation intentionally removes the prepared continuation. The
            // exact received owner instead closes over its retained attempt marker,
            // transport/session/cycle, and target after every callback boundary.
            return InvokeRecoveryOwner() && IsTargetCurrent() &&
                (additionalTargetCurrent == null || additionalTargetCurrent());
        }

        private sealed class Scope : IDisposable
        {
            private Action restore;

            internal Scope(Action restore) { this.restore = restore; }

            public void Dispose()
            {
                Action action = Interlocked.Exchange(ref restore, null);
                action?.Invoke();
            }
        }
    }
}
