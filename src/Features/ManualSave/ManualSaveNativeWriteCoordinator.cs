using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;
using UnityEngine;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// Creates and tracks one reserved native manual-save write. Tickets are
    /// attached to their exact private slot instance and remain weakly reachable
    /// after termination so an old delayed native call cannot borrow a later
    /// operation or be mistaken for a legitimate overwrite of the published copy.
    /// </summary>
    internal static class ManualSaveNativeWriteCoordinator
    {
        private const float OperationTimeoutSeconds = 180f;
        private static readonly object Sync = new object();
        private static readonly ConditionalWeakTable<SaveSlotData, Ticket> Tickets =
            new ConditionalWeakTable<SaveSlotData, Ticket>();
        private static readonly ConditionalWeakTable<SaveSlotData, INativeSaveWriteGuard>
            AdditionalWriteGuards = new ConditionalWeakTable<SaveSlotData, INativeSaveWriteGuard>();
        private static readonly HashSet<Ticket> ActiveTickets = new HashSet<Ticket>();

        [ThreadStatic]
        private static EntryScope activeEntry;

        internal static bool Start(ManualSaveOperationBinding binding, string customName,
            Action<bool, SaveSlotData, string> onTerminal)
        {
            if (onTerminal == null) throw new ArgumentNullException(nameof(onTerminal));
            if (binding == null)
            {
                onTerminal(false, null, "The save context was not captured.");
                return false;
            }
            if (!SaveCutWriterGate.IsWriterAllowed)
            {
                SaveCutWriterGate.NoteWriterRefused();
                onTerminal(false, null,
                    "A coordinated save cut is active; try again when it finishes.");
                return false;
            }

            string currentError;
            if (!binding.IsCurrent(out currentError))
            {
                onTerminal(false, null, currentError);
                return false;
            }

            string saveName = string.IsNullOrEmpty(customName)
                ? DateTime.Now.ToString("HH:mm, dd MMM yyyy") + " - Manual"
                : customName;
            if (string.IsNullOrWhiteSpace(saveName))
                saveName = DateTime.Now.ToString("HH:mm, dd MMM yyyy") + " - Manual";

            SaveSlotData slot = null;
            Ticket ticket = null;
            try
            {
                bool multiplayer = binding.UsesMultiplayerNamespace;
                // The allocator result carries the claim's opaque receipt and the
                // authenticated attempt it was made for; the ticket proves both again
                // at the native entry, the data writer and the verification.
                ManualSaveSlotAllocator.Reservation reservation =
                    ManualSaveSlotAllocator.Reserve(binding.SaveFolder, multiplayer,
                        binding);
                string filename = reservation.Filename;
                if (!binding.IsCurrent(out currentError))
                    throw new InvalidOperationException(
                        "The save context changed before publication was reserved: " + currentError);
                ManualSavePublication publication = ManualSavePublication.CreatePending(
                    binding.SaveFolder, filename);
                slot = new SaveSlotData
                {
                    filename_no_extension = filename,
                    linked_save = binding.Save
                };
                ticket = new Ticket(binding, slot, filename, saveName, publication,
                    onTerminal, Time.realtimeSinceStartup, reservation);
                lock (Sync)
                {
                    Tickets.Add(slot, ticket);
                    ActiveTickets.Add(ticket);
                }

                ticket.RequirePublicationPending("before slot preparation");
                ticket.RequireCurrent("before slot preparation");
                ticket.SetIndicatorLease(ManualSaveIndicatorSync.BeginTrackedLocal());
                slot.PrepareForSave();
                ticket.ApplyManualName();
                ticket.RequireCurrent("before native save dispatch");
                ticket.RequirePublicationPending("before native save dispatch");
                ticket.RequireTargetUnwritten("before native save dispatch", allowInfo: false);

                PlatformSpecific.SaveGame(slot, binding.Save,
                    savedSlot => ticket.RecordNativeCallback(savedSlot));
                return true;
            }
            catch (Exception ex)
            {
                string message = "The native manual save could not be started: " + ex.Message;
                if (ticket != null)
                    ticket.Fail(message);
                else
                    onTerminal(false, null, message);
                return false;
            }
        }

        internal static bool TryGetTicket(SaveSlotData slot, out Ticket ticket)
        {
            ticket = null;
            if (slot == null) return false;
            lock (Sync) return Tickets.TryGetValue(slot, out ticket);
        }

        internal static void RegisterAdditionalWriteGuard(
            INativeSaveWriteGuard guard)
        {
            if (guard?.Slot == null)
                throw new ArgumentNullException(nameof(guard));
            lock (Sync)
            {
                if (AdditionalWriteGuards.TryGetValue(guard.Slot, out _))
                    throw new InvalidOperationException(
                        "The exact native save slot already has a write guard.");
                AdditionalWriteGuards.Add(guard.Slot, guard);
            }
        }

        internal static void RemoveAdditionalWriteGuard(
            INativeSaveWriteGuard guard)
        {
            if (guard?.Slot == null) return;
            lock (Sync)
            {
                if (AdditionalWriteGuards.TryGetValue(guard.Slot,
                        out INativeSaveWriteGuard current) &&
                    ReferenceEquals(current, guard))
                    AdditionalWriteGuards.Remove(guard.Slot);
            }
        }

        internal static bool IsAdditionalWriteGuardCurrent(
            INativeSaveWriteGuard guard)
        {
            if (guard?.Slot == null) return false;
            lock (Sync)
                return AdditionalWriteGuards.TryGetValue(guard.Slot,
                           out INativeSaveWriteGuard current) &&
                       ReferenceEquals(current, guard);
        }

        internal static bool BeforeSlotPrepare(SaveSlotData slot, out string error)
        {
            if (!TryGetTicket(slot, out Ticket ticket))
            {
                if (TryGetAdditionalWriteGuard(slot, out INativeSaveWriteGuard guard))
                {
                    bool current = guard.IsCurrent(slot, slot?.linked_save,
                        "before slot preparation", out error);
                    if (!current) guard.Fail(error);
                    return current;
                }
                error = null;
                return true;
            }

            return ticket.BeforeSlotPrepare(out error);
        }

        internal static void AfterSlotPrepare(SaveSlotData slot)
        {
            if (TryGetTicket(slot, out Ticket ticket))
                ticket.ApplyManualName();
        }

        internal static bool AllowsHostSaveNotifications(SaveSlotData slot,
            out bool tracked)
        {
            tracked = TryGetTicket(slot, out Ticket ticket);
            return !tracked || ticket.TryAuthorizeHostSaveNotification();
        }

        internal static bool RecordHostSaveNotificationIntent(SaveSlotData slot,
            bool notifyProfile, bool transferSucceeded)
        {
            return TryGetTicket(slot, out Ticket ticket) &&
                   ticket.RecordHostSaveNotificationIntent(notifyProfile, transferSucceeded);
        }

        internal static bool TryAuthorizeTrackedHostSaveNotification(
            SaveSlotData slot, out string error)
        {
            if (!TryGetTicket(slot, out Ticket ticket))
            {
                error = "The exact tracked save ticket is no longer available.";
                return false;
            }
            return ticket.TryAuthorizeNotificationPublication(out error);
        }

        internal static bool SaveSlotInfoAndDataPrefix(object[] args,
            out EntryScope state)
        {
            state = null;
            if (LocalHostNativeReadCoordinator
                    .IsConversionOnlyOriginalSaveWriteTarget(args))
            {
                const string refusal =
                    "the selected original save is protected during typed conversion";
                if (TryFindTrackedSlot(args, out _, out Ticket protectedTicket))
                    protectedTicket.Fail(refusal);
                else
                    ManualSaveNativeFilenameGuard.CompleteFailure(args,
                        "[ManualSave] Refused a native write to the selected original save during typed conversion.");
                return false;
            }

            // The native allocator's offer lives for exactly this one writer entry,
            // however the entry ends: a later writer of the same name never inherits it.
            ExclusiveSaveSlotClaim.AllocationOffer allocationOffer =
                ExclusiveSaveSlotClaim.TakePendingAllocation();
            if (ManualSaveNativeFilenameGuard.TryFindEmptyFilename(args,
                    out SaveSlotData unnamedSlot, out string emptyFilenameError))
            {
                if (TryGetTicket(unnamedSlot, out Ticket unnamedTicket))
                    unnamedTicket.Fail(emptyFilenameError);
                else if (TryGetAdditionalWriteGuard(unnamedSlot,
                             out INativeSaveWriteGuard unnamedGuard))
                {
                    unnamedGuard.Fail(emptyFilenameError);
                    unnamedGuard.NativeEntryFinalized(
                        new InvalidOperationException(emptyFilenameError));
                }
                else
                {
                    ManualSaveNativeFilenameGuard.CompleteFailure(args);
                    ReportRefusedWrite("the save has no name");
                }
                return false;
            }

            bool tracked = TryFindTrackedSlot(args, out SaveSlotData slot,
                out Ticket ticket);
            if (!SaveCutWriterGate.IsWriterAllowed)
            {
                const string refusal =
                    "A coordinated save cut is active; try again when it finishes.";
                SaveCutWriterGate.NoteWriterRefused();
                if (tracked)
                    ticket.Fail(refusal);
                else if (TryFindAdditionalWriteGuard(args, out slot,
                             out INativeSaveWriteGuard guard))
                {
                    guard.Fail(refusal);
                    guard.NativeEntryFinalized(
                        new InvalidOperationException(refusal));
                }
                else
                {
                    ManualSaveNativeFilenameGuard.CompleteFailure(args,
                        "[ManualSave] Refused a native save while a coordinated save cut is active.");
                    ReportRefusedByCut();
                }
                return false;
            }

            if (!tracked)
            {
                if (!TryFindAdditionalWriteGuard(args,
                        out slot, out INativeSaveWriteGuard guard))
                {
                    if (!TryFindNativeSlot(args, out slot))
                        return true;
                    if (!TryBeginUntrackedManualSlotWrite(slot, args, allocationOffer,
                            out UntrackedManualSlotWrite manualWrite,
                            out string claimError))
                    {
                        manualWrite?.Fail(claimError);
                        CoopMod.Logger.LogWarning(
                            "[ManualSave] Refused an untracked native write to a manual slot: " +
                            claimError);
                        ReportRefusedWrite(claimError);
                        return false;
                    }
                    if (manualWrite == null) return true;

                    var manualScope = new EntryScope(null, activeEntry,
                        manualSlotWrite: manualWrite);
                    activeEntry = manualScope;
                    state = manualScope;
                    return true;
                }

                if (!guard.TryEnterNativeSave(slot, args, out string guardError))
                {
                    guard.Fail("The delayed native save was refused: " + guardError);
                    guard.NativeEntryFinalized(new InvalidOperationException(guardError));
                    return false;
                }
                if (!guard.WrapNativeCompletion(args, out guardError))
                {
                    guard.Fail("The delayed native save was refused: " + guardError);
                    guard.NativeEntryFinalized(new InvalidOperationException(guardError));
                    return false;
                }

                var guardedScope = new EntryScope(null, activeEntry, guard);
                activeEntry = guardedScope;
                state = guardedScope;
                return true;
            }

            if (!ticket.TryEnterNativeSave(slot, args, out string error))
            {
                if (!ticket.IsTerminal)
                    ticket.Fail("The native save was refused: " + error);
                return false;
            }
            if (!ticket.WrapNativeCompletion(args, out error))
            {
                ticket.Fail("The native save was refused: " + error);
                return false;
            }

            var scope = new EntryScope(ticket, activeEntry);
            activeEntry = scope;
            state = scope;
            return true;
        }

        internal static Exception SaveSlotInfoAndDataFinalizer(
            Exception exception, object[] args, EntryScope state)
        {
            if (state == null) return exception;
            if (ReferenceEquals(activeEntry, state))
                activeEntry = state.Parent;

            if (state.ManualSlotWrite != null)
            {
                state.ManualSlotWrite.NativeEntryFinalized(exception);
                return exception;
            }

            if (exception != null)
            {
                if (state.WriteGuard != null)
                {
                    state.WriteGuard.NativeEntryFinalized(exception);
                    return null;
                }
                state.Ticket.Fail("The native save entry threw before completion: " + exception.Message);
                // The delayed private entry is outside Start's caller stack. The
                // tracked operation has reported failure and unwound its lease;
                // do not rethrow through Unity's later update/callback pump.
                return null;
            }

            if (state.WriteGuard != null)
            {
                state.WriteGuard.NativeEntryFinalized(null);
                return null;
            }

            state.Ticket.MarkNativeSaveReturned();
            return null;
        }

        internal static void GameSaveToBinaryPrefix(GameSave save)
        {
            if (!SaveCutWriterGate.IsWriterAllowed)
            {
                SaveCutWriterGate.NoteWriterRefused();
                throw new InvalidOperationException(
                    "A coordinated save cut is active; native save serialization is refused.");
            }
            EntryScope scope = activeEntry;
            if (scope?.WriteGuard != null)
            {
                if (!scope.WriteGuard.IsCurrent(scope.WriteGuard.Slot, save,
                        "before GameSave serialization", out string error))
                {
                    scope.WriteGuard.Fail(error);
                    throw new InvalidOperationException(error);
                }
                return;
            }
            if (scope?.Ticket == null || !ReferenceEquals(scope.Ticket.Binding.Save, save))
                return;

            scope.Ticket.BeforeSerialization();
        }

        internal static void GameSavePrepareForSavePrefix(GameSave save)
        {
            if (!SaveCutWriterGate.IsWriterAllowed)
            {
                SaveCutWriterGate.NoteWriterRefused();
                throw new InvalidOperationException(
                    "A coordinated save cut is active; native save capture is refused.");
            }
            EntryScope scope = activeEntry;
            if (scope?.WriteGuard != null)
            {
                if (!scope.WriteGuard.IsCurrent(scope.WriteGuard.Slot, save,
                        "before GameSave capture", out string error))
                {
                    scope.WriteGuard.Fail(error);
                    throw new InvalidOperationException(error);
                }
                return;
            }
            if (scope?.Ticket == null || !ReferenceEquals(scope.Ticket.Binding.Save, save))
                return;

            scope.Ticket.RequireCurrent("before GameSave capture");
        }

        internal static void GameSaveToBinaryPostfix(GameSave save, byte[] result)
        {
            EntryScope scope = activeEntry;
            if (scope?.WriteGuard != null)
            {
                scope.WriteGuard.RecordSerialization(save, result);
                return;
            }
            if (scope?.ManualSlotWrite != null)
            {
                scope.ManualSlotWrite.RecordSerialization(save, result);
                return;
            }
            if (scope?.Ticket == null || !ReferenceEquals(scope.Ticket.Binding.Save, save))
                return;

            scope.Ticket.RecordSerialization(result);
        }

        internal static bool SaveGameDataToSlotPrefix(object[] args,
            out EntryScope state)
        {
            state = null;
            bool tracked = TryFindTrackedSlot(args, out SaveSlotData slot,
                out Ticket ticket);
            if (LocalHostNativeReadCoordinator
                    .IsConversionOnlyOriginalSaveWriteTarget(args))
            {
                const string refusal =
                    "the selected original save is protected during typed conversion";
                if (tracked)
                    ticket.Fail(refusal);
                else if (activeEntry?.WriteGuard != null &&
                    ContainsExactSlot(args, activeEntry.WriteGuard.Slot))
                    activeEntry.WriteGuard.Fail(refusal);
                else if (TryFindAdditionalWriteGuard(args,
                             out _, out INativeSaveWriteGuard protectedGuard))
                    protectedGuard.Fail(refusal);
                else
                    ReportRefusedWrite(refusal);
                return false;
            }

            if (!SaveCutWriterGate.IsWriterAllowed)
            {
                const string refusal =
                    "A coordinated save cut is active; try again when it finishes.";
                SaveCutWriterGate.NoteWriterRefused();
                if (tracked)
                    ticket.Fail(refusal);
                else if (activeEntry?.WriteGuard != null &&
                    ContainsExactSlot(args, activeEntry.WriteGuard.Slot))
                    activeEntry.WriteGuard.Fail(refusal);
                else if (TryFindAdditionalWriteGuard(args,
                             out _, out INativeSaveWriteGuard guard))
                    guard.Fail(refusal);
                else if (activeEntry?.ManualSlotWrite != null)
                {
                    activeEntry.ManualSlotWrite.Fail(refusal);
                    ReportRefusedByCut();
                }
                else if (TryFindNativeSlot(args, out SaveSlotData rejectedSlot) &&
                    TryGetManualSlotIdentity(rejectedSlot.filename_no_extension,
                        out _, out _))
                    CoopMod.Logger.LogWarning(
                        "[ManualSave] Refused a native save data write to a manual slot while a coordinated save cut is active.");
                return false;
            }
            if (!tracked)
            {
                if (activeEntry?.WriteGuard != null &&
                    ContainsExactSlot(args, activeEntry.WriteGuard.Slot))
                {
                    INativeSaveWriteGuard activeGuard = activeEntry.WriteGuard;
                    if (!activeGuard.TryEnterDataWriter(activeGuard.Slot, args,
                            out string activeError))
                    {
                        activeGuard.Fail("The native data writer was refused: " + activeError);
                        return false;
                    }
                    state = new EntryScope(null, activeEntry, activeGuard);
                    activeEntry = state;
                    return true;
                }

                if (TryFindAdditionalWriteGuard(args,
                        out slot, out INativeSaveWriteGuard guard))
                {
                    guard.Fail("The native data writer has no matching delayed save entry.");
                    return false;
                }
                if (activeEntry?.ManualSlotWrite != null)
                {
                    UntrackedManualSlotWrite manualWrite = activeEntry.ManualSlotWrite;
                    if (!manualWrite.TryEnterDataWriter(args, out string dataError))
                    {
                        manualWrite.Fail(dataError);
                        CoopMod.Logger.LogWarning(
                            "[ManualSave] Refused an untracked native data write to a manual slot: " +
                            dataError);
                        ReportRefusedWrite(dataError);
                        return false;
                    }
                    state = new EntryScope(null, activeEntry,
                        manualSlotWrite: manualWrite);
                    activeEntry = state;
                    return true;
                }
                if (TryFindNativeSlot(args, out slot) &&
                    !TryAdoptUntrackedManualSlotClaim(slot, args,
                        out string dataClaimError))
                {
                    CoopMod.Logger.LogWarning(
                        "[ManualSave] Refused an untracked native data write to a manual slot: " +
                        dataClaimError);
                    return false;
                }
                if (activeEntry != null)
                {
                    state = new EntryScope(null, activeEntry);
                    activeEntry = state;
                }
                return true;
            }

            if (!ticket.BeforeDataWrite(slot, args, out string error))
            {
                if (!ticket.IsTerminal)
                    ticket.Fail("The native data write was refused: " + error);
                return false;
            }

            state = new EntryScope(ticket, activeEntry);
            activeEntry = state;
            return true;
        }

        internal static Exception SaveGameDataToSlotFinalizer(
            Exception exception, EntryScope state)
        {
            if (state != null && ReferenceEquals(activeEntry, state))
                activeEntry = state.Parent;
            if (exception != null && state?.Ticket != null)
            {
                state.Ticket.Fail(
                    "The native data writer threw before completion: " + exception.Message);
                return null;
            }
            if (exception != null && state?.WriteGuard != null)
            {
                state.WriteGuard.Fail(
                    "The native data writer threw before completion: " + exception.Message);
                return null;
            }
            if (exception != null && state?.ManualSlotWrite != null)
                state.ManualSlotWrite.Fail(
                    "The untracked native data writer threw before completion: " +
                    exception.GetType().Name);
            return exception;
        }

        internal static void Tick()
        {
            Ticket[] pending;
            lock (Sync)
            {
                pending = new Ticket[ActiveTickets.Count];
                ActiveTickets.CopyTo(pending);
            }

            float now = Time.realtimeSinceStartup;
            foreach (Ticket ticket in pending)
            {
                if (!ticket.Binding.IsPinnedLifetimeCurrent(out string error))
                    ticket.Fail("The pending manual save became stale: " + error);
                else if (now - ticket.StartedAt >= OperationTimeoutSeconds)
                    ticket.Fail("The native save did not complete before its timeout.");
            }
        }

        private static bool TryFindTrackedSlot(object[] args,
            out SaveSlotData slot, out Ticket ticket)
        {
            slot = null;
            ticket = null;
            if (args == null) return false;
            for (int i = 0; i < args.Length; i++)
            {
                SaveSlotData candidate = args[i] as SaveSlotData;
                if (candidate == null || !TryGetTicket(candidate, out Ticket found))
                    continue;
                slot = candidate;
                ticket = found;
                return true;
            }
            return false;
        }

        private static bool TryGetAdditionalWriteGuard(SaveSlotData slot,
            out INativeSaveWriteGuard guard)
        {
            guard = null;
            if (slot == null) return false;
            lock (Sync) return AdditionalWriteGuards.TryGetValue(slot, out guard);
        }

        private static bool TryFindAdditionalWriteGuard(object[] args,
            out SaveSlotData slot, out INativeSaveWriteGuard guard)
        {
            slot = null;
            guard = null;
            if (args == null) return false;
            for (int index = 0; index < args.Length; index++)
            {
                SaveSlotData candidate = args[index] as SaveSlotData;
                if (candidate == null || !TryGetAdditionalWriteGuard(candidate,
                        out INativeSaveWriteGuard found))
                    continue;
                slot = candidate;
                guard = found;
                return true;
            }
            return false;
        }

        private static bool ContainsExactSlot(object[] args, SaveSlotData expected)
        {
            if (args == null || expected == null) return false;
            for (int index = 0; index < args.Length; index++)
                if (ReferenceEquals(args[index], expected)) return true;
            return false;
        }

        private static bool TryFindNativeSlot(object[] args, out SaveSlotData slot)
        {
            slot = null;
            if (args == null) return false;
            for (int index = 0; index < args.Length; index++)
            {
                if (!(args[index] is SaveSlotData candidate)) continue;
                slot = candidate;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Ensures that an explicitly selected untracked manual slot is named
        /// by the persistent claim contract before a native data-only write.
        /// A pre-existing marker means the ID is occupied, not that this call
        /// owns a receipt. Other native namespaces remain untouched.
        /// </summary>
        internal static bool TryAdoptUntrackedManualSlotClaim(SaveSlotData slot,
            object[] args, out string error)
        {
            error = null;
            if (slot == null || !TryGetManualSlotIdentity(
                    slot.filename_no_extension, out string prefix, out int number))
                return true;

            string filename = slot.filename_no_extension;
            GameSave linkedSave = slot.linked_save;
            GameSave argumentSave = UntrackedManualSlotWrite.FindNativeSave(args);
            if (!ContainsExactSlot(args, slot) ||
                !ContainsCapturedNativeSave(args, argumentSave))
            {
                error = "the data writer changed the explicitly selected slot or GameSave";
                return false;
            }
            if (!TryReadStableNativeFolder(out string folder, out error)) return false;
            if (!IsUntrackedManualTargetCurrent(slot, filename, linkedSave,
                    argumentSave, args))
            {
                error = "the selected manual slot or GameSave changed during native-folder lookup";
                return false;
            }
            try
            {
                if (!Directory.Exists(folder))
                {
                    error = "the native save folder is unavailable";
                    return false;
                }
                ExclusiveSaveSlotClaim.TryClaim(folder, prefix, number, out _);
                return true;
            }
            catch (Exception exception)
            {
                error = "the native save slot claim could not be created: " +
                    exception.GetType().Name;
                return false;
            }
        }

        private static bool TryBeginUntrackedManualSlotWrite(SaveSlotData slot,
            object[] args, ExclusiveSaveSlotClaim.AllocationOffer allocationOffer,
            out UntrackedManualSlotWrite manualWrite, out string error)
        {
            manualWrite = null;
            error = null;
            if (slot == null || !TryGetManualSlotIdentity(
                    slot.filename_no_extension, out string prefix, out int number))
                return true;

            manualWrite = new UntrackedManualSlotWrite(slot, args, prefix, number,
                allocationOffer);
            if (!manualWrite.TryInstallCompletion(args, out error)) return false;
            if (!manualWrite.TryClaimSelectedSlot(out error)) return false;
            return true;
        }

        private static bool TryGetManualSlotIdentity(string name,
            out string prefix, out int number)
        {
            prefix = null;
            number = 0;
            if (ExclusiveSaveSlotClaim.TryReadSlotNumber(name,
                    ManualSaveSlotAllocator.ManualSavePrefix, int.MaxValue,
                    out number))
            {
                prefix = ManualSaveSlotAllocator.ManualSavePrefix;
                return true;
            }
            if (ExclusiveSaveSlotClaim.TryReadSlotNumber(name,
                    ManualSaveSlotAllocator.MultiplayerManualSavePrefix, int.MaxValue,
                    out number))
            {
                prefix = ManualSaveSlotAllocator.MultiplayerManualSavePrefix;
                return true;
            }
            if (ExclusiveSaveSlotClaim.TryReadSlotNumber(name,
                    ExclusiveSaveSlotClaim.CoopSlotNamespace,
                    ExclusiveSaveSlotClaim.MaximumCoopSlotNumber, out number))
            {
                prefix = ExclusiveSaveSlotClaim.CoopSlotNamespace;
                return true;
            }
            return false;
        }

        private static bool TryReadStableNativeFolder(out string folder,
            out string error)
        {
            folder = null;
            error = null;
            try
            {
                string first = PlatformSpecific.GetSaveFolder();
                string second = PlatformSpecific.GetSaveFolder();
                if (string.IsNullOrWhiteSpace(first) ||
                    string.IsNullOrWhiteSpace(second) || !PathEquals(first, second))
                {
                    error = "the native save folder changed during its callback";
                    return false;
                }
                folder = first;
                return true;
            }
            catch (Exception exception)
            {
                error = "the native save folder could not be read: " +
                    exception.GetType().Name;
                return false;
            }
        }

        private static bool IsUntrackedManualTargetCurrent(SaveSlotData slot,
            string filename, GameSave linkedSave, GameSave argumentSave,
            object[] args) =>
            ContainsExactSlot(args, slot) &&
            string.Equals(slot?.filename_no_extension, filename, StringComparison.Ordinal) &&
            ReferenceEquals(slot?.linked_save, linkedSave) &&
            ContainsCapturedNativeSave(args, argumentSave);

        private static bool ContainsCapturedNativeSave(object[] args,
            GameSave capturedSave)
        {
            if (args == null) return false;
            bool found = false;
            for (int index = 0; index < args.Length; index++)
            {
                if (!(args[index] is GameSave save)) continue;
                found = true;
                if (!ReferenceEquals(save, capturedSave)) return false;
            }
            return found == (capturedSave != null);
        }

        private static bool PathEquals(string left, string right)
        {
            try
            {
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(Path.GetFullPath(left).TrimEnd(
                        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar), comparison);
            }
            catch (Exception) { return false; }
        }

        // A host checkpoint hold tells the player through NoteWriterRefused; a plain
        // cut has no notice of its own, so its untracked refusals say so here.
        private static void ReportRefusedByCut()
        {
            if (!SaveCutWriterGate.IsCheckpointHeld)
                ReportRefusedWrite("a coordinated save cut is active");
        }

        /// <summary>
        /// The game's own failure signal for a refused native writer is the null
        /// completion; this adds the chat line that says why. It never throws.
        /// </summary>
        private static void ReportRefusedWrite(string reason)
        {
            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] The save was not written: " +
                    (string.IsNullOrEmpty(reason) ? "the save was refused" : reason) +
                    ". Try saving again.");
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning(
                    "[ManualSave] Could not show the save refusal: " +
                    exception.GetType().Name);
            }
        }

        internal sealed class UntrackedManualSlotWrite
        {
            // A re-serialization of the same GameSave inside one data writer is
            // tolerated, but a runaway caller does not grow this list without bound.
            private const int MaximumRecordedSerializations = 4;

            private readonly SaveSlotData slot;
            private readonly string filename;
            private readonly GameSave linkedSave;
            private readonly GameSave argumentSave;
            private readonly string prefix;
            private readonly int number;
            private readonly ExclusiveSaveSlotClaim.AllocationOffer offer;
            private readonly object serializationSync = new object();
            private readonly List<KeyValuePair<long, byte[]>> serializations =
                new List<KeyValuePair<long, byte[]>>();
            private PlatformSpecific.OnSaveCompleteDelegate completion;
            private string folder;
            // The receipt this write holds for its slot: the claim the native
            // allocator made for this attempt, or the claim this write created
            // itself. A slot whose earlier marker was left by a previous owner is
            // only occupied: the write holds no receipt and has none to lose.
            private ExclusiveSaveSlotClaim.Receipt custody;
            // The authenticated attempt the allocator's writer is pinned to, when one
            // can be captured on the allocator's own call stack. A new game that has no
            // resolvable local actor yet has none to pin and relies on the receipt and
            // the multiplayer save context alone.
            private ManualSaveOperationBinding attempt;
            private int callbackStarted;
            private int failed;
            private int dataWriterStarted;

            internal UntrackedManualSlotWrite(SaveSlotData slot, object[] args,
                string prefix, int number,
                ExclusiveSaveSlotClaim.AllocationOffer allocationOffer = null)
            {
                this.slot = slot;
                filename = slot.filename_no_extension;
                linkedSave = slot.linked_save;
                argumentSave = FindNativeSave(args);
                this.prefix = prefix;
                this.number = number;
                offer = allocationOffer;
            }

            internal bool TryInstallCompletion(object[] args, out string error)
            {
                error = null;
                if (!IsUntrackedManualTargetCurrent(slot, filename, linkedSave,
                        argumentSave, args))
                {
                    error = "the native entry did not retain its exact selected slot and GameSave";
                    return false;
                }
                if (args == null)
                {
                    error = "the native entry has no completion callback list";
                    return false;
                }
                for (int index = 0; index < args.Length; index++)
                {
                    if (!(args[index] is PlatformSpecific.OnSaveCompleteDelegate callback))
                        continue;
                    completion = callback;
                    args[index] = new PlatformSpecific.OnSaveCompleteDelegate(
                        CompleteNativeCallback);
                    return true;
                }
                error = "the native entry has no save completion callback";
                return false;
            }

            internal bool TryClaimSelectedSlot(out string error)
            {
                error = null;
                if (!TryReadStableNativeFolder(out string selectedFolder, out error))
                    return false;
                if (!IsUntrackedManualTargetCurrent(slot, filename, linkedSave,
                        argumentSave, new object[] { slot, argumentSave }))
                {
                    error = "the selected slot or GameSave changed during native-folder lookup";
                    return false;
                }
                try
                {
                    if (!Directory.Exists(selectedFolder))
                    {
                        error = "the native save folder is unavailable";
                        return false;
                    }

                    if (offer != null && offer.IsFor(filename, prefix, number))
                    {
                        // The native allocator claimed exactly this name for this
                        // attempt moments ago. The name alone proves nothing: the
                        // receipt must still be held in this folder, in the same
                        // multiplayer save context, before it is accepted.
                        if (!PathEquals(offer.Folder, selectedFolder))
                        {
                            error = "the native allocator claimed the slot in another save folder";
                            return false;
                        }
                        if (offer.MultiplayerSaveMode != MainMenuPatches.IsMultiplayerSaveMode ||
                            offer.MultiplayerSaveContext !=
                                MainMenuPatches.IsMultiplayerSaveContextActive())
                        {
                            error = "the multiplayer save context changed after the native allocator claimed the slot";
                            return false;
                        }
                        if (!offer.IsHeld(selectedFolder))
                        {
                            error = "the native allocator's claim on the slot is no longer held";
                            return false;
                        }
                        custody = offer.Claim;
                        attempt = TryCaptureAttempt();
                    }
                    else
                    {
                        // Claimed returns a receipt for this operation. AlreadyClaimed
                        // means an earlier owner left the marker: it occupies the slot
                        // for an explicitly selected legacy overwrite but never grants
                        // this write ownership.
                        ExclusiveSaveSlotClaim.Result claimResult =
                            ExclusiveSaveSlotClaim.TryClaim(selectedFolder, prefix,
                                number, out ExclusiveSaveSlotClaim.Receipt claimed);
                        if (claimResult == ExclusiveSaveSlotClaim.Result.Claimed)
                            custody = claimed;
                    }
                    folder = selectedFolder;
                    if (!IsUntrackedManualTargetCurrent(slot, filename, linkedSave,
                            argumentSave, new object[] { slot, argumentSave }))
                    {
                        error = "the selected slot or GameSave changed after its claim";
                        return false;
                    }
                    return true;
                }
                catch (Exception exception)
                {
                    error = "the native save slot claim could not be created: " +
                        exception.GetType().Name;
                    return false;
                }
            }

            internal bool TryEnterDataWriter(object[] args, out string error)
            {
                error = null;
                if (Volatile.Read(ref failed) != 0 ||
                    Interlocked.CompareExchange(ref dataWriterStarted, 1, 0) != 0)
                {
                    error = "the exact untracked manual save entry is missing or already wrote data";
                    return false;
                }
                if (!IsUntrackedManualTargetCurrent(slot, filename, linkedSave,
                        argumentSave, args) ||
                    argumentSave != null && !ContainsExactSave(args, argumentSave))
                {
                    error = "the native data writer changed the exact slot or GameSave";
                    return false;
                }
                if (!TryReadStableNativeFolder(out string currentFolder, out error))
                    return false;
                if (!PathEquals(folder, currentFolder) ||
                    !IsUntrackedManualTargetCurrent(slot, filename, linkedSave,
                        argumentSave, args) ||
                    argumentSave != null && !ContainsExactSave(args, argumentSave))
                {
                    error = "the native save folder, slot name or GameSave changed before data write";
                    return false;
                }
                if (!IsCustodyCurrent(currentFolder))
                {
                    error = "the slot's claim receipt was lost before the data write";
                    return false;
                }
                if (!IsAttemptCurrent(out error)) return false;
                return true;
            }

            private static ManualSaveOperationBinding TryCaptureAttempt()
            {
                try
                {
                    return ManualSaveOperationBinding.TryCapture(null, false,
                        out ManualSaveOperationBinding captured, out _) ? captured : null;
                }
                catch (Exception)
                {
                    return null;
                }
            }

            private bool IsAttemptCurrent(out string error)
            {
                error = null;
                if (attempt == null || attempt.IsCurrent(out string reason)) return true;
                error = "the authenticated save attempt is no longer current: " + reason;
                return false;
            }

            /// <summary>
            /// Re-proves the receipt this write holds, and the save context the
            /// native allocator bound it to. A write that holds no receipt has
            /// nothing to lose here.
            /// </summary>
            private bool IsCustodyCurrent(string currentFolder)
            {
                if (custody == null) return true;
                if (!ExclusiveSaveSlotClaim.IsHeld(custody, currentFolder, prefix, number))
                    return false;
                return offer == null || !ReferenceEquals(offer.Claim, custody) ||
                    offer.MultiplayerSaveMode == MainMenuPatches.IsMultiplayerSaveMode &&
                    offer.MultiplayerSaveContext ==
                        MainMenuPatches.IsMultiplayerSaveContextActive();
            }

            /// <summary>
            /// Records one serialization of the exact GameSave this write was
            /// entered with, while its data writer runs. The completion callback is
            /// only the game saying it finished (it is also invoked after a caught
            /// disk error), so success needs these bytes to be the ones on disk.
            /// </summary>
            internal void RecordSerialization(GameSave save, byte[] bytes)
            {
                if (bytes == null || bytes.Length == 0 ||
                    !ReferenceEquals(save, argumentSave) || argumentSave == null ||
                    Volatile.Read(ref dataWriterStarted) == 0)
                    return;
                byte[] digest;
                using (SHA256 sha = SHA256.Create()) digest = sha.ComputeHash(bytes);
                lock (serializationSync)
                {
                    if (serializations.Count < MaximumRecordedSerializations)
                        serializations.Add(new KeyValuePair<long, byte[]>(
                            bytes.LongLength, digest));
                }
            }

            private bool VerifyNativeOutput(string currentFolder, out string error)
            {
                error = null;
                KeyValuePair<long, byte[]>[] recorded;
                lock (serializationSync) recorded = serializations.ToArray();
                if (recorded.Length == 0)
                {
                    error = "the native writer finished without serializing the game";
                    return false;
                }
                try
                {
                    string dataPath = Path.Combine(currentFolder, filename + ".dat");
                    var dataInfo = new FileInfo(dataPath);
                    if (!dataInfo.Exists || dataInfo.Length <= 0)
                    {
                        error = "the native .dat file is missing or empty";
                        return false;
                    }
                    bool lengthMatches = false;
                    foreach (KeyValuePair<long, byte[]> entry in recorded)
                        if (entry.Key == dataInfo.Length) lengthMatches = true;
                    if (!lengthMatches)
                    {
                        error = "the native .dat file does not have the serialized length";
                        return false;
                    }
                    byte[] actualDigest;
                    using (var stream = new FileStream(dataPath, FileMode.Open,
                        FileAccess.Read, FileShare.Read))
                    using (SHA256 sha = SHA256.Create())
                        actualDigest = sha.ComputeHash(stream);
                    bool digestMatches = false;
                    foreach (KeyValuePair<long, byte[]> entry in recorded)
                        if (entry.Key == dataInfo.Length &&
                            FixedTimeEquals(entry.Value, actualDigest))
                            digestMatches = true;
                    if (!digestMatches)
                    {
                        error = "the native .dat file does not hold the serialized game bytes";
                        return false;
                    }

                    string infoPath = Path.Combine(currentFolder, filename + ".info");
                    if (!File.Exists(infoPath) || new FileInfo(infoPath).Length <= 0)
                    {
                        error = "the native .info file is missing or empty";
                        return false;
                    }
                    // The metadata is the native writer's own text of this slot. Its
                    // fields are not compared with the in-memory slot: the native
                    // serializer writes an unset string as empty and rounds floats,
                    // so a field comparison could refuse a good save.
                    if (SaveSlotData.FromJSON(File.ReadAllText(infoPath)) == null)
                    {
                        error = "the native .info file cannot be read back";
                        return false;
                    }
                    return true;
                }
                catch (Exception exception)
                {
                    error = "the native save files could not be verified: " +
                        exception.GetType().Name;
                    return false;
                }
            }

            private static bool FixedTimeEquals(byte[] left, byte[] right)
            {
                if (left == null || right == null || left.Length != right.Length) return false;
                int difference = 0;
                for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
                return difference == 0;
            }

            internal void NativeEntryFinalized(Exception exception)
            {
                if (exception != null)
                    Fail("the untracked native save entry failed: " +
                        exception.GetType().Name);
                else if (Volatile.Read(ref failed) != 0)
                    CompleteFailureCallback();
            }

            internal void Fail(string error)
            {
                Interlocked.Exchange(ref failed, 1);
                CompleteFailureCallback();
            }

            private void CompleteFailureCallback()
            {
                if (Interlocked.CompareExchange(ref callbackStarted, 1, 0) != 0)
                    return;
                try { completion?.Invoke(null); }
                catch (Exception exception)
                {
                    CoopMod.Logger.LogWarning(
                        "[ManualSave] Failure callback threw: " + exception.GetType().Name);
                }
            }

            private void CompleteNativeCallback(SaveSlotData completedSlot)
            {
                if (Interlocked.CompareExchange(ref callbackStarted, 1, 0) != 0)
                    return;
                string refusal = null;
                bool current = completedSlot != null && ReferenceEquals(completedSlot, slot) &&
                    Volatile.Read(ref failed) == 0 &&
                    IsUntrackedManualTargetCurrent(slot, filename, linkedSave,
                        argumentSave, new object[] { slot, argumentSave });
                if (current && TryReadStableNativeFolder(out string currentFolder, out _) &&
                    PathEquals(folder, currentFolder))
                {
                    current = IsUntrackedManualTargetCurrent(slot, filename,
                        linkedSave, argumentSave,
                        new object[] { slot, argumentSave });
                    if (current && !IsCustodyCurrent(currentFolder))
                    {
                        current = false;
                        refusal = "the slot's claim receipt was lost before the save completed";
                    }
                    if (current && !IsAttemptCurrent(out refusal))
                        current = false;
                    // A callback is not byte success: the game also invokes it after
                    // a caught disk error. The serialized bytes must be on disk.
                    if (current && !VerifyNativeOutput(currentFolder, out refusal))
                        current = false;
                }
                else
                    current = false;
                if (!current) Interlocked.Exchange(ref failed, 1);
                if (!current && completedSlot != null && refusal != null)
                {
                    CoopMod.Logger.LogWarning(
                        "[ManualSave] The native callback reported success for an untracked manual slot, but it was not verified: " +
                        refusal);
                    ReportRefusedWrite(refusal);
                }
                completion?.Invoke(current ? completedSlot : null);
            }

            internal static GameSave FindNativeSave(object[] args)
            {
                if (args == null) return null;
                for (int index = 0; index < args.Length; index++)
                    if (args[index] is GameSave save) return save;
                return null;
            }

            private static bool ContainsExactSave(object[] args, GameSave expected)
            {
                if (args == null || expected == null) return false;
                for (int index = 0; index < args.Length; index++)
                    if (ReferenceEquals(args[index], expected)) return true;
                return false;
            }
        }

        internal sealed class EntryScope
        {
            internal readonly Ticket Ticket;
            internal readonly INativeSaveWriteGuard WriteGuard;
            internal readonly UntrackedManualSlotWrite ManualSlotWrite;
            internal readonly EntryScope Parent;

            internal EntryScope(Ticket ticket, EntryScope parent,
                INativeSaveWriteGuard writeGuard = null,
                UntrackedManualSlotWrite manualSlotWrite = null)
            {
                Ticket = ticket;
                Parent = parent;
                WriteGuard = writeGuard;
                ManualSlotWrite = manualSlotWrite;
            }
        }

        internal sealed class Ticket
        {
            private readonly ManualSaveOperationBinding binding;
            private readonly SaveSlotData slot;
            private readonly string filename;
            private readonly string expectedName;
            private readonly ManualSavePublication publication;
            private readonly ManualSaveSlotAllocator.Reservation reservation;
            private readonly Action<bool, SaveSlotData, string> onTerminal;
            private readonly object stateSync = new object();
            private ManualSaveIndicatorSync.LocalSaveLease indicatorLease;
            private byte[] serializedDigest;
            private long serializedLength;
            private SaveSlotData callbackSlot;
            private string callbackFailure;
            private int terminal;
            private int entryStarted;
            private int nativeReturned;
            private int callbackSeen;
            private int callbackInvocationStarted;
            private int serializationSeen;
            private int completionStarted;
            private bool notificationIntentRecorded;
            private bool notificationIntentConsumed;
            private bool notificationIntentInvalid;
            private bool notificationProfile;
            private bool notificationTransferSucceeded;

            internal Ticket(ManualSaveOperationBinding binding, SaveSlotData slot,
                string filename, string expectedName, ManualSavePublication publication,
                Action<bool, SaveSlotData, string> onTerminal, float startedAt,
                ManualSaveSlotAllocator.Reservation reservation)
            {
                // A reservation made for another attempt, or for another name, never
                // backs this ticket: matching names alone do not prove ownership.
                if (reservation == null || !ReferenceEquals(reservation.Attempt, binding) ||
                    !string.Equals(reservation.Filename, filename, StringComparison.Ordinal))
                    throw new ArgumentException(
                        "The slot reservation was not made for this save attempt.",
                        nameof(reservation));
                this.reservation = reservation;
                this.binding = binding;
                this.slot = slot;
                this.filename = filename;
                this.expectedName = expectedName;
                this.publication = publication;
                this.onTerminal = onTerminal;
                StartedAt = startedAt;
            }

            internal ManualSaveOperationBinding Binding => binding;
            internal float StartedAt { get; }
            internal bool IsTerminal => Volatile.Read(ref terminal) != 0;

            internal void SetIndicatorLease(ManualSaveIndicatorSync.LocalSaveLease lease)
            {
                indicatorLease = lease;
            }

            internal bool BeforeSlotPrepare(out string error)
            {
                if (IsTerminal)
                {
                    error = "The reserved operation has already ended.";
                    return false;
                }
                if (!binding.IsCurrent(out error))
                {
                    Fail("The save was refused before slot preparation: " + error);
                    return false;
                }
                error = null;
                return true;
            }

            internal void RequireCurrent(string stage)
            {
                if (!binding.IsCurrent(out string error))
                    throw new InvalidOperationException("The save was refused " + stage + ": " + error);
            }

            internal void ApplyManualName()
            {
                if (IsTerminal) return;
                if (!binding.IsCurrent(out string error))
                {
                    Fail("The save was refused while preparing metadata: " + error);
                    throw new InvalidOperationException(error);
                }
                if (!string.Equals(slot.filename_no_extension, filename, StringComparison.Ordinal))
                {
                    Fail("The native slot filename changed during preparation.");
                    throw new InvalidOperationException("The reserved native slot filename changed.");
                }
                slot.real_time = expectedName;
                slot.linked_save = binding.Save;
            }

            internal bool TryEnterNativeSave(SaveSlotData candidate, object[] args,
                out string error)
            {
                error = null;
                if (IsTerminal)
                {
                    error = "This exact slot operation is already terminal.";
                    return false;
                }
                if (Interlocked.CompareExchange(ref entryStarted, 1, 0) != 0)
                {
                    error = "A duplicate or reentrant native entry used the same slot instance.";
                    Fail(error);
                    return false;
                }
                if (!ReferenceEquals(candidate, slot) ||
                    !string.Equals(candidate?.filename_no_extension, filename, StringComparison.Ordinal) ||
                    !ReferenceEquals(candidate.linked_save, binding.Save) ||
                    !ContainsExactSave(args))
                {
                    error = "The native entry did not receive the captured slot and GameSave.";
                    return false;
                }
                if (!binding.IsCurrent(out error)) return false;
                if (!HasClosedReservation())
                {
                    error = "The manual slot reservation is missing, still open, or no longer this operation's own claim.";
                    return false;
                }
                if (!publication.HasValidPendingMarker())
                {
                    error = "The pending publication marker is missing, locked, replaced, or corrupt.";
                    return false;
                }
                return RequireTargetUnwritten("before native .info write", false, out error);
            }

            internal bool WrapNativeCompletion(object[] args, out string error)
            {
                error = null;
                if (args == null)
                {
                    error = "The native save entry has no callback argument list.";
                    return false;
                }
                for (int i = 0; i < args.Length; i++)
                {
                    PlatformSpecific.OnSaveCompleteDelegate callback =
                        args[i] as PlatformSpecific.OnSaveCompleteDelegate;
                    if (callback == null) continue;

                    args[i] = new PlatformSpecific.OnSaveCompleteDelegate(savedSlot =>
                    {
                        if (IsTerminal) return;
                        if (Interlocked.CompareExchange(ref callbackInvocationStarted, 1, 0) != 0)
                        {
                            RecordCallbackFailure("The native save invoked its completion callback more than once.");
                            return;
                        }
                        if (!binding.IsCurrent(out string currentError))
                        {
                            RecordCallbackFailure(
                                "The save session changed before native completion: " + currentError);
                            return;
                        }
                        if (savedSlot != null && !ReferenceEquals(savedSlot, slot))
                        {
                            RecordCallbackFailure(
                                "The native save callback returned a different slot instance.");
                            return;
                        }
                        callback(savedSlot);
                    });
                    return true;
                }
                error = "The native save entry has no SaveSlotData completion callback.";
                return false;
            }

            internal bool BeforeDataWrite(SaveSlotData candidate, object[] args,
                out string error)
            {
                error = null;
                if (IsTerminal || Volatile.Read(ref entryStarted) == 0 ||
                    !ReferenceEquals(activeEntry?.Ticket, this))
                {
                    error = "The native data write has no active reserved operation.";
                    return false;
                }
                if (!ReferenceEquals(candidate, slot) ||
                    !string.Equals(candidate?.filename_no_extension, filename, StringComparison.Ordinal) ||
                    !ReferenceEquals(candidate.linked_save, binding.Save) ||
                    !ContainsCapturedSaveIfPresent(args))
                {
                    error = "The native data writer changed the captured slot or GameSave.";
                    return false;
                }
                if (!binding.IsCurrent(out error)) return false;
                if (!HasClosedReservation())
                {
                    error = "The manual slot reservation was lost before the native data write.";
                    return false;
                }
                if (!publication.HasValidPendingMarker())
                {
                    error = "The pending publication marker changed before the native data write.";
                    return false;
                }
                if (File.Exists(DataPath + ".new") || File.Exists(DataPath))
                {
                    error = "The reserved data target became occupied before writing.";
                    return false;
                }
                return true;
            }

            internal bool TryAuthorizeHostSaveNotification()
            {
                if (IsTerminal || Volatile.Read(ref entryStarted) == 0 ||
                    !ReferenceEquals(activeEntry?.Ticket, this))
                {
                    return false;
                }
                if (binding.IsCurrent(out string error)) return true;
                Fail("The save session changed after the native data write: " + error);
                return false;
            }

            internal bool RecordHostSaveNotificationIntent(bool notifyProfile,
                bool transferSucceeded)
            {
                lock (stateSync)
                {
                    if (IsTerminal || Volatile.Read(ref entryStarted) == 0 ||
                        Volatile.Read(ref nativeReturned) != 0 ||
                        !ReferenceEquals(activeEntry?.Ticket, this))
                        return false;

                    if (notificationIntentRecorded)
                    {
                        notificationIntentInvalid = true;
                        return false;
                    }

                    notificationIntentRecorded = true;
                    notificationProfile = notifyProfile;
                    notificationTransferSucceeded = transferSucceeded;
                    return true;
                }
            }

            internal bool TryAuthorizeNotificationPublication(out string error)
            {
                lock (stateSync)
                {
                    error = null;
                    if (IsTerminal || Volatile.Read(ref completionStarted) == 0 ||
                        Volatile.Read(ref nativeReturned) == 0 ||
                        Volatile.Read(ref callbackSeen) == 0)
                    {
                        error = "The native save has not reached verified completion.";
                        return false;
                    }
                    if (!HasValidCompletionCallbacks(out error)) return false;
                    if (!binding.IsCurrent(out error)) return false;
                    if (IsTerminal)
                    {
                        error = "The tracked save ended during actor/session validation.";
                        return false;
                    }
                    if (!VerifyNativeOutput(out error)) return false;
                    if (IsTerminal)
                    {
                        error = "The tracked save ended during output validation.";
                        return false;
                    }
                    if (!HasValidCompletionCallbacks(out error)) return false;
                    if (IsTerminal)
                    {
                        error = "The tracked save ended during notification validation.";
                        return false;
                    }
                    return true;
                }
            }

            private bool HasValidCompletionCallbacks(out string error)
            {
                if (!string.IsNullOrEmpty(callbackFailure))
                {
                    error = callbackFailure;
                    return false;
                }
                if (callbackSlot == null || !ReferenceEquals(callbackSlot, slot))
                {
                    error = "The native completion callback no longer identifies the reserved slot.";
                    return false;
                }
                if (notificationIntentInvalid)
                {
                    error = "The tracked save recorded more than one host notification intent.";
                    return false;
                }
                error = null;
                return true;
            }

            internal void BeforeSerialization()
            {
                if (IsTerminal || Volatile.Read(ref entryStarted) == 0)
                    throw new InvalidOperationException("The reserved save is no longer active.");
                RequireCurrent("before GameSave serialization");
                if (Interlocked.CompareExchange(ref serializationSeen, 1, 0) != 0)
                {
                    Fail("The native writer serialized the captured GameSave more than once.");
                    throw new InvalidOperationException("The captured GameSave serialized more than once.");
                }
            }

            internal void RecordSerialization(byte[] result)
            {
                if (IsTerminal)
                    throw new InvalidOperationException(
                        "The reserved manual save ended during serialization.");
                if (result == null || result.Length == 0)
                {
                    Fail("The native GameSave serializer returned no bytes.");
                    throw new InvalidDataException("The native GameSave serializer returned no bytes.");
                }
                if (!binding.IsCurrent(out string error))
                {
                    Fail("The save session changed during serialization: " + error);
                    throw new InvalidOperationException(error);
                }

                using (SHA256 sha = SHA256.Create())
                {
                    serializedDigest = sha.ComputeHash(result);
                }
                serializedLength = result.LongLength;
            }

            internal void RecordNativeCallback(SaveSlotData savedSlot)
            {
                if (savedSlot == null)
                {
                    Fail("The native save callback reported failure.");
                    return;
                }
                if (!ReferenceEquals(savedSlot, slot))
                {
                    Fail("The native save callback returned a different slot instance.");
                    return;
                }

                lock (stateSync)
                {
                    if (IsTerminal) return;
                    if (callbackSeen != 0)
                    {
                        if (callbackFailure == null)
                            callbackFailure = "The native save callback was invoked more than once.";
                        return;
                    }

                    callbackSlot = savedSlot;
                    Volatile.Write(ref callbackSeen, 1);
                }
                if (Volatile.Read(ref nativeReturned) != 0)
                    TryComplete();
            }

            internal void MarkNativeSaveReturned()
            {
                if (IsTerminal || Interlocked.CompareExchange(ref nativeReturned, 1, 0) != 0)
                    return;
                TryComplete();
            }

            private void RecordCallbackFailure(string error)
            {
                Interlocked.CompareExchange(ref callbackSeen, 1, 0);
                lock (stateSync)
                {
                    if (callbackFailure == null)
                        callbackFailure = error;
                }
                if (Volatile.Read(ref nativeReturned) != 0)
                    TryComplete();
            }

            internal void Fail(string error)
            {
                lock (stateSync)
                {
                    if (Interlocked.CompareExchange(ref terminal, 1, 0) != 0) return;
                }
                Finish(false, null, string.IsNullOrEmpty(error) ? "The native save failed." : error);
            }

            private void TryComplete()
            {
                if (IsTerminal || Volatile.Read(ref nativeReturned) == 0 ||
                    Volatile.Read(ref callbackSeen) == 0)
                    return;

                if (Interlocked.CompareExchange(ref completionStarted, 1, 0) != 0)
                    return;

                string error;
                SaveSlotData published = null;
                bool notifyProfile = false;
                bool transferSucceeded = false;
                bool hasNotificationIntent = false;
                lock (stateSync)
                {
                    if (IsTerminal) return;
                    if (!string.IsNullOrEmpty(callbackFailure))
                        error = callbackFailure;
                    else if (notificationIntentInvalid)
                        error = "The tracked save recorded more than one host notification intent.";
                    else if (callbackSlot == null)
                        error = "The native save callback reported failure.";
                    else if (!ReferenceEquals(callbackSlot, slot))
                        error = "The native completion callback returned a different slot instance.";
                    else if (!binding.IsCurrent(out error))
                    {
                        // The error text is supplied by the binding.
                    }
                    else if (!VerifyNativeOutput(out error))
                    {
                        // The output validator supplies the failure.
                    }
                    else
                    {
                        try
                        {
                            published = CloneSlot(slot);
                            hasNotificationIntent = notificationIntentRecorded;
                            if (notificationIntentRecorded && notificationIntentConsumed)
                            {
                                published = null;
                                error = "The tracked host notification intent was already consumed.";
                            }
                            else
                            {
                                notificationIntentConsumed = notificationIntentRecorded;
                                notifyProfile = notificationProfile;
                                transferSucceeded = notificationTransferSucceeded;
                                error = null;
                            }
                        }
                        catch (Exception ex)
                        {
                            error = "The verified slot metadata could not be published: " + ex.Message;
                        }
                    }
                }

                if (published == null)
                {
                    Fail("The native save was not verified: " + error);
                    return;
                }

                if (hasNotificationIntent &&
                    !SaveSystemPatches.PublishTrackedHostSaveNotifications(
                        slot, notifyProfile, transferSucceeded, out error))
                {
                    Fail("The host save notification was withheld: " + error);
                    return;
                }

                if (!TryAuthorizeNotificationPublication(out error))
                {
                    Fail("The native save changed before terminal success: " + error);
                    return;
                }

                bool succeeded = false;
                string publicationError = null;
                lock (stateSync)
                {
                    if (IsTerminal) return;
                    if (!TryAuthorizeNotificationPublication(out publicationError))
                    {
                        // Recheck authority, callback, and native output at the
                        // exact completion-receipt publication boundary.
                    }
                    else if (!publication.TryPublishCompletion(out publicationError))
                    {
                        // A partial temp or other failed sidecar stays in place;
                        // discovery continues to hide this reserved slot.
                    }
                    else
                    {
                        succeeded = Interlocked.CompareExchange(ref terminal, 1, 0) == 0;
                    }
                }

                if (succeeded)
                    Finish(true, published, null);
                else if (!IsTerminal)
                    Fail("The native save completion receipt was withheld: " +
                        (string.IsNullOrEmpty(publicationError)
                            ? "the tracked operation ended during receipt publication."
                            : publicationError));
            }

            private bool VerifyNativeOutput(out string error)
            {
                error = null;
                if (serializedDigest == null || serializedLength <= 0 ||
                    Volatile.Read(ref serializationSeen) != 1)
                {
                    error = "The exact GameSave serialization was not captured.";
                    return false;
                }
                if (!binding.IsCurrent(out error)) return false;
                if (!HasClosedReservation())
                {
                    error = "The reservation marker disappeared or became open.";
                    return false;
                }
                if (!publication.HasValidPendingMarker())
                {
                    error = "The pending publication marker changed before native output verification.";
                    return false;
                }

                try
                {
                    var dataInfo = new FileInfo(DataPath);
                    if (!dataInfo.Exists || dataInfo.Length <= 0 || dataInfo.Length != serializedLength)
                    {
                        error = "The native .dat file is missing, empty, or has a different length.";
                        return false;
                    }

                    byte[] actualDigest;
                    using (FileStream stream = new FileStream(DataPath, FileMode.Open,
                        FileAccess.Read, FileShare.Read))
                    using (SHA256 sha = SHA256.Create())
                    {
                        actualDigest = sha.ComputeHash(stream);
                    }
                    if (!FixedTimeEquals(serializedDigest, actualDigest))
                    {
                        error = "The native .dat does not match the captured GameSave bytes.";
                        return false;
                    }

                    if (!File.Exists(InfoPath) || new FileInfo(InfoPath).Length <= 0)
                    {
                        error = "The native .info file is missing or empty.";
                        return false;
                    }

                    SaveSlotData metadata = SaveSlotData.FromJSON(File.ReadAllText(InfoPath));
                    if (metadata == null ||
                        !string.Equals(metadata.real_time, expectedName, StringComparison.Ordinal) ||
                        float.IsNaN(metadata.game_time) || float.IsInfinity(metadata.game_time) ||
                        float.IsNaN(slot.game_time) || float.IsInfinity(slot.game_time) ||
                        Math.Abs(metadata.game_time - slot.game_time) > 0.001f ||
                        !string.Equals(slot.filename_no_extension, filename, StringComparison.Ordinal) ||
                        !ReferenceEquals(slot.linked_save, binding.Save))
                    {
                        error = "The native .info metadata is invalid or does not match the reserved slot and name.";
                        return false;
                    }

                    if (!binding.IsCurrent(out error)) return false;
                    return true;
                }
                catch (Exception ex)
                {
                    error = "Could not verify the native save files: " + ex.Message;
                    return false;
                }
            }

            private bool RequireTargetUnwritten(string stage, bool allowInfo, out string error)
            {
                error = null;
                if (!HasClosedReservation())
                {
                    error = "The manual slot reservation is missing or still open.";
                    return false;
                }
                if ((!allowInfo && File.Exists(InfoPath)) || File.Exists(DataPath) || File.Exists(DataPath + ".new"))
                {
                    error = "The reserved native save target is already occupied.";
                    return false;
                }
                return true;
            }

            internal void RequireTargetUnwritten(string stage, bool allowInfo)
            {
                if (!RequireTargetUnwritten(stage, allowInfo, out string error))
                    throw new IOException("The save was refused " + stage + ": " + error);
            }

            internal void RequirePublicationPending(string stage)
            {
                if (!publication.HasValidPendingMarker())
                    throw new IOException("The save was refused " + stage +
                        ": the pending publication marker is missing, locked, replaced, or corrupt.");
            }

            private bool HasClosedReservation()
            {
                // The reservation is this operation's own claim: the marker must still
                // carry the owner token the allocator wrote, not merely exist.
                if (!reservation.IsHeld(binding.SaveFolder)) return false;
                string marker = Path.Combine(binding.SaveFolder,
                    filename + ".gyk-coop-reservation");
                if (!File.Exists(marker)) return false;
                try
                {
                    using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
            }

            private bool ContainsExactSave(object[] args)
            {
                if (args == null) return false;
                foreach (object arg in args)
                    if (ReferenceEquals(arg, binding.Save)) return true;
                return false;
            }

            private bool ContainsCapturedSaveIfPresent(object[] args)
            {
                if (args == null) return true;
                foreach (object arg in args)
                {
                    if (!(arg is GameSave)) continue;
                    if (!ReferenceEquals(arg, binding.Save)) return false;
                }
                return true;
            }

            private string InfoPath => Path.Combine(binding.SaveFolder, filename + ".info");
            private string DataPath => Path.Combine(binding.SaveFolder, filename + ".dat");

            private void Finish(bool succeeded, SaveSlotData published, string error)
            {
                lock (Sync) ActiveTickets.Remove(this);
                try
                {
                    bool allowCurrentUiEffects;
                    try { allowCurrentUiEffects = binding.IsGameplayLifetimeCurrent(); }
                    catch { allowCurrentUiEffects = false; }
                    ManualSaveIndicatorSync.EndTrackedLocal(
                        indicatorLease, allowCurrentUiEffects);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[ManualSave] Indicator cleanup failed after the native operation ended: " + ex.Message);
                }
                try
                {
                    onTerminal(succeeded, published, error);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogError(
                        "[ManualSave] Completion callback failed after the native operation ended: " + ex.Message);
                }
            }

            private static SaveSlotData CloneSlot(SaveSlotData source)
            {
                MethodInfo clone = typeof(SaveSlotData).GetMethod("MemberwiseClone",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (clone == null)
                    throw new InvalidOperationException("SaveSlotData cannot be copied safely.");
                return (SaveSlotData)clone.Invoke(source, null);
            }

            private static bool FixedTimeEquals(byte[] left, byte[] right)
            {
                if (left == null || right == null || left.Length != right.Length) return false;
                int difference = 0;
                for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
                return difference == 0;
            }
        }
    }
}
