using System;
using System.Security.Cryptography;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class LocalHostNativeReadCoordinator
    {
        private sealed class PostDecodeSource
        {
            internal readonly LocalHostNativeReadClaim Claim;
            internal readonly GameSave Decoded;
            internal readonly byte[] InputBytes;
            internal readonly byte[] SourceBytes;
            internal readonly byte[] SourceDigest;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly object Cycle;
            internal readonly NativeReceivedSaveMapTimerContract Contract;
            internal readonly PlatformSpecific.OnGameLoadedDelegate Completion;
            internal readonly MainGame Game;
            internal readonly SaveSlotData Slot;
            internal readonly GameSave PriorSave;
            internal readonly SaveSlotData PriorSaveSlot;
            internal readonly GameSave PriorLinkedSave;
            internal readonly object PriorWorldRoot;
            internal readonly float FirstTimerDeadline;
            internal CheckpointNativeMaterializationReadSource NativeReadSource;
            internal PostDecodeSource PreviousSource;
            internal ActiveTypedWorldCustody PreviousActiveTypedWorld;
            internal GameSave PreviousRequiredRouteSave;
            internal int InstalledTransition;
            internal int TypedCheckpointRequired;
            internal object RestoredWorldRoot;
            internal TypedCheckpointCustody TypedCheckpoint;
            internal object ActiveTypedWorldCustody;

            private PostDecodeSource(LocalHostNativeReadClaim claim, byte[] bytes,
                GameSave decoded, NativeReceivedSaveMapTimerContract contract,
                PlatformSpecific.OnGameLoadedDelegate completion, object cycle,
                CheckpointNativeMaterializationReadSource nativeReadSource)
            {
                Claim = claim;
                Decoded = decoded;
                InputBytes = bytes;
                SourceBytes = (byte[])bytes.Clone();
                using (SHA256 sha = SHA256.Create())
                    SourceDigest = sha.ComputeHash(SourceBytes);
                Session = claim.Session;
                Attempt = claim.Attempt;
                Cycle = cycle;
                Contract = contract;
                Completion = completion;
                NativeReadSource = nativeReadSource;
                Game = claim.Game;
                Slot = claim.Slot;
                PriorSave = claim.PriorSave;
                PriorSaveSlot = claim.PriorSaveSlot;
                PriorLinkedSave = claim.PriorLinkedSave;
                PriorWorldRoot = claim.PriorWorldRoot;
                FirstTimerDeadline = Time.realtimeSinceStartup + TimeoutSeconds;
            }

            internal static bool TryCreate(LocalHostNativeReadClaim claim,
                byte[] bytes, GameSave decoded,
                NativeReceivedSaveMapTimerContract contract,
                PlatformSpecific.OnGameLoadedDelegate completion,
                CheckpointNativeMaterializationReadSource nativeReadSource,
                out PostDecodeSource source)
            {
                source = null;
                GameLoadSync loadSync = claim?.LoadSync;
                WorldEntryLoadAttempt attempt = claim?.Attempt;
                object cycle = loadSync?.CurrentWorldEntryCycle;
                if (claim == null || bytes == null || decoded == null ||
                    contract?.Supported != true || !contract.IsInitialClosureCurrent() ||
                    completion == null || attempt == null || cycle == null ||
                    claim.Session == null || claim.Transport == null ||
                    !attempt.MatchesSession(claim.Session) ||
                    !ReferenceEquals(claim.Transport.WorldEntryAdmissionSession,
                        claim.Session) ||
                    !ReferenceEquals(claim.Transport.ActiveWorldEntryAttempt, attempt) ||
                    !claim.Transport.IsCurrentWorldEntryAttempt(attempt) ||
                    !IsCurrentNativeReadCycleOwner(claim, cycle, attempt) ||
                    !claim.IsCurrent())
                    return false;

                var candidate = new PostDecodeSource(claim, bytes, decoded,
                    contract, completion, cycle, nativeReadSource);
                if (!candidate.IsSessionAttemptCurrent() ||
                    !candidate.IsOriginalRootsCurrent())
                    return false;
                source = candidate;
                return true;
            }

            internal bool IsSessionAttemptCurrent()
            {
                GameLoadSync loadSync = Claim.LoadSync;
                SteamP2PManager transport = Claim.Transport;
                if (Session == null || Attempt == null || Cycle == null ||
                    !ReferenceEquals(GameLoadSync.Instance, loadSync) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !ReferenceEquals(transport?.WorldEntryAdmissionSession, Session) ||
                    !ReferenceEquals(transport?.ActiveWorldEntryAttempt, Attempt) ||
                    !Attempt.MatchesSession(Session) ||
                    !IsCurrentNativeReadCycleOwner(Claim, Cycle, Attempt) ||
                    !transport.IsCurrentWorldEntryAttempt(Attempt))
                    return false;
                return ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, Session) &&
                    ReferenceEquals(transport.ActiveWorldEntryAttempt, Attempt) &&
                    IsCurrentNativeReadCycleOwner(Claim, Cycle, Attempt);
            }

            private static bool IsCurrentNativeReadCycleOwner(
                LocalHostNativeReadClaim claim, object cycle,
                WorldEntryLoadAttempt attempt)
            {
                GameLoadSync loadSync = claim?.LoadSync;
                if (loadSync == null || cycle == null || attempt == null)
                    return false;

                // The unpublished lobby conversion read owns a local cycle
                // without entering the multiplayer wait-for-sync phase. Keep
                // ordinary native reads on the stricter authenticated startup
                // phase check, and admit the local cycle only when this exact
                // native read already has its conversion-only selection marker.
                if (LegacyConversionProduction.TryGetCurrentOriginalLoadSelection(
                        claim, out LegacyOriginalLoadSelection selection) &&
                    LegacyConversionProduction.IsConversionOnly(selection))
                    return loadSync.IsCurrentLocalConversionReadOwner(cycle,
                        attempt);

                return loadSync.IsCurrentNativeReadOwner(cycle, attempt);
            }

            internal bool IsOriginalRootsCurrent() =>
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.world_root, PriorWorldRoot) &&
                ReferenceEquals(Game?.save, PriorSave) &&
                ReferenceEquals(Game?.save_slot, PriorSaveSlot) &&
                ReferenceEquals(Slot?.linked_save, PriorLinkedSave) &&
                Claim.LoadingUiRoots?.IsCurrent() == true;

            internal bool HasExactDecodedSaveInstalled() =>
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.save, Decoded) &&
                ReferenceEquals(Game?.save_slot, Slot) &&
                ReferenceEquals(Slot?.linked_save, Decoded) &&
                Claim.LoadingUiRoots?.IsCurrent() == true;

            internal bool TryRecordInstalledTransition()
            {
                if (!IsSessionAttemptCurrent() || !HasExactDecodedSaveInstalled())
                    return false;
                return Interlocked.CompareExchange(ref InstalledTransition, 1, 0) == 0;
            }

            internal bool IsInstalledCurrent(bool requireRestoredRoot)
            {
                if (Volatile.Read(ref InstalledTransition) < 1 ||
                    !IsSessionAttemptCurrent() || !HasExactDecodedSaveInstalled())
                    return false;
                object restored = RestoredWorldRoot;
                return !requireRestoredRoot || restored != null &&
                    ReferenceEquals(Game.world_root, restored);
            }

            internal bool IsActivatedNativeWorldCurrent(
                WorldGenerationNativeRoots roots) => roots != null &&
                IsSessionAttemptCurrent() &&
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.save, Decoded) &&
                ReferenceEquals(Game?.save_slot, Slot) &&
                ReferenceEquals(Slot?.linked_save, Decoded) &&
                roots.IsCurrent() &&
                Claim.Transport.IsActiveWorldGenerationCurrent(Session,
                    Attempt.WorldGenerationId, roots);

            internal bool TryCaptureRestoredRoot()
            {
                if (!IsInstalledCurrent(requireRestoredRoot: false) ||
                    Game.world_root == null)
                    return false;
                object root = Game.world_root;
                if (!IsInstalledCurrent(requireRestoredRoot: false) ||
                    !ReferenceEquals(Game.world_root, root))
                    return false;
                RestoredWorldRoot = root;
                return true;
            }

            internal bool IsSourceCurrent(GameSave exactDecoded) =>
                ReferenceEquals(exactDecoded, Decoded) &&
                ReferenceEquals(ActivePostDecodeSource, this) &&
                IsSessionAttemptCurrent() &&
                (Volatile.Read(ref InstalledTransition) == 0
                    ? IsOriginalRootsCurrent() || IsStagedPublicationCurrent()
                    : HasExactDecodedSaveInstalled()) &&
                (NativeReadSource == null ||
                    NativeReadSource.IsSourceLifetimeCurrent()) &&
                SourceBytes != null && SourceDigest != null &&
                SourceBytes.Length == Claim.FileLength && SourceDigest.Length == 32;

            internal bool IsExactLegacyOriginalSource(
                LocalHostNativeReadClaim expectedClaim,
                byte[] expectedBytes, GameSave expectedDecoded,
                bool verifyExactBytes)
            {
                if (expectedClaim == null || expectedBytes == null ||
                    expectedDecoded == null ||
                    !ReferenceEquals(Claim, expectedClaim) ||
                    !ReferenceEquals(Decoded, expectedDecoded) ||
                    !ReferenceEquals(Session, expectedClaim.Session) ||
                    !ReferenceEquals(Attempt, expectedClaim.Attempt) ||
                    !ReferenceEquals(Game, expectedClaim.Game) ||
                    !ReferenceEquals(Slot, expectedClaim.Slot) ||
                    !ReferenceEquals(InputBytes, expectedBytes) ||
                    expectedClaim.NativeReadReceipt != null ||
                    !expectedClaim.IsBinary ||
                    Volatile.Read(ref InstalledTransition) != 0 ||
                    NativeReadSource != null || TypedCheckpoint != null ||
                    ActiveTypedWorldCustody != null ||
                    ActiveTypedWorld != null ||
                    Volatile.Read(ref TypedCheckpointRequired) != 0 ||
                    ReferenceEquals(typedCheckpointRequiredRouteSave, Decoded) ||
                    SourceBytes == null || SourceBytes.Length != expectedBytes.Length ||
                    SourceBytes.Length != expectedClaim.FileLength ||
                    SourceDigest == null || SourceDigest.Length != 32 ||
                    (verifyExactBytes && (!ByteArraysEqual(SourceBytes, expectedBytes) ||
                        !ByteArraysEqual(SourceDigest, HashSha256(expectedBytes)))) ||
                    !IsSourceCurrent(expectedDecoded))
                    return false;

                // Keep this admission in the pre-map window. The native reader
                // has published only its exact decoded slot roots; the captured
                // vanilla completion callback has not repaired the GameSave yet.
                return Volatile.Read(ref InstalledTransition) == 0 &&
                    (IsOriginalRootsCurrent() || IsStagedPublicationCurrent()) &&
                    ReferenceEquals(Claim.Session, Session) &&
                    ReferenceEquals(Claim.Attempt, Attempt) &&
                    ReferenceEquals(Claim.Game, Game) &&
                    ReferenceEquals(Claim.Slot, Slot);
            }

            internal bool IsCurrentLegacyLobbyReadSource(
                LocalHostNativeReadClaim expectedClaim)
            {
                if (expectedClaim == null || !ReferenceEquals(Claim, expectedClaim) ||
                    !ReferenceEquals(ActivePostDecodeSource, this) ||
                    !ReferenceEquals(Session, expectedClaim.Session) ||
                    !ReferenceEquals(Attempt, expectedClaim.Attempt) ||
                    !ReferenceEquals(Game, expectedClaim.Game) ||
                    !ReferenceEquals(Slot, expectedClaim.Slot) ||
                    expectedClaim.NativeReadReceipt != null ||
                    !expectedClaim.IsBinary ||
                    Volatile.Read(ref InstalledTransition) != 0 ||
                    NativeReadSource != null || TypedCheckpoint != null ||
                    ActiveTypedWorldCustody != null || ActiveTypedWorld != null ||
                    Volatile.Read(ref TypedCheckpointRequired) != 0 ||
                    ReferenceEquals(typedCheckpointRequiredRouteSave, Decoded) ||
                    !IsSessionAttemptCurrent() ||
                    !ReferenceEquals(MainGame.me, Game) ||
                    !ReferenceEquals(Game?.world_root, PriorWorldRoot) ||
                    !IsCapturedOrDecoded(Game?.save, PriorSave, Decoded) ||
                    !IsCapturedOrDecoded(Game?.save_slot, PriorSaveSlot, Slot) ||
                    !IsCapturedOrDecoded(Slot?.linked_save, PriorLinkedSave, Decoded) ||
                    Claim.LoadingUiRoots?.IsCurrent() != true ||
                    SourceBytes == null || SourceBytes.Length != Claim.FileLength ||
                    SourceDigest == null || SourceDigest.Length != 32)
                    return false;

                return ReferenceEquals(ActivePostDecodeSource, this) &&
                    IsSessionAttemptCurrent() &&
                    ReferenceEquals(Game?.world_root, PriorWorldRoot) &&
                    IsCapturedOrDecoded(Game?.save, PriorSave, Decoded) &&
                    IsCapturedOrDecoded(Game?.save_slot, PriorSaveSlot, Slot) &&
                    IsCapturedOrDecoded(Slot?.linked_save, PriorLinkedSave, Decoded) &&
                    Claim.LoadingUiRoots.IsCurrent();
            }

            private static byte[] HashSha256(byte[] bytes)
            {
                using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
            }

            private static bool ByteArraysEqual(byte[] left, byte[] right)
            {
                if (left == null || right == null || left.Length != right.Length)
                    return false;
                int difference = 0;
                for (int index = 0; index < left.Length; index++)
                    difference |= left[index] ^ right[index];
                return difference == 0;
            }

            internal void DisposeNativeReadSource()
            {
                CheckpointNativeMaterializationReadSource owned = NativeReadSource;
                NativeReadSource = null;
                owned?.Dispose();
            }

            internal void DisposePreviousSources()
            {
                PostDecodeSource previous = PreviousSource;
                PreviousSource = null;
                PreviousActiveTypedWorld = null;
                PreviousRequiredRouteSave = null;
                while (previous != null)
                {
                    PostDecodeSource next = previous.PreviousSource;
                    previous.PreviousSource = null;
                    previous.PreviousActiveTypedWorld = null;
                    previous.PreviousRequiredRouteSave = null;
                    previous.DisposeNativeReadSource();
                    previous = next;
                }
            }

            internal bool IsExactNativeSource(GameSave exactDecoded,
                byte[] typedNativeDigest, int typedNativeLength) =>
                IsSourceCurrent(exactDecoded) && typedNativeDigest != null &&
                typedNativeLength == SourceBytes.Length &&
                ConstantTimeEquals(SourceDigest, typedNativeDigest);

            internal bool IsPassivePublicationCustodyCurrent(GameSave exactDecoded,
                TypedCheckpointCustody expectedTypedCheckpoint,
                CheckpointNativeMaterializationReadSource expectedNativeReadSource)
            {
                if (!ReferenceEquals(exactDecoded, Decoded) ||
                    !ReferenceEquals(ActivePostDecodeSource, this) ||
                    !ReferenceEquals(Claim.Session, Session) ||
                    !ReferenceEquals(Claim.Attempt, Attempt) ||
                    !ReferenceEquals(TypedCheckpoint, expectedTypedCheckpoint) ||
                    !ReferenceEquals(NativeReadSource, expectedNativeReadSource))
                    return false;

                CheckpointNativeMaterializationReadReceipt receipt =
                    Claim.NativeReadReceipt;
                if (receipt == null)
                    return expectedNativeReadSource == null &&
                        expectedTypedCheckpoint == null;

                if (expectedNativeReadSource == null ||
                    !ReferenceEquals(expectedNativeReadSource.Receipt, receipt) ||
                    !expectedNativeReadSource.IsSourceLifetimeCurrent())
                    return false;

                CheckpointCommittedSnapshot snapshot =
                    expectedNativeReadSource.SourceSnapshot;
                return expectedTypedCheckpoint != null && snapshot != null &&
                    expectedTypedCheckpoint.IsBoundToSourceLifetime(snapshot,
                        exactDecoded, this) &&
                    expectedTypedCheckpoint.NativeDataByteLength == SourceBytes.Length &&
                    ConstantTimeEquals(SourceDigest,
                        expectedTypedCheckpoint.GetNativeDataDigest());
            }

            private bool IsStagedPublicationCurrent() =>
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.world_root, PriorWorldRoot) &&
                ReferenceEquals(Game?.save, PriorSave) &&
                ReferenceEquals(Game?.save_slot, Slot) &&
                ReferenceEquals(Slot?.linked_save, Decoded) &&
                Claim.LoadingUiRoots?.IsCurrent() == true;

            private static bool ConstantTimeEquals(byte[] left, byte[] right)
            {
                if (left == null || right == null || left.Length != right.Length)
                    return false;
                int difference = 0;
                for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
                return difference == 0;
            }
        }

        private sealed class PostDecodeContinuation
        {
            internal readonly PostDecodeSource Source;
            internal readonly GJTimer.VoidDelegate NativeMapCallback;
            internal GJTimer.VoidDelegate NativeFinalCallback;
            internal GJTimer FirstTimer;
            internal GJTimer FinalTimer;
            internal WorldGenerationNativeRoots ActivatedRoots;
            internal float Deadline;
            internal int Stage; // 1 map pending, 2 map running, 3 final pending, 4 on_loaded running, 5 terminal

            internal PostDecodeContinuation(PostDecodeSource source,
                GJTimer.VoidDelegate nativeMapCallback)
            {
                Source = source;
                NativeMapCallback = nativeMapCallback;
                Deadline = Time.realtimeSinceStartup + TimeoutSeconds;
                Stage = 1;
            }

            internal void InvokeNativeMap()
            {
                RunNativeMap(this);
            }

            internal void InvokeNativeFinal()
            {
                RunNativeFinal(this);
            }
        }

        private sealed class PostDecodeTimerCapture
        {
            internal readonly PostDecodeContinuation Continuation;
            internal readonly bool Final;
            internal PostDecodeTimerCapture(PostDecodeContinuation continuation,
                bool final)
            { Continuation = continuation; Final = final; }
        }

        /// <summary>
        /// The load token is short-lived and cannot remain an authority after
        /// its continuation is retired. This promoted handle instead pins the
        /// exact admitted head and installed world roots. Its hot-path check is
        /// callback-free and does not reopen checkpoint storage.
        /// </summary>
        private sealed class ActiveTypedWorldCustody
        {
            internal readonly PostDecodeSource Source;
            internal readonly TypedCheckpointCustody Head;
            internal readonly WorldGenerationNativeRoots Roots;
            internal readonly SteamP2PManager Transport;
            internal readonly GameSave Decoded;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly ulong GenerationId;

            internal ActiveTypedWorldCustody(PostDecodeSource source,
                TypedCheckpointCustody head, WorldGenerationNativeRoots roots)
            {
                Source = source;
                Head = head;
                Roots = roots;
                Transport = source.Claim.Transport;
                Decoded = source.Decoded;
                Session = source.Session;
                GenerationId = source.Attempt.WorldGenerationId;
            }

            internal bool IsCurrent(GameSave expectedSave,
                TypedCheckpointCustody expectedHead)
            {
                try
                {
                    return expectedSave != null && expectedHead != null &&
                        ReferenceEquals(ActiveTypedWorld, this) &&
                        ReferenceEquals(expectedSave, Decoded) &&
                        ReferenceEquals(expectedHead, Head) &&
                        ReferenceEquals(activePostDecodeSource, Source) &&
                        ReferenceEquals(Source.TypedCheckpoint, Head) &&
                        ReferenceEquals(Source.ActiveTypedWorldCustody, this) &&
                        ReferenceEquals(MainGame.me, Source.Game) &&
                        ReferenceEquals(Source.Game?.save, Decoded) &&
                        ReferenceEquals(Source.Game?.save_slot, Source.Slot) &&
                        ReferenceEquals(Source.Slot?.linked_save, Decoded) &&
                        Head.IsSourceLifetimeCurrent() && Roots.IsCurrent() &&
                        ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                        ReferenceEquals(Transport.WorldEntryAdmissionSession, Session) &&
                        Transport.IsActiveWorldGenerationCurrent(Session,
                            GenerationId, Roots);
                }
                catch (Exception) { return false; }
            }
        }

        private sealed class PostDecodeMapCallbackScope : IDisposable
        {
            private readonly PostDecodeContinuation previous;
            internal PostDecodeMapCallbackScope(PostDecodeContinuation continuation)
            { previous = activePostDecodeMapCallback; activePostDecodeMapCallback = continuation; }
            public void Dispose() { activePostDecodeMapCallback = previous; }
        }

        private sealed class PostDecodeCompletionScope : IDisposable
        {
            private readonly PostDecodeSource previous;
            internal PostDecodeCompletionScope(PostDecodeSource source)
            { previous = completionPostDecodeSource; completionPostDecodeSource = source; }
            public void Dispose() { completionPostDecodeSource = previous; }
        }

        [ThreadStatic]
        private static PostDecodeSource completionPostDecodeSource;
        [ThreadStatic]
        private static PostDecodeContinuation activePostDecodeMapCallback;

        // Keep native bootstrap timers outside a host-read continuation. This
        // passive check only observes the two callback scopes that let the
        // shared AddTimer prefix recognize and rewrite an owned read timer.
        internal static bool HasActivePostDecodeNativeMapTimerCaptureScope =>
            completionPostDecodeSource != null || activePostDecodeMapCallback != null;

        private static PostDecodeSource activePostDecodeSource;
        private static PostDecodeContinuation pendingPostDecodeContinuation;
        private static ActiveTypedWorldCustody ActiveTypedWorld;
        // Selection classification outlives source authority retirement for
        // this exact decoded save. A failed/disposed modern selection must not
        // be reinterpreted as an unspecified native-import route.
        private static GameSave typedCheckpointRequiredRouteSave;
        private static PostDecodeSource ActivePostDecodeSource => activePostDecodeSource;

        /// <summary>
        /// Opaque source observation for a later typed profile/checkpoint path.
        /// The caller cannot construct or substitute this token; it is produced
        /// only after the exact bounded native decode has completed.
        /// </summary>
        internal static bool TryObservePostDecodeSource(GameSave exactDecoded,
            out object sourceIdentity)
        {
            sourceIdentity = null;
            PostDecodeSource source = activePostDecodeSource;
            if (source == null || !source.IsSourceCurrent(exactDecoded)) return false;
            sourceIdentity = source;
            return ReferenceEquals(activePostDecodeSource, source) &&
                source.IsSourceCurrent(exactDecoded);
        }

        /// <summary>
        /// Opaque admission for one original, unmaterialized native host read.
        /// It accepts only the same claim, bytes, decoded object, session and
        /// attempt published by the real local-read coordinator, before the
        /// native completion callback can repair the save.
        /// </summary>
        internal static bool TryObserveLegacyOriginalPostDecodeSource(
            LocalHostNativeReadClaim exactClaim, byte[] exactBytes,
            GameSave exactDecoded, out object sourceIdentity)
        {
            sourceIdentity = null;
            PostDecodeSource source = activePostDecodeSource;
            if (source == null || !source.IsExactLegacyOriginalSource(
                    exactClaim, exactBytes, exactDecoded, verifyExactBytes: true)) return false;
            sourceIdentity = source;
            return ReferenceEquals(activePostDecodeSource, source) &&
                source.IsExactLegacyOriginalSource(
                    exactClaim, exactBytes, exactDecoded, verifyExactBytes: false);
        }

        internal static bool IsLegacyOriginalPostDecodeSourceCurrent(
            object sourceIdentity, LocalHostNativeReadClaim exactClaim,
            byte[] exactBytes, GameSave exactDecoded) =>
            sourceIdentity is PostDecodeSource source &&
            source.IsExactLegacyOriginalSource(
                exactClaim, exactBytes, exactDecoded, verifyExactBytes: false);

        /// <summary>
        /// Currentness fence for the lobby continuation while the confirmed
        /// private read temporarily publishes its exact decoded roots. It
        /// accepts only captured-or-decoded root identities for this exact
        /// unpublished source and never opens source files again.
        /// </summary>
        internal static bool IsCurrentLegacyLobbyReadSource(
            LocalHostNativeReadClaim exactClaim)
        {
            PostDecodeSource source = activePostDecodeSource;
            return source != null &&
                source.IsCurrentLegacyLobbyReadSource(exactClaim) &&
                ReferenceEquals(activePostDecodeSource, source) &&
                source.IsCurrentLegacyLobbyReadSource(exactClaim);
        }

        internal static bool IsPostDecodeSourceCurrent(object sourceIdentity,
            GameSave exactDecoded) => sourceIdentity is PostDecodeSource source &&
                source.IsSourceCurrent(exactDecoded);

        /// <summary>
        /// Compares a typed checkpoint reader's admitted native-data descriptor
        /// with the exact bounded bytes decoded by this local-load operation.
        /// The typed reader supplies only its SHA-256 and length; neither value
        /// can mint or replace the opaque native source token.
        /// </summary>
        internal static bool IsPostDecodeSourceExact(object sourceIdentity,
            GameSave exactDecoded, byte[] typedNativeDigest,
            int typedNativeLength) =>
            sourceIdentity is PostDecodeSource source &&
            source.IsExactNativeSource(exactDecoded, typedNativeDigest,
                typedNativeLength);

        /// <summary>
        /// Admits the exact selected checkpoint content before the native map
        /// callback can mutate world state. The active-session selector must
        /// bind the snapshot before calling this; content admission itself does
        /// not establish a selection, cut, or live-world authority.
        /// </summary>
        internal static bool TryAdmitSelectedTypedCheckpointBeforeMapRestore(
            CheckpointCommittedSnapshot selectedSnapshot, GameSave exactDecodedSave,
            out TypedCheckpointCustody typedHead,
            out TypedCheckpointAdmissionFailure failure)
        {
            PostDecodeSource source = activePostDecodeSource;
            typedHead = null;
            failure = TypedCheckpointAdmissionFailure.MissingSource;
            if (source == null || exactDecodedSave == null || selectedSnapshot == null ||
                !ReferenceEquals(source.Decoded, exactDecodedSave) ||
                !ReferenceEquals(activePostDecodeSource, source)) return false;
            lock (Sync)
            {
                if (!ReferenceEquals(activePostDecodeSource, source)) return false;
                typedCheckpointRequiredRouteSave = exactDecodedSave;
                Interlocked.Exchange(ref source.TypedCheckpointRequired, 1);
            }
            if (!CanAdmitTypedCheckpointBeforeMap(source) ||
                !source.IsSourceCurrent(exactDecodedSave))
            {
                failure = TypedCheckpointAdmissionFailure.Superseded;
                return false;
            }

            if (!TypedCheckpointReader.TryReadCurrentLocalHostCheckpoint(
                    selectedSnapshot, exactDecodedSave, out TypedCheckpointCustody admitted,
                    out failure)) return false;
            if (admitted == null || !ReferenceEquals(admitted.DecodedSave, exactDecodedSave) ||
                !admitted.IsPostDecodeSourceExact(exactDecodedSave) ||
                !admitted.IsCurrent())
            {
                failure = TypedCheckpointAdmissionFailure.Superseded;
                return false;
            }
            lock (Sync)
            {
                if (!ReferenceEquals(activePostDecodeSource, source) ||
                    !CanAdmitTypedCheckpointBeforeMapUnderLock(source) ||
                    source.TypedCheckpoint != null ||
                    !admitted.IsSourceLifetimeCurrent())
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }
                source.TypedCheckpoint = admitted;
            }
            if (!CanAdmitTypedCheckpointBeforeMap(source) ||
                !source.IsSourceCurrent(exactDecodedSave) || !admitted.IsCurrent())
            {
                lock (Sync)
                    if (ReferenceEquals(activePostDecodeSource, source) &&
                        ReferenceEquals(source.TypedCheckpoint, admitted))
                        source.TypedCheckpoint = null;
                failure = TypedCheckpointAdmissionFailure.Superseded;
                return false;
            }
            typedHead = admitted;
            failure = TypedCheckpointAdmissionFailure.None;
            return true;
        }

        private static bool CanAdmitTypedCheckpointBeforeMap(PostDecodeSource source)
        {
            if (source == null) return false;
            lock (Sync)
                if (!CanAdmitTypedCheckpointBeforeMapUnderLock(source)) return false;
            return source.IsSourceCurrent(source.Decoded);
        }

        // This predicate is safe under Sync: it observes only identities and
        // scalar continuation state, and calls no native or storage callbacks.
        private static bool CanAdmitTypedCheckpointBeforeMapUnderLock(
            PostDecodeSource source)
        {
            if (!ReferenceEquals(activePostDecodeSource, source)) return false;
            PostDecodeContinuation continuation = pendingPostDecodeContinuation;
            if (continuation == null)
                return Volatile.Read(ref source.InstalledTransition) == 0;
            return ReferenceEquals(continuation.Source, source) &&
                Volatile.Read(ref continuation.Stage) == 1;
        }

        private static bool TryPromoteAdmittedCheckpointAtStage4(
            PostDecodeContinuation continuation, out object activeWorldCustody)
        {
            activeWorldCustody = null;
            if (continuation == null || continuation.Stage != 4) return false;
            PostDecodeSource source = continuation.Source;
            TypedCheckpointCustody typedHead = source?.TypedCheckpoint;
            WorldGenerationNativeRoots roots = continuation.ActivatedRoots;
            GameSave decoded = typedHead?.DecodedSave;
            if (typedHead == null || roots == null ||
                !ReferenceEquals(activePostDecodeSource, source) ||
                !source.IsActivatedNativeWorldCurrent(roots) ||
                !typedHead.IsPostDecodeSourceExact(decoded) ||
                !typedHead.IsCurrent()) return false;

            var candidate = new ActiveTypedWorldCustody(source, typedHead, roots);
            lock (Sync)
            {
                if (!ReferenceEquals(pendingPostDecodeContinuation, continuation) ||
                    continuation.Stage != 4 ||
                    !ReferenceEquals(activePostDecodeSource, source) ||
                    !source.IsActivatedNativeWorldCurrent(roots) ||
                    !typedHead.IsSourceLifetimeCurrent() ||
                    !ReferenceEquals(MainGame.me, source.Game) ||
                    !ReferenceEquals(source.Game?.save, decoded) ||
                    !ReferenceEquals(source.Game?.save_slot, source.Slot) ||
                    !ReferenceEquals(source.Slot?.linked_save, decoded) ||
                    !ReferenceEquals(SteamP2PManager.Instance, source.Claim.Transport) ||
                    !ReferenceEquals(source.Claim.Transport.WorldEntryAdmissionSession,
                        source.Session) ||
                    !source.Claim.Transport.IsActiveWorldGenerationCurrent(
                        source.Session, source.Attempt.WorldGenerationId, roots)) return false;
                ActiveTypedWorld = candidate;
                source.ActiveTypedWorldCustody = candidate;
            }
            if (!candidate.IsCurrent(decoded, typedHead))
            {
                lock (Sync)
                    if (ReferenceEquals(ActiveTypedWorld, candidate))
                    {
                        ActiveTypedWorld = null;
                        source.ActiveTypedWorldCustody = null;
                    }
                return false;
            }
            activeWorldCustody = candidate;
            return true;
        }

        private static PostDecodeSource CreatePostDecodeSource(PendingRead operation,
            GameSave decoded)
        {
            NativeReceivedSaveMapTimerContract contract =
                NativeReceivedSaveMapTimerContract.Create(operation.Completion,
                    operation.Claim.Menu);
            if (!contract.Supported)
            {
                if (operation.Claim.Attempt != null &&
                    NativeReceivedSaveMapTimerContract.InstalledClosureTypeAvailable)
                    return null;
                return null;
            }

            return PostDecodeSource.TryCreate(operation.Claim, operation.Bytes,
                decoded, contract, operation.Completion, operation.NativeReadSource,
                out PostDecodeSource source) ? source : null;
        }

        private static void InstallPostDecodeSource(PostDecodeSource source)
        {
            PostDecodeContinuation previous;
            lock (Sync)
            {
                previous = pendingPostDecodeContinuation;
                pendingPostDecodeContinuation = null;
                source.PreviousSource = activePostDecodeSource;
                source.PreviousActiveTypedWorld = ActiveTypedWorld;
                source.PreviousRequiredRouteSave = typedCheckpointRequiredRouteSave;
                activePostDecodeSource = source;
                ActiveTypedWorld = null;
                // A new exact decode/source is a replacement transition. The
                // selector will set its own required-route identity only after
                // it has bound the selected checkpoint for that new object.
                typedCheckpointRequiredRouteSave = null;
            }
            if (previous != null) RetirePostDecodeContinuation(previous);
        }

        private static void MarkTypedCheckpointRequired(GameSave exactDecodedSave)
        {
            if (exactDecodedSave == null) return;
            lock (Sync) typedCheckpointRequiredRouteSave = exactDecodedSave;
        }

        private static void RetireUnpublishedPostDecodeSource(PostDecodeSource source)
        {
            if (source == null) return;
            lock (Sync)
            {
                if (ReferenceEquals(activePostDecodeSource, source))
                {
                    activePostDecodeSource = source.PreviousSource;
                    ActiveTypedWorld = source.PreviousActiveTypedWorld;
                    typedCheckpointRequiredRouteSave =
                        Volatile.Read(ref source.TypedCheckpointRequired) != 0
                            ? source.Decoded : source.PreviousRequiredRouteSave;
                }
            }
            source.PreviousSource = null;
            source.PreviousActiveTypedWorld = null;
            source.PreviousRequiredRouteSave = null;
            source.DisposeNativeReadSource();
        }

        internal static object TryCaptureNativeMapTimer(float seconds,
            ref GJTimer.VoidDelegate callback)
        {
            PostDecodeSource source = completionPostDecodeSource;
            if (source != null && source.Contract.OwnsMapCallback(
                    source.Completion, seconds, callback))
            {
                if (!source.Contract.TryInspect(source.Completion, seconds,
                        callback, source.Claim.Menu, out _, out _, out _) ||
                    !source.IsSessionAttemptCurrent() ||
                    !source.TryRecordInstalledTransition())
                {
                    callback = InertNativeCallback;
                    FailPostDecodeSource(source,
                        "The native host map continuation changed before it was scheduled.");
                    return null;
                }

                var continuation = new PostDecodeContinuation(source, callback);
                if (!PublishPostDecodeContinuation(continuation))
                {
                    callback = InertNativeCallback;
                    FailPostDecodeSource(source,
                        "The native host map continuation lost its exact load owner.");
                    return null;
                }
                callback = continuation.InvokeNativeMap;
                return new PostDecodeTimerCapture(continuation, final: false);
            }

            PostDecodeContinuation map = activePostDecodeMapCallback;
            if (map != null && map.Source.Contract.OwnsNextCallback(seconds, callback))
            {
                if (map.Stage != 2 || !map.Source.IsInstalledCurrent(false) ||
                    !map.Source.Contract.IsNextSnapshotCurrent(callback))
                {
                    callback = InertNativeCallback;
                    FailPostDecodeContinuation(map,
                        "The native host startup callback changed during map restoration.");
                    return null;
                }

                map.NativeFinalCallback = callback;
                map.Deadline = Time.realtimeSinceStartup + TimeoutSeconds;
                map.Stage = 3;
                callback = map.InvokeNativeFinal;
                return new PostDecodeTimerCapture(map, final: true);
            }

            return null;
        }

        internal static void NativeMapTimerScheduled(GJTimer timer, object state)
        {
            PostDecodeTimerCapture capture = state as PostDecodeTimerCapture;
            if (capture == null) return;
            PostDecodeContinuation continuation = capture.Continuation;
            if (timer == null)
            {
                FailPostDecodeContinuation(continuation,
                    "The native host load could not schedule its map/startup callback.");
                return;
            }
            if (!IsPendingPostDecodeContinuation(continuation) ||
                !continuation.Source.IsSessionAttemptCurrent())
            {
                StopTimer(timer);
                RetirePostDecodeContinuation(continuation);
                return;
            }
            if (capture.Final) continuation.FinalTimer = timer;
            else continuation.FirstTimer = timer;
        }

        internal static void NativeMapTimerSchedulingFailed(Exception exception,
            object state)
        {
            PostDecodeTimerCapture capture = state as PostDecodeTimerCapture;
            if (capture == null) return;
            string detail = exception == null ? "unknown timer failure" : exception.Message;
            FailPostDecodeContinuation(capture.Continuation,
                "The native host load callback failed to schedule: " + detail);
        }

        private static bool PublishPostDecodeContinuation(
            PostDecodeContinuation continuation)
        {
            if (continuation == null ||
                !continuation.Source.IsSessionAttemptCurrent() ||
                !continuation.Source.HasExactDecodedSaveInstalled())
                return false;
            PostDecodeContinuation previous;
            lock (Sync)
            {
                previous = pendingPostDecodeContinuation;
                pendingPostDecodeContinuation = continuation;
                activePostDecodeSource = continuation.Source;
                ActiveTypedWorld = null;
            }
            if (previous != null && !ReferenceEquals(previous, continuation))
                RetirePostDecodeContinuation(previous);
            return IsPendingPostDecodeContinuation(continuation);
        }

        private static bool IsPendingPostDecodeContinuation(
            PostDecodeContinuation continuation)
        {
            if (continuation == null || Volatile.Read(ref continuation.Stage) >= 5)
                return false;
            lock (Sync) return ReferenceEquals(pendingPostDecodeContinuation,
                continuation);
        }

        private static void RunNativeMap(PostDecodeContinuation continuation)
        {
            if (continuation == null || continuation.Stage != 1 ||
                !IsPendingPostDecodeContinuation(continuation) ||
                Time.realtimeSinceStartup >= continuation.Deadline ||
                !continuation.Source.IsInstalledCurrent(false) ||
                !continuation.Source.Contract.IsSnapshotCurrent(
                    continuation.Source.Contract.ClosureTarget,
                    continuation.Source.Claim.Menu,
                    continuation.Source.Contract.CapturedOnLoaded,
                    continuation.NativeMapCallback, null))
            {
                FailPostDecodeContinuation(continuation,
                    "The admitted native host map callback became stale before it ran.");
                return;
            }

            // A typed selection may have been registered before the native map
            // callback was scheduled. Its current-head check can read the
            // publication store, so do that before the final identity fence and
            // before allowing RestoreScene to run. Recheck the exact decoded
            // source/session/continuation after the store read: a callback or a
            // concurrent replacement must not leave an old selected head
            // eligible to mutate the native world.
            if (!IsRegisteredTypedHeadCurrentBeforeMap(continuation))
            {
                FailPostDecodeContinuation(continuation,
                    "The selected typed checkpoint became stale before native map restoration.");
                return;
            }

            bool enteredMapStage;
            lock (Sync)
            {
                enteredMapStage = ReferenceEquals(pendingPostDecodeContinuation,
                        continuation) && continuation.Stage == 1 &&
                    ReferenceEquals(activePostDecodeSource, continuation.Source);
                if (enteredMapStage) continuation.Stage = 2;
            }
            if (!enteredMapStage)
            {
                FailPostDecodeContinuation(continuation,
                    "The selected typed checkpoint changed before native map restoration.");
                return;
            }
            try
            {
                using (new PostDecodeMapCallbackScope(continuation))
                    continuation.NativeMapCallback();
            }
            catch
            {
                FailPostDecodeContinuation(continuation,
                    "The admitted native host map restore callback failed.");
                throw;
            }

            if (continuation.Stage != 3 ||
                !continuation.Source.TryCaptureRestoredRoot() ||
                !continuation.Source.Contract.IsSnapshotCurrent(
                    continuation.Source.Contract.ClosureTarget,
                    continuation.Source.Claim.Menu,
                    continuation.Source.Contract.CapturedOnLoaded,
                    continuation.NativeMapCallback,
                    continuation.NativeFinalCallback))
                FailPostDecodeContinuation(continuation,
                    "The native host load did not retain its exact map and startup callbacks.");
        }

        private static bool IsRegisteredTypedHeadCurrentBeforeMap(
            PostDecodeContinuation continuation)
        {
            if (continuation == null) return false;
            PostDecodeSource source = continuation.Source;
            TypedCheckpointCustody head = source?.TypedCheckpoint;
            if (head == null)
                return Volatile.Read(ref source.TypedCheckpointRequired) == 0;

            // This is the disk-capable selected-head fence. Everything below
            // deliberately rechecks the callback/native/session identities
            // after it, using the exact already-owned decoded object and
            // callback-free custody fields.
            if (!head.IsCurrent()) return false;

            byte[] nativeDigest = head.GetNativeDataDigest();
            if (nativeDigest == null ||
                !IsPostDecodeSourceExact(head.PostDecodeSourceIdentity,
                    source.Decoded, nativeDigest, head.NativeDataByteLength))
                return false;

            if (!source.IsSessionAttemptCurrent() ||
                !source.IsInstalledCurrent(requireRestoredRoot: false) ||
                !ReferenceEquals(source.TypedCheckpoint, head) ||
                !source.Contract.IsSnapshotCurrent(
                    source.Contract.ClosureTarget,
                    source.Claim.Menu,
                    source.Contract.CapturedOnLoaded,
                    continuation.NativeMapCallback, null))
                return false;

            lock (Sync)
            {
                return ReferenceEquals(pendingPostDecodeContinuation, continuation) &&
                    Volatile.Read(ref continuation.Stage) == 1 &&
                    ReferenceEquals(activePostDecodeSource, source) &&
                    ReferenceEquals(source.TypedCheckpoint, head);
            }
        }

        private static void RunNativeFinal(PostDecodeContinuation continuation)
        {
            if (continuation == null || continuation.Stage != 3 ||
                !IsPendingPostDecodeContinuation(continuation) ||
                Time.realtimeSinceStartup >= continuation.Deadline ||
                !continuation.Source.IsInstalledCurrent(true) ||
                !continuation.Source.Contract.IsNextSnapshotCurrent(
                    continuation.NativeFinalCallback))
            {
                FailPostDecodeContinuation(continuation,
                    "The native host startup callback became stale before world activation.");
                return;
            }

            PostDecodeSource source = continuation.Source;
            if (!source.Claim.LoadSync.TryActivateWorldGenerationForNativeLoad(
                    source.Attempt, source.Cycle, source.Game, source.Decoded,
                    source.Slot, out WorldGenerationNativeRoots roots) ||
                !source.IsInstalledCurrent(true) || !roots.IsCurrent() ||
                !source.Claim.Transport.IsActiveWorldGenerationCurrent(
                    source.Session, source.Attempt.WorldGenerationId, roots))
            {
                FailPostDecodeContinuation(continuation,
                    "The admitted native host save did not install its staged world generation.");
                return;
            }

            continuation.ActivatedRoots = roots;
            if (Interlocked.CompareExchange(ref continuation.Stage, 4, 3) != 3)
                return;

            // The newly activated world now owns its own typed snapshot. Any
            // predecessor snapshot was retained through the entire startup
            // transition and can retire only after this generation is active.
            source.DisposePreviousSources();

            if (continuation.Source.TypedCheckpoint != null &&
                !TryPromoteAdmittedCheckpointAtStage4(continuation, out _))
            {
                FailPostDecodeFinalCallback(continuation,
                    "The admitted typed checkpoint could not be promoted with its exact active world roots.");
                return;
            }

            try
            {
                continuation.NativeFinalCallback();
            }
            catch
            {
                FailPostDecodeFinalCallback(continuation,
                    "The admitted native host startup callback failed after world activation.");
                throw;
            }

            CompletePostDecodeFinalCallback(continuation);
        }

        private static void CompletePostDecodeFinalCallback(
            PostDecodeContinuation continuation)
        {
            if (continuation == null ||
                Interlocked.CompareExchange(ref continuation.Stage, 5, 4) != 4)
                return;
            lock (Sync)
            {
                if (ReferenceEquals(pendingPostDecodeContinuation, continuation))
                    pendingPostDecodeContinuation = null;
            }
            StopTimer(continuation.FinalTimer);
        }

        private static void FailPostDecodeFinalCallback(
            PostDecodeContinuation continuation, string reason)
        {
            if (continuation == null ||
                Interlocked.CompareExchange(ref continuation.Stage, 5, 4) != 4)
                return;
            bool owned;
            lock (Sync)
            {
                owned = ReferenceEquals(pendingPostDecodeContinuation, continuation);
                if (owned) pendingPostDecodeContinuation = null;
                if (ActiveTypedWorld != null &&
                    ReferenceEquals(ActiveTypedWorld.Source, continuation.Source))
                    ActiveTypedWorld = null;
                if (ReferenceEquals(activePostDecodeSource, continuation.Source))
                    activePostDecodeSource = null;
            }
            StopTimer(continuation.FirstTimer);
            StopTimer(continuation.FinalTimer);
            PostDecodeSource source = continuation.Source;
            WorldGenerationNativeRoots roots = continuation.ActivatedRoots;
            if (owned && source.IsActivatedNativeWorldCurrent(roots))
                source.Claim.LoadSync.FailNativeWorldGenerationActivation(
                    source.Attempt, source.Cycle, reason);
            source.DisposeNativeReadSource();
        }

        private static void UpdateNativePostDecodeContinuation()
        {
            PostDecodeContinuation continuation;
            PostDecodeSource source;
            lock (Sync)
            {
                continuation = pendingPostDecodeContinuation;
                source = activePostDecodeSource;
            }
            if (continuation == null)
            {
                if (source != null && Volatile.Read(ref source.InstalledTransition) == 0 &&
                    Time.realtimeSinceStartup >= source.FirstTimerDeadline)
                {
                    if (source.IsSessionAttemptCurrent())
                    {
                        RetireUnpublishedPostDecodeSource(source);
                        source.Claim.LoadSync.FailNativeWorldGenerationActivation(
                            source.Attempt, source.Cycle,
                            "The admitted native host save did not schedule its map callback.");
                    }
                    else
                    {
                        RetireUnpublishedPostDecodeSource(source);
                    }
                }
                return;
            }
            if (!continuation.Source.IsSessionAttemptCurrent())
            {
                RetirePostDecodeContinuation(continuation);
                return;
            }
            if (Volatile.Read(ref continuation.Stage) >= 4)
                return;
            if (Time.realtimeSinceStartup >= continuation.Deadline)
                FailPostDecodeContinuation(continuation,
                    "The native host map/startup continuation did not complete within 30 seconds.");
        }

        private static void FailPostDecodeSource(PostDecodeSource source, string reason)
        {
            PostDecodeContinuation continuation;
            lock (Sync) continuation = pendingPostDecodeContinuation;
            if (continuation != null && ReferenceEquals(continuation.Source, source))
                FailPostDecodeContinuation(continuation, reason);
            else if (source?.IsSessionAttemptCurrent() == true)
                source.Claim.LoadSync.FailNativeWorldGenerationActivation(
                    source.Attempt, source.Cycle, reason);
        }

        private static void FailPostDecodeContinuation(
            PostDecodeContinuation continuation, string reason)
        {
            if (continuation == null) return;
            while (true)
            {
                int stage = Volatile.Read(ref continuation.Stage);
                if (stage >= 4) return;
                if (Interlocked.CompareExchange(ref continuation.Stage, 5,
                        stage) == stage) break;
            }
            bool owned;
            lock (Sync)
            {
                owned = ReferenceEquals(pendingPostDecodeContinuation, continuation);
                if (owned) pendingPostDecodeContinuation = null;
                if (ActiveTypedWorld != null &&
                    ReferenceEquals(ActiveTypedWorld.Source, continuation.Source))
                    ActiveTypedWorld = null;
            }
            StopTimer(continuation.FirstTimer);
            StopTimer(continuation.FinalTimer);
            RetireUnpublishedPostDecodeSource(continuation.Source);
            if (owned && continuation.Source.IsSessionAttemptCurrent())
                continuation.Source.Claim.LoadSync.FailNativeWorldGenerationActivation(
                    continuation.Source.Attempt, continuation.Source.Cycle, reason);
        }

        private static void RetirePostDecodeContinuation(
            PostDecodeContinuation continuation)
        {
            if (continuation == null) return;
            Interlocked.Exchange(ref continuation.Stage, 5);
            lock (Sync)
            {
                if (ReferenceEquals(pendingPostDecodeContinuation, continuation))
                    pendingPostDecodeContinuation = null;
                if (ActiveTypedWorld != null &&
                    ReferenceEquals(ActiveTypedWorld.Source, continuation.Source))
                    ActiveTypedWorld = null;
                if (ReferenceEquals(activePostDecodeSource, continuation.Source))
                    activePostDecodeSource = null;
            }
            StopTimer(continuation.FirstTimer);
            StopTimer(continuation.FinalTimer);
        }

        private static void StopTimer(GJTimer timer)
        {
            if (timer == null) return;
            try { timer.Stop(); }
            catch { }
        }

        private static void InertNativeCallback() { }
    }
}
