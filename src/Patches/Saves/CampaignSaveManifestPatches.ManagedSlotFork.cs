using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Utils;
using Steamworks;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The typed continuation route of the host's own plain save. The product supplies
    /// one; with none, or with the route off, the interim redirect is the only path and
    /// nothing else changes.
    /// </summary>
    internal interface IManagedSlotTypedSave
    {
        /// <summary>The new non-debug setting. A route that cannot read it is off.</summary>
        bool IsEnabled { get; }

        /// <summary>
        /// Runs one typed save of the running campaign on the local host's authority and
        /// answers how it ended. The entry has already validated that this is the host's
        /// own save of the running game's session slot, and that no remote peer is
        /// admitted. Main thread only: it serializes the native world.
        /// </summary>
        TypedHostSaveAnswer Save(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session);
    }

    /// <summary>
    /// The typed route's way of saving a roster of more than the host (slice NP3): the host's save is
    /// a record round, which asks every other player for its character and takes several frames, so
    /// it cannot run inside one tick. A route that does not implement this has no round, and a peer
    /// admitted keeps the interim redirect.
    /// </summary>
    internal interface IManagedSlotTypedSaveRound
    {
        /// <summary>
        /// True when the route saves a roster of more than the host through a round. A route that
        /// cannot read it has none.
        /// </summary>
        bool IsRoundEnabled { get; }

        /// <summary>
        /// Begins the host's own save of the running game as a round, on the local host's authority.
        /// The entry has already validated the host, the game and the session slot. Main thread only.
        /// True means the round is open and <paramref name="completed"/> will be called exactly once,
        /// from a later frame, with how it ended; false means the save was answered at once
        /// (<paramref name="immediate"/>) and <paramref name="completed"/> will not be called.
        /// </summary>
        bool TryBegin(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, Action<TypedHostSaveAnswer> completed,
            out TypedHostSaveAnswer immediate);
    }

    /// <summary>
    /// The typed route's way of saving the running game as a separate new campaign: a named save
    /// that keeps every other save (user decision 2026-12-04). The players' characters are saved
    /// with the world exactly as for any save; the running campaign, its save and its history are
    /// not written, and the session stays on it. A route that does not implement this cannot make
    /// a new save, and the entry says so instead of writing anything.
    /// </summary>
    internal interface IManagedSlotTypedSaveNewCampaign
    {
        /// <summary>The host alone: one frame, as <see cref="IManagedSlotTypedSave.Save"/>.</summary>
        TypedHostSaveAnswer SaveAsNewCampaign(MainGame game, GameSave save,
            SaveSlotData sessionSlot, ActorOperationSessionBinding session, Guid newCampaignId);

        /// <summary>
        /// With other players: a record round, as <see cref="IManagedSlotTypedSaveRound.TryBegin"/>.
        /// </summary>
        bool TryBeginAsNewCampaign(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, Guid newCampaignId,
            Action<TypedHostSaveAnswer> completed, out TypedHostSaveAnswer immediate);
    }

    /// <summary>
    /// A native save through PlatformSpecific.SaveGame never writes a typed
    /// campaign's managed coop_&lt;id&gt; slot itself: that slot must stay an
    /// exact materialization of the campaign head.
    /// <list type="bullet">
    /// <item>On the authenticated session host, a save of the running game
    /// into the session's own managed slot (the sleep autosave, or an
    /// overwrite of that slot's entry picked in the save menu) first goes
    /// through the typed continuation checkpoint, which publishes a new head
    /// and materializes the managed slot from it, when the setting is on and
    /// the host is the whole roster (no remote peer admitted). It runs on the
    /// next timer tick, after this call has returned, because the native
    /// capture gate refuses a checkpoint capture while a public SaveGame is
    /// still on the stack. Anything that stops it before a head commits falls
    /// back, for the same caller, to the redirect below, so the save still
    /// lands. After a head commits there is no fallback. With peers admitted
    /// and the route's rounds enabled (the multi-member switch), the same save
    /// is a record round that begins on that tick and finishes from the
    /// round's pump over several frames; it answers, falls back and refuses
    /// exactly as the single-frame save does.</item>
    /// <item>Otherwise (setting off, a remote peer admitted, or the typed save
    /// refused) the save is redirected: the original write is skipped, and at
    /// least two frames later the same save is written into one fresh co-op
    /// slot allocated for this session, with every save gate applied again.
    /// Later saves of the session overwrite that same slot.</item>
    /// <item>The session keeps the managed slot as its save slot, so the world
    /// generation, typed custody and running-join pins that hold that exact
    /// slot stay current.</item>
    /// <item>Any other native save of a managed slot (on a client, before or
    /// outside the running game, or of another campaign's slot) is refused:
    /// it completes once with no slot and writes nothing. Outside a client
    /// role the player is told once per save.</item>
    /// </list>
    /// </summary>
    public static partial class CampaignSaveManifestPatches
    {
        /// <summary>
        /// The one fork slot of one host session: every native save of the
        /// session's managed slot while the same game, save, session slot and
        /// session binding stand is written into it.
        /// </summary>
        private sealed class ManagedSlotForkTarget
        {
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly SaveSlotData SessionSlot;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly SteamP2PManager Transport;
            internal readonly SteamLobbyManager Lobby;
            internal readonly ulong LocalActorSteamId;
            internal readonly ulong WorldGenerationId;
            internal readonly string ForkSlotName;
            internal readonly int ForkSlotNumber;
            internal readonly ExclusiveSaveSlotClaim.Receipt ForkSlotClaim;
            internal int NoticeShown;
            private long writeLeaseSequence;
            private long activeWriteLease;

            internal ManagedSlotForkTarget(MainGame game, GameSave save,
                SaveSlotData sessionSlot, ActorOperationSessionBinding session,
                SteamP2PManager transport, SteamLobbyManager lobby,
                ulong localActorSteamId, ulong worldGenerationId,
                string forkSlotName, int forkSlotNumber,
                ExclusiveSaveSlotClaim.Receipt forkSlotClaim)
            {
                Game = game;
                Save = save;
                SessionSlot = sessionSlot;
                Session = session;
                Transport = transport;
                Lobby = lobby;
                LocalActorSteamId = localActorSteamId;
                WorldGenerationId = worldGenerationId;
                ForkSlotName = forkSlotName;
                ForkSlotNumber = forkSlotNumber;
                ForkSlotClaim = forkSlotClaim;
            }

            internal bool Matches(MainGame game, GameSave save, SaveSlotData sessionSlot,
                ActorOperationSessionBinding session, SteamP2PManager transport,
                SteamLobbyManager lobby, ulong localActorSteamId,
                ulong worldGenerationId) =>
                ReferenceEquals(Game, game) && ReferenceEquals(Save, save) &&
                ReferenceEquals(SessionSlot, sessionSlot) &&
                ReferenceEquals(Session, session) &&
                ReferenceEquals(Transport, transport) && ReferenceEquals(Lobby, lobby) &&
                LocalActorSteamId == localActorSteamId &&
                WorldGenerationId == worldGenerationId;

            internal bool TryBeginWrite(out long leaseId, out string error)
            {
                leaseId = Interlocked.Increment(ref writeLeaseSequence);
                if (Interlocked.CompareExchange(ref activeWriteLease, leaseId, 0L) != 0L)
                {
                    leaseId = 0L;
                    error = "another native write for this session's fork is still pending";
                    return false;
                }
                error = null;
                return true;
            }

            internal void EndWrite(long leaseId)
            {
                if (leaseId != 0L)
                    Interlocked.CompareExchange(ref activeWriteLease, 0L, leaseId);
            }

            internal bool OwnsWrite(long leaseId) => leaseId != 0L &&
                Interlocked.Read(ref activeWriteLease) == leaseId;
        }

        private sealed class ForkDataFileSnapshot
        {
            internal readonly bool Exists;
            internal readonly long Length;
            internal readonly DateTime LastWriteUtc;
            internal readonly byte[] Digest;

            private ForkDataFileSnapshot(bool exists, long length,
                DateTime lastWriteUtc, byte[] digest)
            {
                Exists = exists;
                Length = length;
                LastWriteUtc = lastWriteUtc;
                Digest = digest;
            }

            internal static bool TryRead(string path,
                out ForkDataFileSnapshot snapshot, out string error)
            {
                snapshot = null;
                error = null;
                try
                {
                    if (!File.Exists(path))
                    {
                        snapshot = new ForkDataFileSnapshot(false, 0L,
                            DateTime.MinValue, null);
                        return true;
                    }

                    byte[] bytes = File.ReadAllBytes(path);
                    using (SHA256 sha = SHA256.Create())
                    {
                        snapshot = new ForkDataFileSnapshot(true, bytes.LongLength,
                            File.GetLastWriteTimeUtc(path), sha.ComputeHash(bytes));
                    }
                    return true;
                }
                catch (Exception exception)
                {
                    error = "the operation's existing .dat output could not be inspected: " +
                        exception.GetType().Name + ": " + exception.Message;
                    return false;
                }
            }

            internal bool Matches(bool exists, long length, DateTime lastWriteUtc,
                byte[] digest) => Exists == exists && Length == length &&
                LastWriteUtc == lastWriteUtc && DigestsEqual(Digest, digest);

            internal static bool DigestsEqual(byte[] first, byte[] second)
            {
                if (ReferenceEquals(first, second)) return true;
                if (first == null || second == null || first.Length != second.Length)
                    return false;
                int mismatch = 0;
                for (int index = 0; index < first.Length; index++)
                    mismatch |= first[index] ^ second[index];
                return mismatch == 0;
            }
        }

        private sealed class ManagedSlotForkWrite : INativeSaveWriteGuard
        {
            private readonly ManagedSlotForkTarget target;
            private readonly SaveSlotData pickedSlot;
            private readonly SaveSlotData slot;
            private readonly long targetWriteLeaseId;
            private readonly PlatformSpecific.OnSaveCompleteDelegate completeOnce;
            private readonly GUIElements capturedGui;
            private readonly string dataPath;
            private readonly string tempDataPath;
            private readonly ForkDataFileSnapshot beforeData;
            private readonly object sync = new object();
            private byte[] serializedDigest;
            private long serializedLength;
            private SaveSlotData callbackSlot;
            private int entryStarted;
            private int dataWriterStarted;
            private int serializationSeen;
            private int callbackSeen;
            private int terminal;
            private int targetWriteLeaseHeld = 1;

            internal ManagedSlotForkWrite(ManagedSlotForkTarget target,
                SaveSlotData pickedSlot,
                PlatformSpecific.OnSaveCompleteDelegate completeOnce,
                string dataPath, ForkDataFileSnapshot beforeData,
                long targetWriteLeaseId)
            {
                this.target = target;
                this.pickedSlot = pickedSlot;
                this.targetWriteLeaseId = targetWriteLeaseId;
                capturedGui = GUIElements.me;
                slot = new SaveSlotData
                {
                    filename_no_extension = target.ForkSlotName,
                    linked_save = target.Save
                };
                this.completeOnce = completeOnce;
                this.dataPath = dataPath;
                tempDataPath = dataPath + ".new";
                this.beforeData = beforeData;
            }

            public SaveSlotData Slot => slot;
            internal bool IsTerminal => Volatile.Read(ref terminal) != 0;
            internal bool IsCapturedGuiCurrent =>
                ReferenceEquals(GUIElements.me, capturedGui);

            public bool IsCurrent(SaveSlotData slot, GameSave save, string stage,
                out string error)
            {
                error = null;
                if (Volatile.Read(ref terminal) != 0)
                {
                    error = "this redirected save operation has already ended";
                    return false;
                }
                if (!ReferenceEquals(slot, Slot) ||
                    !string.Equals(slot?.filename_no_extension,
                        target.ForkSlotName, StringComparison.Ordinal) ||
                    !ReferenceEquals(slot?.linked_save, target.Save) ||
                    !ReferenceEquals(save, target.Save) ||
                    !ReferenceEquals(pickedSlot, target.SessionSlot) &&
                    !IsSessionSlot(target.SessionSlot, pickedSlot))
                {
                    error = "the exact fork slot, picked campaign slot, or GameSave changed";
                    return false;
                }

                if (!IsForkTargetCurrent(target, out error)) return false;

                try
                {
                    string currentFolder = PlatformSpecific.GetSaveFolder();
                    string currentPath = Path.GetFullPath(Path.Combine(currentFolder ?? string.Empty,
                        slot.filename_no_extension + ".dat"));
                    if (!string.Equals(currentPath, dataPath, StringComparison.Ordinal))
                    {
                        error = "the native save folder or exact .dat target changed";
                        return false;
                    }

                    // The native folder lookup may reenter session code. The
                    // owner captured before the lookup must still own this
                    // exact write after it returns.
                    if (!IsForkTargetCurrent(target, out error)) return false;
                }
                catch (Exception exception)
                {
                    error = "the native .dat target could not be revalidated: " +
                        exception.GetType().Name + ": " + exception.Message;
                    return false;
                }

                if (!ManualSaveNativeWriteCoordinator.IsAdditionalWriteGuardCurrent(this))
                {
                    error = "the exact redirected write guard is no longer registered";
                    return false;
                }

                // IsForkTargetCurrent performs Steam/session admission reads
                // and GetSaveFolder above can reenter game code. Close custody
                // with a passive fence after those callbacks so a replacement
                // owner cannot pass using the references captured before them.
                if (!IsForkTargetPassiveCurrent(target, pickedSlot, slot,
                        targetWriteLeaseId, this, requireNonterminal: true,
                        out error))
                    return false;

                return true;
            }

            public bool TryEnterNativeSave(SaveSlotData slot, object[] args,
                out string error)
            {
                error = null;
                if (Interlocked.CompareExchange(ref entryStarted, 1, 0) != 0)
                {
                    error = "a duplicate or reentrant delayed native entry used this fork slot";
                    return false;
                }
                if (!ContainsExactSave(args, target.Save) ||
                    !IsCurrent(slot, target.Save, "before delayed native writer", out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the delayed native entry did not receive the captured GameSave";
                    return false;
                }
                return true;
            }

            public bool WrapNativeCompletion(object[] args, out string error)
            {
                error = null;
                if (args == null)
                {
                    error = "the delayed native entry has no callback argument list";
                    return false;
                }
                for (int index = 0; index < args.Length; index++)
                {
                    if (!(args[index] is PlatformSpecific.OnSaveCompleteDelegate callback))
                        continue;
                    args[index] = new PlatformSpecific.OnSaveCompleteDelegate(saved =>
                    {
                        lock (sync)
                        {
                            if (callbackSeen != 0)
                            {
                                Fail("the native save callback ran more than once");
                                return;
                            }
                            callbackSeen = 1;
                            callbackSlot = saved;
                        }
                        // Keep the platform wrapper around this callback. It
                        // hides the native saving indicator before this callback
                        // records completion for the exact delayed writer.
                        callback(saved);
                    });
                    return true;
                }
                error = "the delayed native entry has no save completion callback";
                return false;
            }

            internal void RecordNativeCallback(SaveSlotData saved)
            {
                if (Volatile.Read(ref entryStarted) == 0 ||
                    Volatile.Read(ref callbackSeen) == 0 ||
                    !ReferenceEquals(saved, Slot) ||
                    !ReferenceEquals(callbackSlot, saved))
                    Fail("the platform completion callback did not identify the exact fork slot");
            }

            public bool TryEnterDataWriter(SaveSlotData slot, object[] args,
                out string error)
            {
                error = null;
                if (Volatile.Read(ref entryStarted) == 0 ||
                    Interlocked.CompareExchange(ref dataWriterStarted, 1, 0) != 0)
                {
                    error = "the exact delayed save entry is missing or already wrote data";
                    return false;
                }
                if (!ContainsExactSave(args, target.Save) ||
                    !IsCurrent(slot, target.Save, "before native .dat writer", out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the native data writer did not receive the captured GameSave";
                    return false;
                }
                return true;
            }

            public void RecordSerialization(GameSave save, byte[] bytes)
            {
                string error = null;
                if (!ReferenceEquals(save, target.Save) || bytes == null || bytes.Length == 0 ||
                    Volatile.Read(ref dataWriterStarted) == 0 ||
                    Interlocked.CompareExchange(ref serializationSeen, 1, 0) != 0 ||
                    !IsCurrent(Slot, save, "after native serialization", out error))
                {
                    Fail("the native serializer did not produce one current operation result" +
                        (string.IsNullOrEmpty(error) ? string.Empty : ": " + error));
                    throw new InvalidOperationException(
                        "The redirected save serialization was not captured for its current operation.");
                }

                using (SHA256 sha = SHA256.Create())
                    serializedDigest = sha.ComputeHash(bytes);
                serializedLength = bytes.LongLength;
            }

            public void NativeEntryFinalized(Exception exception)
            {
                if (exception != null)
                {
                    Fail("the delayed native save entry failed: " +
                        exception.GetType().Name + ": " + exception.Message);
                    ReleaseTargetWrite();
                    return;
                }
                if (Volatile.Read(ref terminal) != 0)
                {
                    ReleaseTargetWrite();
                    return;
                }

                string failure = null;
                if (Volatile.Read(ref callbackSeen) == 0 ||
                    !ReferenceEquals(callbackSlot, Slot))
                    failure = "the native completion callback did not identify the exact fork slot";
                else if (Volatile.Read(ref dataWriterStarted) == 0 ||
                    Volatile.Read(ref serializationSeen) == 0 || serializedDigest == null)
                    failure = "the native writer did not capture operation-specific serialized bytes";
                else if (!IsCurrent(Slot, target.Save,
                    "before operation completion", out string currentError))
                    failure = currentError;
                else if (!OutputMatchesOperation(out string outputError))
                    failure = outputError;

                if (!string.IsNullOrEmpty(failure))
                {
                    Fail("the redirected save was not verified: " + failure);
                    return;
                }

                if (Interlocked.CompareExchange(ref terminal, 1, 0) == 0)
                {
                    try
                    {
                        if (IsForkTargetCurrent(target, out _) &&
                            Interlocked.Exchange(ref target.NoticeShown, 1) == 0)
                            ChatManager.AddMessage("[System] Progress is saved to a separate " +
                                "co-op save in the save list; the campaign's checkpoint save " +
                                "stays unchanged.");
                    }
                    catch (Exception noticeException)
                    {
                        CoopMod.Logger.LogWarning("[SaveFork] Save notice: " +
                            noticeException.GetType().Name + ": " + noticeException.Message);
                    }
                    completeOnce(Slot);
                }
                ReleaseTargetWrite();
            }

            public void Fail(string error)
            {
                if (Interlocked.CompareExchange(ref terminal, 1, 0) != 0) return;
                CoopMod.Logger.LogWarning("[SaveFork] Redirected save failed: " +
                    (string.IsNullOrEmpty(error) ? "the operation was refused" : error));
                // Only hide the indicator while this exact write lease still
                // owns the captured UI and campaign context. In particular,
                // an ended session may retain MainGame/GUI singletons while a
                // successor save has taken over the visible indicator.
                try
                {
                    if (capturedGui != null && IsForkTargetPassiveCurrent(target,
                            pickedSlot, slot, targetWriteLeaseId, this,
                            requireNonterminal: false, out _))
                        capturedGui.ShowSavingStatus(false);
                }
                catch (Exception exception)
                {
                    CoopMod.Logger.LogWarning("[SaveFork] Could not clear its captured " +
                        "save indicator: " + exception.GetType().Name + ": " +
                        exception.Message);
                }
                completeOnce(null);
                ReleaseTargetWrite();
            }

            internal void CancelBeforeNativeEntry(string error)
            {
                Fail(error);
            }

            private void ReleaseTargetWrite()
            {
                if (Interlocked.Exchange(ref targetWriteLeaseHeld, 0) == 1)
                    target.EndWrite(targetWriteLeaseId);
            }

            private bool OutputMatchesOperation(out string error)
            {
                error = null;
                try
                {
                    if (File.Exists(tempDataPath))
                    {
                        error = "the native temporary .dat file remains after completion";
                        return false;
                    }
                    if (!File.Exists(dataPath))
                    {
                        error = "the exact fork .dat output is missing";
                        return false;
                    }

                    byte[] bytes = File.ReadAllBytes(dataPath);
                    if (bytes.LongLength != serializedLength)
                    {
                        error = "the exact fork .dat output length differs from this serialization";
                        return false;
                    }
                    byte[] digest;
                    using (SHA256 sha = SHA256.Create()) digest = sha.ComputeHash(bytes);
                    if (!ForkDataFileSnapshot.DigestsEqual(serializedDigest, digest))
                    {
                        error = "the exact fork .dat output does not contain this operation's bytes";
                        return false;
                    }

                    DateTime currentLastWrite = File.GetLastWriteTimeUtc(dataPath);
                    if (beforeData.Exists && beforeData.Length == bytes.LongLength &&
                        beforeData.LastWriteUtc == currentLastWrite &&
                        ForkDataFileSnapshot.DigestsEqual(beforeData.Digest, digest))
                    {
                        error = "the pre-existing .dat output is unchanged; this write was not witnessed";
                        return false;
                    }
                    return true;
                }
                catch (Exception exception)
                {
                    error = "the exact fork .dat output could not be verified: " +
                        exception.GetType().Name + ": " + exception.Message;
                    return false;
                }
            }

            private static bool ContainsExactSave(object[] args, GameSave save)
            {
                if (args == null) return false;
                for (int index = 0; index < args.Length; index++)
                    if (ReferenceEquals(args[index], save)) return true;
                return false;
            }
        }

        /// <summary>
        /// The session's redirected-save namespace. The persistent claim taken
        /// at allocation covers this write and every later overwrite of the
        /// same slot.
        /// </summary>
        private const string ForkSlotNamespace = ExclusiveSaveSlotClaim.CoopSlotNamespace;
        private const int MaximumForkSlotNumber = ExclusiveSaveSlotClaim.MaximumCoopSlotNumber;

        // Keyed by the session's GameSave, so an ended session's world is not
        // kept alive by its fork target.
        private static readonly ConditionalWeakTable<GameSave, ManagedSlotForkTarget>
            managedSlotForkTargets = new ConditionalWeakTable<GameSave, ManagedSlotForkTarget>();
        private static readonly ConditionalWeakTable<GameSave, object>
            managedSlotRefusalNotices = new ConditionalWeakTable<GameSave, object>();

        static partial void TryForkManagedCampaignSave(SaveSlotData slot, GameSave save,
            PlatformSpecific.OnSaveCompleteDelegate onComplete, ref bool forked)
        {
            if (slot == null ||
                !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                    slot.filename_no_extension))
                return;
            forked = true;
            PlatformSpecific.OnSaveCompleteDelegate completeOnce = CompleteOnce(onComplete);
            // A named new save, and a save the player picked in the save menu, are bound to this one
            // call (the save menu's), never to a later one. Every other save of the host is automatic
            // (sleeping): it goes to the Auto Save.
            NewCampaignSave asNew = TakeNewCampaignSave(slot);
            bool menuSave = TakeMenuSave(slot);
            bool automatic = asNew == null && !menuSave;
            // Take a passive snapshot of a member-owned invocation before the
            // host check performs callback-capable Steam identity reads. The
            // member route can then suppress completion if those reads replace
            // the owner before it is asked to handle the request.
            object memberSaveOwner = null;
            CaptureMemberSaveRequestOwner(slot, save, ref memberSaveOwner);
            if (!IsForkableHostSave(slot, save, out MainGame game,
                    out SaveSlotData sessionSlot, out ActorOperationSessionBinding session,
                    out SteamP2PManager transport, out SteamLobbyManager lobby,
                    out ulong localActorSteamId, out ulong worldGenerationId,
                    out string refusal))
            {
                // An admitted member's own save asks the host for it (the product supplies this; a
                // build or a test without it, or with the setting off, keeps the refusal below).
                bool askedTheHost = false;
                if (asNew == null)
                    TryAskHostToSaveForMember(slot, save, completeOnce, memberSaveOwner,
                        ref askedTheHost);
                if (askedTheHost) return;
                ReportRefusedManagedSave(slot, save, refusal);
                completeOnce(null);
                return;
            }

            // The typed continuation save: while the host is the whole roster, this save is
            // a checkpoint of the campaign. It runs on the next timer tick (see below), and
            // falls back to the redirect when no head was committed.
            if (TryScheduleTypedCheckpoint(slot, save, game, sessionSlot, session, transport,
                    lobby, localActorSteamId, worldGenerationId, completeOnce, asNew, automatic))
                return;

            // A named new save is never redirected into a world-only save: it is not made.
            if (asNew != null)
            {
                FinishNewCampaignSave(TypedHostSaveAnswer.NotSaved(
                        "the multiplayer save is switched off or not available",
                        "the multiplayer save is switched off or not available"),
                    asNew, slot, completeOnce);
                return;
            }

            ScheduleRedirect(slot, save, game, sessionSlot, session, transport, lobby,
                localActorSteamId, worldGenerationId, completeOnce);
        }

        /// <summary>
        /// Where the product lets an admitted member's own save action ask the host for a multiplayer
        /// save (Phase A slice NP4). Sets <paramref name="taken"/> when the request was sent and the
        /// call will be answered through <paramref name="onComplete"/>, once.
        /// </summary>
        static partial void CaptureMemberSaveRequestOwner(SaveSlotData slot, GameSave save,
            ref object owner);

        static partial void TryAskHostToSaveForMember(SaveSlotData slot, GameSave save,
            PlatformSpecific.OnSaveCompleteDelegate onComplete, object owner, ref bool taken);

        private static void ScheduleRedirect(SaveSlotData slot, GameSave save, MainGame game,
            SaveSlotData sessionSlot, ActorOperationSessionBinding session,
            SteamP2PManager transport, SteamLobbyManager lobby, ulong localActorSteamId,
            ulong worldGenerationId, PlatformSpecific.OnSaveCompleteDelegate completeOnce)
        {
            CoopMod.Logger.LogInfo("[SaveFork] Redirecting the native save of managed slot " +
                slot.filename_no_extension + " into this session's co-op save");
            try
            {
                GJTimer.AddTimer(0f, delegate
                {
                    WriteForkedSave(slot, save, game, sessionSlot, session,
                        transport, lobby, localActorSteamId, worldGenerationId,
                        completeOnce);
                });
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[SaveFork] The redirected save could not be " +
                    "scheduled: " + exception.GetType().Name + ": " + exception.Message);
                completeOnce(null);
            }
        }

        /// <summary>
        /// Where the product supplies its typed host save route. Implemented only by the
        /// product build; a build without it has no route.
        /// </summary>
        static partial void ResolveProductTypedHostSaveRoute(ref IManagedSlotTypedSave route);

        private static IManagedSlotTypedSave typedHostSaveRoute;

        /// <summary>
        /// The typed continuation route of the host's own plain save: the one set here (a
        /// test double), else the product's. Null leaves only the interim redirect.
        /// </summary>
        internal static IManagedSlotTypedSave TypedHostSaveRoute
        {
            get
            {
                IManagedSlotTypedSave route = typedHostSaveRoute;
                if (route == null) ResolveProductTypedHostSaveRoute(ref route);
                return route;
            }
            set { typedHostSaveRoute = value; }
        }

        /// <summary>
        /// Returns true when the typed route took the call: the checkpoint is scheduled for
        /// the next timer tick, so this call returns first. It cannot run inside this call:
        /// the native capture gate registers a public SaveGame as an ordinary writer until
        /// it returns, and refuses a checkpoint capture while one is active. The tick also
        /// gives the saving indicator a frame, as the native SaveGame does. False leaves the
        /// call to the redirect without a word (the setting is off, a remote peer is
        /// admitted, or there is no route).
        /// </summary>
        private static bool TryScheduleTypedCheckpoint(SaveSlotData pickedSlot, GameSave save,
            MainGame game, SaveSlotData sessionSlot, ActorOperationSessionBinding session,
            SteamP2PManager transport, SteamLobbyManager lobby, ulong localActorSteamId,
            ulong worldGenerationId, PlatformSpecific.OnSaveCompleteDelegate completeOnce)
            => TryScheduleTypedCheckpoint(pickedSlot, save, game, sessionSlot, session, transport,
                lobby, localActorSteamId, worldGenerationId, completeOnce, null, false);

        private static bool TryScheduleTypedCheckpoint(SaveSlotData pickedSlot, GameSave save,
            MainGame game, SaveSlotData sessionSlot, ActorOperationSessionBinding session,
            SteamP2PManager transport, SteamLobbyManager lobby, ulong localActorSteamId,
            ulong worldGenerationId, PlatformSpecific.OnSaveCompleteDelegate completeOnce,
            NewCampaignSave asNew, bool automatic)
        {
            IManagedSlotTypedSave route = TypedHostSaveRoute;
            if (route == null) return false;
            bool enabled;
            try { enabled = route.IsEnabled; }
            catch (Exception) { enabled = false; }
            if (!enabled || (!IsTheHostTheWholeRoster(transport) && !CanSaveWithPeers(route)))
                return false;

            ShowSavingIndicator(true);
            try
            {
                GJTimer.AddTimer(0f, delegate
                {
                    RunTypedCheckpoint(route, pickedSlot, save, game, sessionSlot, session,
                        transport, lobby, localActorSteamId, worldGenerationId, completeOnce,
                        asNew, automatic);
                });
                return true;
            }
            catch (Exception exception)
            {
                ShowSavingIndicator(false);
                CoopMod.Logger.LogWarning("[SaveFork] The typed host save could not be " +
                    "scheduled, so the redirect saves this call: " + exception.GetType().Name +
                    ": " + exception.Message);
                return false;
            }
        }

        // Safety rule: with any remote peer admitted the roster is more than the host, and
        // no other player's character record can reach the host at save time yet, so
        // today's redirect stands whatever the setting says.
        private static bool IsTheHostTheWholeRoster(SteamP2PManager transport) =>
            transport != null && transport.CompletedLobbyPeerAdmissionCount == 0;

        // With peers admitted, only a route that has rounds enabled saves them; any other route, and a
        // route that cannot say, leaves the call to the redirect.
        private static bool CanSaveWithPeers(IManagedSlotTypedSave route)
        {
            if (!(route is IManagedSlotTypedSaveRound rounds)) return false;
            try { return rounds.IsRoundEnabled; }
            catch (Exception) { return false; }
        }

        private static void RunTypedCheckpoint(IManagedSlotTypedSave route,
            SaveSlotData pickedSlot, GameSave save, MainGame game, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, SteamP2PManager transport,
            SteamLobbyManager lobby, ulong localActorSteamId, ulong worldGenerationId,
            PlatformSpecific.OnSaveCompleteDelegate completeOnce, NewCampaignSave asNew,
            bool automatic)
        {
            // The same custody the redirect's deferred write holds: the host, the game, the
            // session slot, the binding, the lobby, the actor and the world generation that
            // were validated when the save was asked for.
            if (!IsForkableHostSave(pickedSlot, save, out MainGame currentGame,
                    out SaveSlotData currentSessionSlot,
                    out ActorOperationSessionBinding currentSession,
                    out SteamP2PManager currentTransport, out SteamLobbyManager currentLobby,
                    out ulong currentActor, out ulong currentWorldGenerationId,
                    out string refusal) ||
                !ReferenceEquals(currentGame, game) ||
                !ReferenceEquals(currentSessionSlot, sessionSlot) ||
                !ReferenceEquals(currentSession, session) ||
                !ReferenceEquals(currentTransport, transport) ||
                !ReferenceEquals(currentLobby, lobby) ||
                currentActor != localActorSteamId ||
                currentWorldGenerationId != worldGenerationId)
            {
                ShowSavingIndicator(false);
                CoopMod.Logger.LogWarning("[SaveFork] The typed host save was dropped: " +
                    (string.IsNullOrEmpty(refusal) ? "the session changed" : refusal));
                if (asNew != null)
                {
                    FinishNewCampaignSave(TypedHostSaveAnswer.NotSaved("the session changed",
                        "the game session changed"), asNew, pickedSlot, completeOnce);
                    return;
                }
                completeOnce(null);
                return;
            }

            // An automatic save goes to the Auto Save: a save of the running game when the running
            // game is the Auto Save (or a new game not saved yet), else a separate new save that
            // becomes the Auto Save. The running game's named save is never written by it.
            NewCampaignSave autoContinuation = null;
            if (asNew == null && automatic)
            {
                asNew = DecideAutomaticSaveOf(sessionSlot.filename_no_extension,
                    out autoContinuation);
            }

            if (asNew != null)
            {
                RunNewCampaignSave(route, asNew, pickedSlot, save, game, sessionSlot, session,
                    transport, completeOnce);
                return;
            }
            if (autoContinuation != null) labellingNewCampaignSave = autoContinuation;

            // Peers are admitted. With rounds enabled the host's save is a record round that begins
            // here and finishes from the round's pump (a round that commits nothing cancels the save,
            // see FinishTypedRound); without them a peer admitted since the save was asked for keeps
            // today's redirect.
            if (!IsTheHostTheWholeRoster(transport))
            {
                if (CanSaveWithPeers(route))
                {
                    BeginTypedRound((IManagedSlotTypedSaveRound)route, pickedSlot, save, game,
                        sessionSlot, session, transport, lobby, localActorSteamId,
                        worldGenerationId, completeOnce, autoContinuation);
                    return;
                }
                EndAutomaticContinuation(autoContinuation, TypedHostSaveAnswer.NotAttempted);
                ShowSavingIndicator(false);
                ScheduleRedirect(pickedSlot, save, game, sessionSlot, session, transport,
                    lobby, localActorSteamId, worldGenerationId, completeOnce);
                return;
            }

            TypedHostSaveAnswer answer;
            try
            {
                answer = route.Save(game, save, sessionSlot, session) ??
                    TypedHostSaveAnswer.NotAttempted;
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[SaveFork] The typed host save threw: " +
                    exception.GetType().Name + ": " + exception.Message);
                answer = TypedHostSaveAnswer.CommitUncertain("it failed unexpectedly (" +
                    exception.GetType().Name + ")",
                    "something unexpected happened inside the game (see the log)");
            }
            EndAutomaticContinuation(autoContinuation, answer);
            FinishTypedCheckpoint(answer, pickedSlot, save, game, sessionSlot, session, transport,
                lobby, localActorSteamId, worldGenerationId, completeOnce);
        }

        // How one typed save ended, whichever way it ran: the indicator is cleared and the caller is
        // answered once, by the checkpoint, by a failure that committed nothing, or by the redirect.
        private static void FinishTypedCheckpoint(TypedHostSaveAnswer answer,
            SaveSlotData pickedSlot, GameSave save, MainGame game, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, SteamP2PManager transport,
            SteamLobbyManager lobby, ulong localActorSteamId, ulong worldGenerationId,
            PlatformSpecific.OnSaveCompleteDelegate completeOnce)
        {
            ShowSavingIndicator(false);

            switch (answer.Kind)
            {
                case TypedHostSaveKind.Saved:
                    CoopMod.Logger.LogInfo("[SaveFork] The native save of managed slot " +
                        pickedSlot.filename_no_extension +
                        " was saved as a campaign checkpoint");
                    completeOnce(pickedSlot);
                    return;

                case TypedHostSaveKind.CommittedSlotOwed:
                    // A head committed (or an earlier head still owes its slot): it is the save.
                    // Writing a second copy now would fork the campaign, so the caller is told the
                    // slot did not finish. The kind does not say a head committed in this call: the
                    // message does.
                    CoopMod.Logger.LogWarning("[SaveFork] The save did not finish and no separate " +
                        "co-op save was written (a campaign checkpoint head may or may not have " +
                        "committed): " + answer.Message);
                    TellTheHost("[System] " + answer.Message);
                    completeOnce(null);
                    return;

                case TypedHostSaveKind.NotSaved:
                case TypedHostSaveKind.CommitUncertain:
                    CoopMod.Logger.LogWarning("[SaveFork] The campaign checkpoint save was not " +
                        "made, so the redirect saves this call: " + answer.Message);
                    // The log line above has the whole technical reason; the chat line says it in
                    // plain words, with the players named by the lobby's names, and keeps its start.
                    TellTheHost("[System] The campaign checkpoint save was not made (" +
                        Shorten(answer.PlainMessage, ChatReasonCharacters) +
                        "); this save went to a separate co-op save instead.");
                    break;
            }

            ScheduleRedirect(pickedSlot, save, game, sessionSlot, session, transport, lobby,
                localActorSteamId, worldGenerationId, completeOnce);
        }

        // The round begins on the tick; its answer arrives later, once, from the round's pump (or
        // at once). A saved head and a committed head whose slot is owed end as a single-frame save's
        // do; anything else ends the save (FinishTypedRound).
        private static void BeginTypedRound(IManagedSlotTypedSaveRound rounds,
            SaveSlotData pickedSlot, GameSave save, MainGame game, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, SteamP2PManager transport,
            SteamLobbyManager lobby, ulong localActorSteamId, ulong worldGenerationId,
            PlatformSpecific.OnSaveCompleteDelegate completeOnce,
            NewCampaignSave autoContinuation)
        {
            int finished = 0;
            Action<TypedHostSaveAnswer> finish = delegate(TypedHostSaveAnswer answer)
            {
                if (Interlocked.Exchange(ref finished, 1) != 0) return;
                EndAutomaticContinuation(autoContinuation, answer ?? TypedHostSaveAnswer.NotAttempted);
                FinishTypedRound(answer ?? TypedHostSaveAnswer.NotAttempted, pickedSlot, save,
                    game, sessionSlot, session, transport, lobby, localActorSteamId,
                    worldGenerationId, completeOnce);
            };

            TypedHostSaveAnswer immediate;
            bool begun;
            try { begun = rounds.TryBegin(game, save, sessionSlot, session, finish, out immediate); }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[SaveFork] The typed host round threw: " +
                    exception.GetType().Name + ": " + exception.Message);
                begun = false;
                immediate = TypedHostSaveAnswer.CommitUncertain("it failed unexpectedly (" +
                    exception.GetType().Name + ")",
                    "something unexpected happened inside the game (see the log)");
            }
            if (!begun) finish(immediate);
        }

        // How a record round of more than the host ended. A saved head and a committed head whose slot
        // is owed are the single-frame save's own endings. Any other answer committed nothing, and the
        // user's decision is that such a round cancels the save, whatever the cause: the world is already
        // thawed (the round thawed everyone before it answered), no co-op save is written, the caller
        // fails once, and the host reads why in plain words, by the lobby's names ("The save was
        // cancelled: Alex did not answer in time."). The host alone keeps the redirect
        // (FinishTypedCheckpoint).
        private static void FinishTypedRound(TypedHostSaveAnswer answer,
            SaveSlotData pickedSlot, GameSave save, MainGame game, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, SteamP2PManager transport,
            SteamLobbyManager lobby, ulong localActorSteamId, ulong worldGenerationId,
            PlatformSpecific.OnSaveCompleteDelegate completeOnce)
        {
            if (answer.Kind == TypedHostSaveKind.Saved ||
                answer.Kind == TypedHostSaveKind.CommittedSlotOwed)
            {
                FinishTypedCheckpoint(answer, pickedSlot, save, game, sessionSlot, session, transport,
                    lobby, localActorSteamId, worldGenerationId, completeOnce);
                return;
            }

            ShowSavingIndicator(false);
            CoopMod.Logger.LogWarning("[SaveFork] The multiplayer save was cancelled, so no co-op " +
                "save was written for this call: " + answer.Message);
            TellTheHost("[System] " + TypedHostSaveAnswer.CancelledLine(
                Shorten(answer.PlainMessage, ChatReasonCharacters)));
            completeOnce(null);
        }

        // ------------------------------------------------------------------------
        // A named new save (a separate new campaign)

        /// <summary>
        /// One named new save the host asked for from the save menu: the save call it wraps, the
        /// name it is labelled with, and the id of the new campaign it becomes.
        /// </summary>
        internal sealed class NewCampaignSave
        {
            internal NewCampaignSave(string slotFile, string label)
                : this(slotFile, label, Guid.NewGuid(), false)
            {
            }

            internal NewCampaignSave(string slotFile, string label, Guid campaignId, bool automatic)
            {
                SlotFile = slotFile;
                Label = label;
                CampaignId = campaignId;
                IsAutomatic = automatic;
            }

            internal string SlotFile { get; }
            internal string Label { get; }

            /// <summary>The new campaign's id; empty for an automatic save of the running game.</summary>
            internal Guid CampaignId { get; }

            /// <summary>An automatic save: it goes to the Auto Save.</summary>
            internal bool IsAutomatic { get; }
        }

        // ------------------------------------------------------------------------
        // Automatic saves (the Auto Save)

        /// <summary>
        /// The product's choice for an automatic save of the running game's save file
        /// <paramref name="runningFile"/>: <paramref name="newCampaignId"/> stays empty to save the
        /// running game, or names the separate new save it becomes; <paramref name="label"/> labels
        /// the save written. A build without it saves the running game, unlabelled.
        /// </summary>
        static partial void DecideAutomaticSave(string runningFile, ref Guid newCampaignId,
            ref string label);

        /// <summary>
        /// Called once after an automatic save of <paramref name="runningFile"/> ended:
        /// <paramref name="saved"/> when the save it went to (the new save
        /// <paramref name="newCampaignId"/>, or the running game's when empty) was written.
        /// </summary>
        static partial void FinishAutomaticSave(string runningFile, Guid newCampaignId, bool saved);

        // A separate new save for the automatic save, or null with the labelled save of the running
        // game in continuation (null too when there is no label to put on it).
        private static NewCampaignSave DecideAutomaticSaveOf(string runningFile,
            out NewCampaignSave continuation)
        {
            continuation = null;
            Guid newCampaignId = Guid.Empty;
            string label = null;
            try { DecideAutomaticSave(runningFile, ref newCampaignId, ref label); }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[SaveFork] The automatic save could not be placed, so " +
                    "it saves the running game: " + exception.GetType().Name + ": " + exception.Message);
                newCampaignId = Guid.Empty;
                label = null;
            }
            if (newCampaignId != Guid.Empty)
                return new NewCampaignSave(runningFile, label, newCampaignId, true);
            continuation = new NewCampaignSave(runningFile, label, Guid.Empty, true);
            return null;
        }

        // How an automatic save of the running game ended: its label is taken off, and a save that
        // was written makes the running game the Auto Save.
        private static void EndAutomaticContinuation(NewCampaignSave continuation,
            TypedHostSaveAnswer answer)
        {
            if (continuation == null) return;
            if (ReferenceEquals(labellingNewCampaignSave, continuation)) labellingNewCampaignSave = null;
            NoteAutomaticSaveEnded(continuation, answer != null && answer.Kind == TypedHostSaveKind.Saved);
        }

        private static void NoteAutomaticSaveEnded(NewCampaignSave automatic, bool saved)
        {
            try { FinishAutomaticSave(automatic.SlotFile, automatic.CampaignId, saved); }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[SaveFork] The Auto Save could not be recorded: " +
                    exception.GetType().Name + ": " + exception.Message);
            }
        }

        /// <summary>
        /// For a save another player asked for: the same choice as for the host's own automatic save.
        /// Returns the save in progress (its label is put on the capture), whose
        /// <see cref="NewCampaignSave.CampaignId"/> is the separate new save to make, or empty to
        /// save the running game. <see cref="EndRequestedAutomaticSave"/> ends it once.
        /// </summary>
        internal static NewCampaignSave BeginRequestedAutomaticSave(string runningFile)
        {
            if (string.IsNullOrEmpty(runningFile)) return null;
            NewCampaignSave asNew = DecideAutomaticSaveOf(runningFile, out NewCampaignSave continuation);
            NewCampaignSave chosen = asNew ?? continuation;
            labellingNewCampaignSave = chosen;
            return chosen;
        }

        internal static void EndRequestedAutomaticSave(NewCampaignSave chosen, bool saved)
        {
            if (chosen == null) return;
            if (ReferenceEquals(labellingNewCampaignSave, chosen)) labellingNewCampaignSave = null;
            NoteAutomaticSaveEnded(chosen, saved);
        }

        // ------------------------------------------------------------------------
        // A save the player picked in the save menu

        // Set only for the length of the save menu's own call to save over a row (main thread).
        private static string requestedMenuSaveFile;

        /// <summary>
        /// Makes the save call made inside the returned scope the player's own save over the row of
        /// save file <paramref name="file"/> (not an automatic save). The scope ends when the call
        /// returns.
        /// </summary>
        internal static IDisposable BeginMenuSave(string file)
        {
            requestedMenuSaveFile = file;
            return new MenuSaveScope(file);
        }

        private sealed class MenuSaveScope : IDisposable
        {
            private string file;

            internal MenuSaveScope(string owned) { file = owned; }

            public void Dispose()
            {
                if (file != null && string.Equals(requestedMenuSaveFile, file, StringComparison.Ordinal))
                    requestedMenuSaveFile = null;
                file = null;
            }
        }

        private static bool TakeMenuSave(SaveSlotData slot)
        {
            string file = requestedMenuSaveFile;
            requestedMenuSaveFile = null;
            return file != null && slot != null &&
                string.Equals(file, slot.filename_no_extension, StringComparison.Ordinal);
        }

        // Set only for the length of the one save-menu call that asked for a new save (main thread).
        private static NewCampaignSave requestedNewCampaignSave;

        // The new save whose capture is running: its name labels the private copy of the running
        // game's slot that the capture prepares, and nothing else.
        private static NewCampaignSave labellingNewCampaignSave;

        /// <summary>
        /// Makes the save call made inside the returned scope a named new save of the running game
        /// (save file <paramref name="file"/>) labelled <paramref name="label"/>, instead of a save
        /// over it. The scope ends when the call returns: a save it did not reach (and every later
        /// save) is an ordinary one.
        /// </summary>
        internal static IDisposable BeginNewCampaignSave(string file, string label)
        {
            var request = new NewCampaignSave(file, label);
            requestedNewCampaignSave = request;
            return new NewCampaignSaveScope(request);
        }

        private sealed class NewCampaignSaveScope : IDisposable
        {
            private NewCampaignSave request;

            internal NewCampaignSaveScope(NewCampaignSave owned) { request = owned; }

            public void Dispose()
            {
                if (request != null && ReferenceEquals(requestedNewCampaignSave, request))
                    requestedNewCampaignSave = null;
                request = null;
            }
        }

        // The new save asked for by the call in progress, taken once, only for its own save file.
        private static NewCampaignSave TakeNewCampaignSave(SaveSlotData slot)
        {
            NewCampaignSave request = requestedNewCampaignSave;
            requestedNewCampaignSave = null;
            if (request == null || slot == null ||
                !string.Equals(request.SlotFile, slot.filename_no_extension, StringComparison.Ordinal))
                return null;
            return request;
        }

        /// <summary>
        /// The name of the new save whose capture is running, for the slot file
        /// <paramref name="filename"/> it captures; false for every other save.
        /// </summary>
        internal static bool TryGetNewCampaignSaveLabel(string filename, out string label)
        {
            label = null;
            NewCampaignSave labelling = labellingNewCampaignSave;
            if (labelling == null || string.IsNullOrEmpty(labelling.Label) ||
                !string.Equals(filename, labelling.SlotFile, StringComparison.Ordinal))
                return false;
            label = labelling.Label;
            return true;
        }

        private static void RunNewCampaignSave(IManagedSlotTypedSave route, NewCampaignSave asNew,
            SaveSlotData pickedSlot, GameSave save, MainGame game, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, SteamP2PManager transport,
            PlatformSpecific.OnSaveCompleteDelegate completeOnce)
        {
            if (!(route is IManagedSlotTypedSaveNewCampaign newSaves))
            {
                FinishNewCampaignSave(TypedHostSaveAnswer.NotSaved(
                        "this build cannot make separate co-op saves",
                        "this build cannot make separate co-op saves"),
                    asNew, pickedSlot, completeOnce);
                return;
            }

            CoopMod.Logger.LogInfo("[SaveFork] Saving the running game as the new " +
                (asNew.IsAutomatic ? "Auto Save" : "save") + " \"" + asNew.Label +
                "\" (campaign " + asNew.CampaignId.ToString("N") + ")");
            labellingNewCampaignSave = asNew;
            if (!IsTheHostTheWholeRoster(transport))
            {
                if (!CanSaveWithPeers(route))
                {
                    FinishNewCampaignSave(TypedHostSaveAnswer.NotSaved(
                            "saving with other players is switched off",
                            "saving with other players is switched off"),
                        asNew, pickedSlot, completeOnce);
                    return;
                }
                int finished = 0;
                Action<TypedHostSaveAnswer> finish = delegate(TypedHostSaveAnswer answer)
                {
                    if (Interlocked.Exchange(ref finished, 1) != 0) return;
                    FinishNewCampaignSave(answer ?? TypedHostSaveAnswer.NotAttempted, asNew,
                        pickedSlot, completeOnce);
                };
                TypedHostSaveAnswer immediate;
                bool begun;
                try
                {
                    begun = newSaves.TryBeginAsNewCampaign(game, save, sessionSlot, session,
                        asNew.CampaignId, finish, out immediate);
                }
                catch (Exception exception)
                {
                    CoopMod.Logger.LogWarning("[SaveFork] The new save's round threw: " +
                        exception.GetType().Name + ": " + exception.Message);
                    begun = false;
                    immediate = TypedHostSaveAnswer.CommitUncertain("it failed unexpectedly (" +
                        exception.GetType().Name + ")",
                        "something unexpected happened inside the game (see the log)");
                }
                if (!begun) finish(immediate);
                return;
            }

            TypedHostSaveAnswer alone;
            try
            {
                alone = newSaves.SaveAsNewCampaign(game, save, sessionSlot, session,
                    asNew.CampaignId) ?? TypedHostSaveAnswer.NotAttempted;
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[SaveFork] The new save threw: " +
                    exception.GetType().Name + ": " + exception.Message);
                alone = TypedHostSaveAnswer.CommitUncertain("it failed unexpectedly (" +
                    exception.GetType().Name + ")",
                    "something unexpected happened inside the game (see the log)");
            }
            FinishNewCampaignSave(alone, asNew, pickedSlot, completeOnce);
        }

        // How a named new save ended. It never falls back to another kind of save: the running
        // game's own save and every other save are left exactly as they were whatever happened.
        private static void FinishNewCampaignSave(TypedHostSaveAnswer answer, NewCampaignSave asNew,
            SaveSlotData pickedSlot, PlatformSpecific.OnSaveCompleteDelegate completeOnce)
        {
            if (ReferenceEquals(labellingNewCampaignSave, asNew)) labellingNewCampaignSave = null;
            ShowSavingIndicator(false);
            if (asNew.IsAutomatic)
            {
                FinishAutomaticNewSave(answer, asNew, pickedSlot, completeOnce);
                return;
            }
            string name = "\"" + asNew.Label + "\"";
            switch (answer.Kind)
            {
                case TypedHostSaveKind.Saved:
                    CoopMod.Logger.LogInfo("[SaveFork] Saved the new save " + name + " (campaign " +
                        asNew.CampaignId.ToString("N") + ")");
                    TellTheHost("[System] Saved " + name + " as a new save. Your other saves were kept.");
                    completeOnce(pickedSlot);
                    return;

                case TypedHostSaveKind.CommittedSlotOwed:
                    CoopMod.Logger.LogWarning("[SaveFork] The new save " + name + " was stored but " +
                        "its save file was not written: " + answer.Message);
                    TellTheHost("[System] The new save " + name + " was stored, but its save file " +
                        "could not be written yet; restarting the game finishes it. Your other " +
                        "saves were kept.");
                    completeOnce(null);
                    return;

                default:
                    string why = string.IsNullOrEmpty(answer.PlainMessage)
                        ? "it could not be started" : answer.PlainMessage;
                    CoopMod.Logger.LogWarning("[SaveFork] The new save " + name + " was not made: " +
                        (string.IsNullOrEmpty(answer.Message) ? why : answer.Message));
                    TellTheHost("[System] The new save " + name + " was not made (" +
                        Shorten(why, ChatReasonCharacters) + "). Your other saves were kept.");
                    completeOnce(null);
                    return;
            }
        }

        // An automatic save of a named save's game went to a separate new Auto Save. The named save
        // is never written instead: an Auto Save that was not made is only reported.
        private static void FinishAutomaticNewSave(TypedHostSaveAnswer answer, NewCampaignSave asNew,
            SaveSlotData pickedSlot, PlatformSpecific.OnSaveCompleteDelegate completeOnce)
        {
            bool saved = answer.Kind == TypedHostSaveKind.Saved;
            NoteAutomaticSaveEnded(asNew, saved);
            if (saved)
            {
                CoopMod.Logger.LogInfo("[SaveFork] Saved the Auto Save (campaign " +
                    asNew.CampaignId.ToString("N") + ")");
                completeOnce(pickedSlot);
                return;
            }
            string why = string.IsNullOrEmpty(answer.PlainMessage)
                ? "it could not be started" : answer.PlainMessage;
            CoopMod.Logger.LogWarning("[SaveFork] The Auto Save was not made: " +
                (string.IsNullOrEmpty(answer.Message) ? why : answer.Message));
            TellTheHost(answer.Kind == TypedHostSaveKind.CommittedSlotOwed
                ? "[System] The Auto Save was stored, but its save file could not be written yet; " +
                    "restarting the game finishes it."
                : "[System] The Auto Save was not made (" + Shorten(why, ChatReasonCharacters) + ").");
            completeOnce(null);
        }

        // The native SaveGame shows its saving indicator from the moment it is asked.
        private static void ShowSavingIndicator(bool show)
        {
            try { GUIElements.me?.ShowSavingStatus(show); }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[SaveFork] Saving indicator: " +
                    exception.GetType().Name + ": " + exception.Message);
            }
        }

        private const int ChatReasonCharacters = 170;

        private static string Shorten(string text, int maximum)
            => string.IsNullOrEmpty(text) || text.Length <= maximum
                ? text : text.Substring(0, maximum) + "...";

        private static void TellTheHost(string line)
        {
            try { ChatManager.AddMessage(line); }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[SaveFork] Typed save notice: " +
                    exception.GetType().Name + ": " + exception.Message);
            }
        }

        private static void WriteForkedSave(SaveSlotData pickedSlot, GameSave save,
            MainGame game, SaveSlotData sessionSlot, ActorOperationSessionBinding session,
            SteamP2PManager transport, SteamLobbyManager lobby,
            ulong localActorSteamId, ulong worldGenerationId,
            PlatformSpecific.OnSaveCompleteDelegate completeOnce)
        {
            ManagedSlotForkWrite write = null;
            try
            {
                if (!IsForkableHostSave(pickedSlot, save, out MainGame currentGame,
                        out SaveSlotData currentSessionSlot,
                        out ActorOperationSessionBinding currentSession,
                        out SteamP2PManager currentTransport,
                        out SteamLobbyManager currentLobby, out ulong currentActor,
                        out ulong currentWorldGenerationId, out string refusal) ||
                    !ReferenceEquals(currentGame, game) ||
                    !ReferenceEquals(currentSessionSlot, sessionSlot) ||
                    !ReferenceEquals(currentSession, session) ||
                    !ReferenceEquals(currentTransport, transport) ||
                    !ReferenceEquals(currentLobby, lobby) ||
                    currentActor != localActorSteamId ||
                    currentWorldGenerationId != worldGenerationId)
                {
                    CoopMod.Logger.LogWarning("[SaveFork] The redirected save was dropped: " +
                        (string.IsNullOrEmpty(refusal) ? "the session changed" : refusal));
                    completeOnce(null);
                    return;
                }
                if (!TryGetForkTarget(game, save, sessionSlot, session, transport,
                        lobby, localActorSteamId, worldGenerationId,
                        out ManagedSlotForkTarget target, out string allocationError))
                {
                    CoopMod.Logger.LogWarning("[SaveFork] No free co-op save slot was " +
                        "available for the redirected save: " + allocationError);
                    completeOnce(null);
                    return;
                }
                if (!TryBeginManagedSlotForkWrite(target, pickedSlot, completeOnce,
                        out write, out string writeError))
                {
                    CoopMod.Logger.LogWarning("[SaveFork] The redirected save could not be " +
                        "tracked: " + writeError);
                    completeOnce(null);
                    return;
                }

                ManualSaveNativeWriteCoordinator.RegisterAdditionalWriteGuard(write);
                try
                {
                    PlatformSpecific.SaveGame(write.Slot, save,
                        write.RecordNativeCallback);
                }
                catch (Exception exception)
                {
                    write.CancelBeforeNativeEntry("the native save could not be dispatched: " +
                        exception.GetType().Name + ": " + exception.Message);
                }
            }
            catch (Exception exception)
            {
                if (write != null)
                    write.CancelBeforeNativeEntry("the redirected save could not be started: " +
                        exception.GetType().Name + ": " + exception.Message);
                else
                {
                    CoopMod.Logger.LogWarning("[SaveFork] The redirected save failed: " +
                        exception.GetType().Name + ": " + exception.Message);
                    completeOnce(null);
                }
            }
        }

        private static bool TryBeginManagedSlotForkWrite(ManagedSlotForkTarget target,
            SaveSlotData pickedSlot,
            PlatformSpecific.OnSaveCompleteDelegate completeOnce,
            out ManagedSlotForkWrite write, out string error)
        {
            write = null;
            error = null;
            if (!target.TryBeginWrite(out long targetWriteLeaseId, out error)) return false;
            bool transferWriteLease = false;
            try
            {
                if (!IsForkTargetCurrent(target, out error)) return false;
                string folder = PlatformSpecific.GetSaveFolder();
                if (string.IsNullOrWhiteSpace(folder))
                {
                    error = "the native save folder is unavailable";
                    return false;
                }
                if (!ExclusiveSaveSlotClaim.IsHeld(target.ForkSlotClaim, folder,
                        ForkSlotNamespace, target.ForkSlotNumber))
                {
                    error = "this session's exclusive claim on its co-op save slot is no longer held";
                    return false;
                }
                string dataPath = Path.GetFullPath(Path.Combine(folder,
                    target.ForkSlotName + ".dat"));
                if (!ForkDataFileSnapshot.TryRead(dataPath,
                        out ForkDataFileSnapshot beforeData, out error))
                    return false;
                write = new ManagedSlotForkWrite(target, pickedSlot, completeOnce,
                    dataPath, beforeData, targetWriteLeaseId);
                if (!IsForkTargetCurrent(target, out error))
                {
                    write = null;
                    return false;
                }
                transferWriteLease = true;
                return true;
            }
            catch (Exception exception)
            {
                error = "the redirected .dat target could not be captured: " +
                    exception.GetType().Name + ": " + exception.Message;
                return false;
            }
            finally
            {
                if (!transferWriteLease) target.EndWrite(targetWriteLeaseId);
            }
        }

        /// <summary>
        /// The running game's own save into the session's own managed slot, on
        /// the authenticated host of the current session binding, with its
        /// native world generation current.
        /// </summary>
        private static bool IsForkableHostSave(SaveSlotData slot, GameSave save,
            out MainGame game, out SaveSlotData sessionSlot,
            out ActorOperationSessionBinding session,
            out SteamP2PManager transport, out SteamLobbyManager lobby,
            out ulong localActorSteamId, out ulong worldGenerationId,
            out string refusal)
        {
            game = MainGame.me;
            sessionSlot = game?.save_slot;
            session = null;
            transport = SteamP2PManager.Instance;
            lobby = SteamLobbyManager.Instance;
            localActorSteamId = 0UL;
            worldGenerationId = 0UL;
            refusal = "it is not the running game's own save of its session slot";
            if (game == null || !MainGame.game_started || save == null ||
                !ReferenceEquals(game.save, save) || !IsSessionSlot(sessionSlot, slot))
                return false;
            ActorOperationSessionBinding binding = transport?.WorldEntryAdmissionSession;
            refusal = "this peer is not the authenticated host of the current session";
            if (binding == null || binding.Role != ActorOperationSessionRole.Host ||
                binding.LocalActorSteamId == 0UL ||
                binding.LocalActorSteamId != binding.HostSteamId ||
                lobby == null || !lobby.IsInLobby || !lobby.IsHost ||
                lobby.CurrentLobbyID.m_SteamID != binding.LobbyId)
                return false;
            refusal = "the session's native world generation is not current";
            worldGenerationId = transport.ActiveWorldGenerationId;
            if (worldGenerationId == 0UL) return false;

            refusal = "the authenticated actor or lobby owner no longer matches the host binding";
            if (!SteamManager.Initialized) return false;
            ulong currentLocalActor = SteamUser.GetSteamID().m_SteamID;
            ulong currentLobbyOwner =
                SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID).m_SteamID;
            if (currentLocalActor != binding.LocalActorSteamId ||
                currentLobbyOwner != binding.HostSteamId ||
                !IsCapturedHostSessionStillCurrent(game, save, slot, sessionSlot,
                    binding, transport, lobby, binding.LocalActorSteamId,
                    worldGenerationId))
                return false;
            refusal = string.Empty;
            session = binding;
            localActorSteamId = binding.LocalActorSteamId;
            return true;
        }

        private static bool IsCapturedHostSessionStillCurrent(MainGame game,
            GameSave save, SaveSlotData requestedSlot, SaveSlotData sessionSlot,
            ActorOperationSessionBinding binding, SteamP2PManager transport,
            SteamLobbyManager lobby, ulong localActorSteamId,
            ulong worldGenerationId)
        {
            if (game == null || transport == null || lobby == null || binding == null ||
                !transport.IsCurrentWorldEntryAdmissionSession(binding))
                return false;

            // The session admission query above may perform callback-capable
            // owner/actor checks. Re-read every passive owner boundary after
            // it, rather than trusting references observed before the query.
            return MainGame.game_started && ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save, save) &&
                ReferenceEquals(game.save_slot, sessionSlot) &&
                IsSessionSlot(sessionSlot, requestedSlot) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, binding) &&
                transport.ActiveWorldGenerationId == worldGenerationId &&
                binding.LobbyId == lobby.CurrentLobbyID.m_SteamID &&
                binding.LocalActorSteamId == localActorSteamId &&
                binding.LocalActorSteamId == binding.HostSteamId &&
                lobby.IsInLobby && lobby.IsHost &&
                ActorOperationSession.TryGetLobbyBinding(binding.LobbyId,
                    out ActorOperationSessionBinding currentBinding) &&
                ReferenceEquals(currentBinding, binding);
        }

        private static bool IsForkTargetPassiveCurrent(ManagedSlotForkTarget target,
            SaveSlotData pickedSlot, SaveSlotData forkSlot, long writeLeaseId,
            ManagedSlotForkWrite write, bool requireNonterminal, out string error)
        {
            string nativeFolder;
            try { nativeFolder = PlatformSpecific.GetSaveFolder(); }
            catch
            {
                error = "the redirected save folder could not be rechecked";
                return false;
            }
            bool isCurrent = target != null && target.Save != null && target.Session != null &&
                target.Transport != null && target.Lobby != null && write != null &&
                (!requireNonterminal || !write.IsTerminal) &&
                managedSlotForkTargets.TryGetValue(target.Save,
                    out ManagedSlotForkTarget current) && ReferenceEquals(current, target) &&
                target.OwnsWrite(writeLeaseId) && MainGame.game_started &&
                ReferenceEquals(MainGame.me, target.Game) &&
                ReferenceEquals(target.Game.save, target.Save) &&
                ReferenceEquals(target.Game.save_slot, target.SessionSlot) &&
                IsSessionSlot(target.SessionSlot, pickedSlot) &&
                ReferenceEquals(SteamP2PManager.Instance, target.Transport) &&
                ReferenceEquals(SteamLobbyManager.Instance, target.Lobby) &&
                ReferenceEquals(target.Transport.WorldEntryAdmissionSession, target.Session) &&
                target.Transport.ActiveWorldGenerationId == target.WorldGenerationId &&
                target.Session.LobbyId == target.Lobby.CurrentLobbyID.m_SteamID &&
                target.Session.LocalActorSteamId == target.LocalActorSteamId &&
                target.Session.LocalActorSteamId == target.Session.HostSteamId &&
                target.Lobby.IsInLobby && target.Lobby.IsHost &&
                ActorOperationSession.TryGetLobbyBinding(target.Session.LobbyId,
                    out ActorOperationSessionBinding currentSession) &&
                ReferenceEquals(currentSession, target.Session) &&
                write.IsCapturedGuiCurrent &&
                forkSlot != null &&
                string.Equals(forkSlot.filename_no_extension, target.ForkSlotName,
                    StringComparison.Ordinal) &&
                ReferenceEquals(forkSlot.linked_save, target.Save) &&
                ReferenceEquals(write.Slot, forkSlot) &&
                ManualSaveNativeWriteCoordinator.IsAdditionalWriteGuardCurrent(write) &&
                ExclusiveSaveSlotClaim.IsHeld(target.ForkSlotClaim, nativeFolder,
                    ForkSlotNamespace, target.ForkSlotNumber);
            error = isCurrent ? null :
                "the redirected write lost its exact passive owner or slot fence";
            return isCurrent;
        }

        /// <summary>
        /// The save menu lists slot objects read fresh from disk, so its entry
        /// for the session's managed slot is another object with the same
        /// name. The redirect never writes that slot, so its exact managed name
        /// identifies the session slot.
        /// </summary>
        private static bool IsSessionSlot(SaveSlotData sessionSlot, SaveSlotData slot) =>
            sessionSlot != null && slot != null &&
            (ReferenceEquals(sessionSlot, slot) ||
             (CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                  sessionSlot.filename_no_extension) &&
              string.Equals(sessionSlot.filename_no_extension, slot.filename_no_extension,
                  StringComparison.Ordinal)));

        /// <summary>
        /// A client's own materialized slot is refused every night by design,
        /// so it is only logged. Anyone else is told once per save that the
        /// progress was not saved.
        /// </summary>
        private static void ReportRefusedManagedSave(SaveSlotData slot, GameSave save,
            string refusal)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            bool client = SteamP2PManager.Instance?.WorldEntryAdmissionSession?.Role ==
                    ActorOperationSessionRole.Client ||
                (lobby != null && lobby.IsInLobby && !lobby.IsHost);
            string message = "[SaveFork] Refused a native save of managed campaign slot " +
                slot.filename_no_extension + ": " + refusal;
            if (client)
            {
                CoopMod.Logger.LogInfo(message);
                return;
            }
            CoopMod.Logger.LogWarning(message);
            try
            {
                if (save == null || managedSlotRefusalNotices.TryGetValue(save, out _)) return;
                managedSlotRefusalNotices.Add(save, new object());
                ChatManager.AddMessage("[System] Progress was not saved: a campaign's " +
                    "checkpoint save is only saved, into a separate co-op save, while you " +
                    "host its running session.");
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[SaveFork] Refusal notice: " +
                    exception.GetType().Name + ": " + exception.Message);
            }
        }

        private static bool IsForkTargetCurrent(ManagedSlotForkTarget target,
            out string error)
        {
            error = "the fork target no longer belongs to this active session";
            if (target == null ||
                !managedSlotForkTargets.TryGetValue(target.Save,
                    out ManagedSlotForkTarget current) ||
                !ReferenceEquals(current, target)) return false;
            if (!IsForkTargetClaimCurrent(target, out error) ||
                !IsForkableHostSave(target.SessionSlot, target.Save,
                    out MainGame game, out SaveSlotData sessionSlot,
                    out ActorOperationSessionBinding session,
                    out SteamP2PManager transport, out SteamLobbyManager lobby,
                    out ulong localActorSteamId, out ulong worldGenerationId,
                    out error) ||
                !target.Matches(game, target.Save, sessionSlot, session, transport,
                    lobby, localActorSteamId, worldGenerationId))
                return false;
            return IsForkTargetClaimCurrent(target, out error);
        }

        private static bool IsForkTargetClaimCurrent(ManagedSlotForkTarget target,
            out string error)
        {
            error = "the session's exact co-op save-slot claim is no longer held";
            if (target == null || target.ForkSlotClaim == null) return false;
            string folder;
            try { folder = PlatformSpecific.GetSaveFolder(); }
            catch { return false; }
            if (!ExclusiveSaveSlotClaim.IsHeld(target.ForkSlotClaim, folder,
                    ForkSlotNamespace, target.ForkSlotNumber))
                return false;
            error = null;
            return true;
        }

        private static bool TryGetForkTarget(MainGame game, GameSave save,
            SaveSlotData sessionSlot, ActorOperationSessionBinding session,
            SteamP2PManager transport, SteamLobbyManager lobby,
            ulong localActorSteamId, ulong worldGenerationId,
            out ManagedSlotForkTarget target, out string error)
        {
            error = null;
            if (managedSlotForkTargets.TryGetValue(save, out target) &&
                target != null && target.Matches(game, save, sessionSlot, session,
                    transport, lobby, localActorSteamId, worldGenerationId))
                return true;
            target = null;
            if (!TryAllocateForkSlot(out string forkSlotName,
                    out int forkSlotNumber,
                    out ExclusiveSaveSlotClaim.Receipt forkSlotClaim,
                    out error))
                return false;
            target = new ManagedSlotForkTarget(game, save, sessionSlot, session,
                transport, lobby, localActorSteamId, worldGenerationId,
                forkSlotName, forkSlotNumber, forkSlotClaim);
            managedSlotForkTargets.Remove(save);
            managedSlotForkTargets.Add(save, target);
            return true;
        }

        /// <summary>
        /// The first coop_N that no entry occupies and whose persistent claim this
        /// process obtains. Every payload, backup, sidecar, directory or marker
        /// named coop_N* occupies its ID, so a new save is never written under a
        /// name whose companion files belong to an earlier one. The claim, not the
        /// observable files, is the exclusive boundary: another running host may
        /// be about to write this exact slot. A fresh slot object for that name is
        /// created for each write operation, so a late timer from an earlier
        /// overwrite remains behind its terminal weak-key guard instead of
        /// borrowing a successor operation's guard.
        /// </summary>
        private static bool TryAllocateForkSlot(out string forkSlotName,
            out int forkSlotNumber,
            out ExclusiveSaveSlotClaim.Receipt forkSlotClaim, out string error)
        {
            forkSlotName = null;
            forkSlotNumber = 0;
            forkSlotClaim = null;
            error = "the native save folder is unavailable";
            string folder = PlatformSpecific.GetSaveFolder();
            if (string.IsNullOrEmpty(folder)) return false;
            // The native writer needs the folder, and the claim marker cannot be
            // created before it exists. This is the same preparation the manual
            // allocator performs before taking its own claim.
            Directory.CreateDirectory(folder);

            if (!ExclusiveSaveSlotClaim.TryClaimFirstFree(folder, ForkSlotNamespace,
                    MaximumForkSlotNumber, out int number,
                    out ExclusiveSaveSlotClaim.Receipt claim, out error))
                return false;
            forkSlotName = ForkSlotNamespace + number.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            forkSlotNumber = number;
            forkSlotClaim = claim;
            return true;
        }

        private static PlatformSpecific.OnSaveCompleteDelegate CompleteOnce(
            PlatformSpecific.OnSaveCompleteDelegate onComplete)
        {
            int completed = 0;
            return delegate(SaveSlotData saved)
            {
                if (Interlocked.Exchange(ref completed, 1) != 0) return;
                try { onComplete?.Invoke(saved); }
                catch (Exception exception)
                {
                    CoopMod.Logger.LogWarning("[SaveFork] Save completion callback: " +
                        exception.GetType().Name + ": " + exception.Message);
                }
            };
        }
    }
}
