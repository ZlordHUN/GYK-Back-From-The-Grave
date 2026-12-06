using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    public class FishingSync : PeriodicSyncBehaviour
    {
        public static FishingSync Instance => GetInstance<FishingSync>();

        private const byte PayloadVersion = 1;
        private const int MaxFishEntries = 64;
        private const int MaxBaitEntries = 32;

        internal const byte SubFishCaught = 0;
        internal const byte SubFishDiscoverySync = 1;
        internal const byte SubLastBaitSync = 2;
        internal const byte SubFishDiscoveryReport = 3;

        private string lastFishFingerprint = string.Empty;

        // The receive target and sender admission are captured before a frame is
        // parsed. CatalogSource and the catalog methods it returns are supplied
        // by the game and can re-enter sync or replace the active world, so a
        // prepared frame must still belong to this exact receiver afterwards.
        private sealed class FishingReceiveContext
        {
            internal readonly object SequenceOperation;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly List<string> KnownFishes;
            internal readonly List<string> KnownFishClear;
            internal readonly bool LocalIsHost;
            internal readonly FishingSenderFacts Sender;

            internal FishingReceiveContext(object sequenceOperation, MainGame game,
                GameSave save, bool localIsHost, FishingSenderFacts sender)
            {
                SequenceOperation = sequenceOperation;
                Game = game;
                Save = save;
                KnownFishes = save?.known_fishes;
                KnownFishClear = save?.known_fishes_clear;
                LocalIsHost = localIsHost;
                Sender = sender;
            }
        }

        // Refusals and skipped entries, counted since sync was last turned on.
        // Each writes its first sixteen log lines and then one per power of two.
        private readonly LaneObserver refusedFrames = new LaneObserver();
        private readonly LaneObserver refusedReports = new LaneObserver();
        private readonly LaneObserver skippedEntries = new LaneObserver();
        private readonly LaneObserver appliedReports = new LaneObserver();
        private readonly LaneObserver healedReports = new LaneObserver();

        // A member's repair of a report that never reached the host: what it holds that the host's
        // snapshot lacks, said again a few at a time with a growing wait (FishReportHealing).
        private readonly FishReportHealing healing = new FishReportHealing();
        private readonly List<FishReportEntry> pendingFishReports = new List<FishReportEntry>();
        private string[] lastHostKnownSnapshot;
        private string[] lastHostClearSnapshot;
        private object healingSequenceOperation;

        internal int RefusedFrameCount => refusedFrames.Count;
        internal int RefusedReportCount => refusedReports.Count;
        internal int SkippedEntryCount => skippedEntries.Count;
        internal int AppliedReportCount => appliedReports.Count;
        internal int HealedReportCount => healedReports.Count;

        // What the receiver reads about a sender and about the game's fish. A
        // portable suite replaces them with a roster and a catalogue it holds.
        internal Func<CSteamID, FishingSenderFacts> SenderFacts = ReadSenderFacts;
        internal Func<IFishCatalog> CatalogSource = FishCatalogs.Current;

        // The clock the repair waits by, in seconds. A portable suite winds its own.
        internal Func<double> NowSeconds = MonotonicSeconds;

        protected override string LogPrefix => "[FishingSync]";
        protected override float SyncIntervalSeconds => 10f;

        protected override void OnPeriodicSyncEnabled()
        {
            lastFishFingerprint = string.Empty;
            refusedFrames.Reset();
            refusedReports.Reset();
            skippedEntries.Reset();
            appliedReports.Reset();
            healedReports.Reset();
            healing.Reset();
            pendingFishReports.Clear();
            lastHostKnownSnapshot = null;
            lastHostClearSnapshot = null;
            healingSequenceOperation = null;
        }

        // A member must retry even when the host's fingerprint has not changed:
        // the host quite correctly stops broadcasting the same list. The base
        // scheduler calls this only after its ordinary sync, interval, suppression
        // and update guards have passed. Members run the bounded repair lane here
        // without publishing their own campaign snapshot.
        protected override void SendScheduledSnapshot(bool force)
        {
            if (IsHost)
            {
                base.SendScheduledSnapshot(force);
                return;
            }
            TryHealPendingReports();
            RecordPeriodicSnapshotAttempt();
            ForceNextSend = false;
        }

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnFishingSyncReceived -= OnFishingSyncReceived;
                SteamP2PManager.Instance.OnFishingSyncReceived += OnFishingSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnFishingSyncReceived -= OnFishingSyncReceived;
            }
        }

        protected override bool ShouldUpdate() =>
            MainGame.me != null && MainGame.game_started && MainGame.me.save != null;

        protected override bool ShouldSend() =>
            MainGame.me != null && MainGame.game_started && MainGame.me.save != null && IsHost;


        internal void SendFishCaught(string fishId, string fishClearName)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            // A member's new species reaches everyone through the host: it
            // reports the discovery and the host's snapshot spreads it.
            if (!IsHost)
            {
                SendFishDiscoveryReport(fishId, fishClearName);
                return;
            }
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            using (var stream = new MemoryStream(256))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubFishCaught);
                bw.Write(sequence);
                bw.Write(fishId ?? "");
                bw.Write(fishClearName ?? "");

                string filletCraftId = FishDiscoveryRules.FilletCraftIdFor(fishClearName);
                bw.Write(filletCraftId ?? "");
                bw.Flush();

                SteamP2PManager.Instance?.BroadcastFishingSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
            CoopMod.Logger.LogInfo($"{LogPrefix} Sent FishCaught: id={fishId}, clear={fishClearName}");
        }

        // A member reports the species its own catch just added to its lists.
        // The layout is the catch report's, and the host decides what to keep.
        // True when the transport took the frame; a report that left starts its
        // entry's first wait, so a snapshot that crosses it does not repeat it.
        internal bool SendFishDiscoveryReport(string fishId, string fishClearName)
        {
            if (!IsSyncEnabled) return false;
            if (!IsOnline) return false;
            if (IsHost) return false;
            if (string.IsNullOrEmpty(fishId) && string.IsNullOrEmpty(fishClearName)) return false;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return false;

            byte[] payload;
            using (var stream = new MemoryStream(256))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubFishDiscoveryReport);
                bw.Write(sequence);
                bw.Write(fishId ?? "");
                bw.Write(fishClearName ?? "");

                string filletCraftId = FishDiscoveryRules.FilletCraftIdFor(fishClearName);
                bw.Write(filletCraftId ?? "");
                bw.Flush();
                payload = stream.ToArray();
            }

            bool sent = SteamP2PManager.Instance?.SendFishingSyncToHost(payload,
                () => IsSyncSequenceOperationCurrent(sequenceOperation)) == true;
            if (sent)
            {
                string key = FishReportHealing.KeyOf(fishId, fishClearName);
                if (BindHealingSequenceOperation(sequenceOperation))
                {
                    healing.NoteSent(key, NowSeconds());
                    try
                    {
                        if (FishDiscoveryRules.JudgeReport(fishId, fishClearName,
                                FishDiscoveryRules.FilletCraftIdFor(fishClearName), CatalogSource()) == FishReportVerdict.Admit)
                            RememberPendingFishReport(new FishReportEntry(key, fishId ?? string.Empty, fishClearName ?? string.Empty));
                    }
                    catch (Exception) { }
                }
            }
            CoopMod.Logger.LogInfo($"{LogPrefix} {(sent ? "Sent" : "Could not send")} " +
                $"FishDiscoveryReport: id={LaneObserver.Name(fishId)}, clear={LaneObserver.Name(fishClearName)}");
            return sent;
        }

        protected override byte[] CaptureSnapshot(out string fingerprint)
        {
            fingerprint = null;
            var save = MainGame.me?.save;
            if (!CampaignSaveFieldBoundary.EnsureCoverage(save)) return null;
            if (!TryReserveNextSequence(out uint sequence)) return null;

            var sb = new StringBuilder();
            int knownCount = Mathf.Min(save.known_fishes?.Count ?? 0, MaxFishEntries);
            int clearCount = Mathf.Min(save.known_fishes_clear?.Count ?? 0, MaxFishEntries);

            using (var stream = new MemoryStream(512 + (knownCount + clearCount) * 64))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubFishDiscoverySync);
                bw.Write(sequence);
                bw.Write((ushort)knownCount);
                for (int i = 0; i < knownCount; i++)
                {
                    bw.Write(save.known_fishes[i] ?? "");
                    sb.Append(save.known_fishes[i]).Append(';');
                }
                bw.Write((ushort)clearCount);
                for (int i = 0; i < clearCount; i++)
                {
                    bw.Write(save.known_fishes_clear[i] ?? "");
                    sb.Append(save.known_fishes_clear[i]).Append(';');
                }
                bw.Flush();

                fingerprint = sb.ToString();
                return stream.ToArray();
            }
        }

        protected override void BroadcastPayload(byte[] payload)
        {
            SteamP2PManager.Instance?.BroadcastFishingSync(payload);
        }

        protected override void BroadcastPayload(byte[] payload, Func<bool> isStillCurrent)
        {
            SteamP2PManager.Instance?.BroadcastFishingSync(payload, isStillCurrent);
        }

        private void OnFishingSyncReceived(CSteamID senderID, byte[] payload)
        {
            TryReadPayloadWithSubtype(payload, PayloadVersion, (reader, subType) =>
            {
                object sequenceOperation = CaptureSyncSequenceOperation();
                MainGame game = MainGame.me;
                GameSave save = game?.save;
                bool localIsHost = IsHost;
                // Who may send each sub-type is judged before a body byte is read.
                FishingSenderFacts sender = SenderFacts(senderID);
                FishingFrameVerdict verdict = FishingSyncAdmission.Judge(
                    subType, IsHost, sender.RemotePlayer, sender.AdmittedPeer, sender.BoundHost);
                if (verdict != FishingFrameVerdict.Admit)
                {
                    NoteRefusedFrame(verdict, subType, senderID);
                    return;
                }

                var context = new FishingReceiveContext(sequenceOperation, game, save, localIsHost, sender);
                if (!IsReceiveContextCurrent(context, senderID, subType, false)) return;

                switch (subType)
                {
                    case SubFishCaught:
                        HandleFishCaught(reader, senderID, subType, context);
                        break;
                    case SubFishDiscoverySync:
                        HandleFishDiscoverySync(reader, senderID, subType, context);
                        break;
                    case SubFishDiscoveryReport:
                        HandleFishDiscoveryReport(reader, senderID, subType, context);
                        break;
                    default:
                        CoopMod.Logger.LogWarning($"{LogPrefix} Unknown sub-type {subType}");
                        break;
                }
            });
        }

        private bool IsReceiveContextCurrent(FishingReceiveContext context, CSteamID senderID,
            byte subType, bool requireSave)
        {
            if (!IsReceiveContextCurrentWithoutSender(context, requireSave)) return false;

            FishingSenderFacts currentSender = SenderFacts(senderID);
            if (currentSender.RemotePlayer != context.Sender.RemotePlayer ||
                currentSender.AdmittedPeer != context.Sender.AdmittedPeer ||
                currentSender.BoundHost != context.Sender.BoundHost)
                return false;

            // SenderFacts is a delegate so check the session and target again
            // after it has run, just as we do after CatalogSource.
            if (!IsReceiveContextCurrentWithoutSender(context, requireSave)) return false;
            return FishingSyncAdmission.Judge(subType, IsHost,
                currentSender.RemotePlayer, currentSender.AdmittedPeer,
                currentSender.BoundHost) == FishingFrameVerdict.Admit;
        }

        private bool IsReceiveContextCurrentWithoutSender(FishingReceiveContext context, bool requireSave)
        {
            if (context == null || context.SequenceOperation == null ||
                !IsSyncEnabled || !IsOnline || IsHost != context.LocalIsHost ||
                !IsSyncSequenceOperationCurrent(context.SequenceOperation) ||
                !ReferenceEquals(MainGame.me, context.Game) ||
                !ReferenceEquals(context.Game?.save, context.Save))
                return false;

            if (context.Save != null &&
                (!ReferenceEquals(context.Save.known_fishes, context.KnownFishes) ||
                 !ReferenceEquals(context.Save.known_fishes_clear, context.KnownFishClear)))
                return false;

            return !requireSave ||
                (CampaignSaveFieldBoundary.EnsureCoverage(context.Save) &&
                 context.KnownFishes != null && context.KnownFishClear != null);
        }

        private static bool IsAtEndOfFrame(BinaryReader reader) =>
            reader != null && reader.BaseStream != null && reader.BaseStream.CanSeek &&
            reader.BaseStream.Position == reader.BaseStream.Length;

        private void NoteRefusedFrameShape(CSteamID senderID)
        {
            if (!refusedFrames.Record()) return;
            CoopMod.Logger.LogWarning($"{LogPrefix} Refused a fish frame from {senderID}: " +
                "the body has trailing bytes (refused frames so far: " + refusedFrames.Count + ")");
        }

        private bool CommitReceiveSequence(object acceptance, FishingReceiveContext context,
            CSteamID senderID, byte subType, bool requireSave)
        {
            return acceptance != null &&
                IsReceiveContextCurrent(context, senderID, subType, requireSave) &&
                CommitSequenceAcceptance(acceptance);
        }

        private void HandleFishCaught(BinaryReader reader, CSteamID senderID, byte subType,
            FishingReceiveContext context)
        {
            uint sequence = reader.ReadUInt32();

            string fishId = BoundedBinaryReads.ReadString(reader);
            string fishClearName = BoundedBinaryReads.ReadString(reader);
            string filletCraftId = BoundedBinaryReads.ReadString(reader);

            if (!IsAtEndOfFrame(reader))
            {
                NoteRefusedFrameShape(senderID);
                return;
            }

            object acceptance = CaptureSequenceAcceptance(sequence, senderID);
            if (!CommitReceiveSequence(acceptance, context, senderID, subType, false)) return;

            CoopMod.Logger.LogInfo($"{LogPrefix} Applied FishCaught: " +
                $"id={LaneObserver.Name(fishId)}, clear={LaneObserver.Name(fishClearName)}");
        }

        private void HandleFishDiscoverySync(BinaryReader reader, CSteamID senderID,
            byte subType, FishingReceiveContext context)
        {
            if (!IsReceiveContextCurrent(context, senderID, subType, true)) return;

            // Every count and every string is read before any list changes, so a
            // frame that is too long or ends early installs nothing.
            uint sequence = reader.ReadUInt32();
            int knownCount = reader.ReadUInt16();
            if (knownCount > MaxFishEntries)
            {
                NoteRefusedList("known fishes", knownCount, senderID);
                return;
            }
            var known = new string[knownCount];
            for (int i = 0; i < knownCount; i++)
                known[i] = BoundedBinaryReads.ReadString(reader);

            int clearCount = reader.ReadUInt16();
            if (clearCount > MaxFishEntries)
            {
                NoteRefusedList("clear names", clearCount, senderID);
                return;
            }
            var clear = new string[clearCount];
            for (int i = 0; i < clearCount; i++)
                clear[i] = BoundedBinaryReads.ReadString(reader);

            if (!IsAtEndOfFrame(reader))
            {
                NoteRefusedFrameShape(senderID);
                return;
            }

            if (context.KnownFishes == null || context.KnownFishClear == null) return;
            object acceptance = CaptureSequenceAcceptance(sequence, senderID);
            if (acceptance == null) return;

            IFishCatalog catalog = CatalogSource();
            int skipped = 0;
            var acceptedKnown = new List<string>(known.Length);
            var acceptedClear = new List<string>(clear.Length);
            for (int i = 0; i < known.Length; i++)
            {
                string fish = known[i];
                if (!FishDiscoveryRules.IsRealDiscovery(fish, catalog)) { skipped++; continue; }
                acceptedKnown.Add(fish);
            }
            for (int i = 0; i < clear.Length; i++)
            {
                string fish = clear[i];
                if (!FishDiscoveryRules.IsRealSpecies(fish, catalog)) { skipped++; continue; }
                acceptedClear.Add(fish);
            }

            if (!CommitReceiveSequence(acceptance, context, senderID, subType, true)) return;

            GameSave save = context.Save;
            for (int i = 0; i < acceptedKnown.Count; i++)
            {
                string fish = acceptedKnown[i];
                if (!save.known_fishes.Contains(fish)) save.known_fishes.Add(fish);
            }
            for (int i = 0; i < acceptedClear.Count; i++)
            {
                string fish = acceptedClear[i];
                if (!save.known_fishes_clear.Contains(fish)) save.known_fishes_clear.Add(fish);
            }

            if (skipped > 0 && skippedEntries.Record())
                CoopMod.Logger.LogWarning($"{LogPrefix} Skipped {skipped} snapshot entries that name no fish " +
                    $"of this game (skipped entries so far: {skippedEntries.Count})");
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied FishDiscoverySync: known={knownCount}, clear={clearCount}");

            HealLostReports(known, clear, catalog);
        }

        // A member's report can be lost on its way: no route to the host, a lease that ended,
        // a frame that never arrived. The host's snapshot is the proof of what the host holds,
        // so a member that holds a real species the snapshot lacks says it again through the
        // same report. Its lists come from the host's world and its own catches, so only its
        // own species are said. Few at a time, with a growing wait: see FishReportHealing.
        private void HealLostReports(string[] known, string[] clear, IFishCatalog catalog)
        {
            if (IsHost || !IsOnline || !IsSyncEnabled) return;
            if (!BindHealingSequenceOperation(CaptureSyncSequenceOperation())) return;
            var save = MainGame.me?.save;
            if (save == null || save.known_fishes == null || save.known_fishes_clear == null) return;
            // A list at the sender's cap may have been cut short, so what it lacks proves nothing.
            if (known.Length >= MaxFishEntries || clear.Length >= MaxFishEntries) return;

            // These are the latest complete host lists. The bounded member retry
            // scheduler can use them later without requiring another host send.
            lastHostKnownSnapshot = (string[])known.Clone();
            lastHostClearSnapshot = (string[])clear.Clone();

            TryHealPendingReports();
        }

        private void TryHealPendingReports()
        {
            if (IsHost || !IsOnline || !IsSyncEnabled) return;
            if (healingSequenceOperation == null ||
                !IsSyncSequenceOperationCurrent(healingSequenceOperation))
            {
                ResetLostReportRecovery();
                return;
            }
            var save = MainGame.me?.save;
            if (save == null || save.known_fishes == null || save.known_fishes_clear == null) return;

            IFishCatalog catalog = CatalogSource();
            if (catalog == null || !catalog.IsReady) return;
            if (lastHostKnownSnapshot != null && lastHostClearSnapshot != null)
            {
                List<FishReportEntry> missing = FishReportHealing.Missing(
                    save.known_fishes, save.known_fishes_clear,
                    new HashSet<string>(lastHostKnownSnapshot, StringComparer.Ordinal),
                    new HashSet<string>(lastHostClearSnapshot, StringComparer.Ordinal), catalog);
                healing.Keep(missing);
                pendingFishReports.Clear();
                pendingFishReports.AddRange(missing);
            }

            double now = NowSeconds();
            int said = 0;
            for (int i = 0; i < pendingFishReports.Count && said < FishReportHealing.PerSnapshot; i++)
            {
                FishReportEntry entry = pendingFishReports[i];
                if (FishDiscoveryRules.JudgeReport(entry.FishId, entry.ClearName,
                        FishDiscoveryRules.FilletCraftIdFor(entry.ClearName), catalog) != FishReportVerdict.Admit)
                    continue;
                if (!healing.CanReport(entry.Key, now)) continue;
                // A frame the transport refuses will be refused again at once: stop and wait for the next snapshot.
                if (!SendFishDiscoveryReport(entry.FishId, entry.ClearName)) break;
                healing.Commit(entry.Key, now);
                said++;
                if (healedReports.Record())
                    CoopMod.Logger.LogInfo($"{LogPrefix} The host's snapshot lacks a species this game holds, said again: " +
                        $"id={LaneObserver.Name(entry.FishId)}, clear={LaneObserver.Name(entry.ClearName)} " +
                        $"(repair reports so far: {healedReports.Count})");
            }
        }

        private void RememberPendingFishReport(FishReportEntry entry)
        {
            if (string.IsNullOrEmpty(entry.Key)) return;
            for (int i = 0; i < pendingFishReports.Count; i++)
            {
                if (!string.Equals(pendingFishReports[i].Key, entry.Key, StringComparison.Ordinal)) continue;
                pendingFishReports[i] = entry;
                return;
            }
            if (pendingFishReports.Count < FishReportHealing.MaxTracked)
                pendingFishReports.Add(entry);
        }

        private bool BindHealingSequenceOperation(object operation)
        {
            if (operation == null || !IsSyncSequenceOperationCurrent(operation)) return false;
            if (healingSequenceOperation != null &&
                !IsSyncSequenceOperationCurrent(healingSequenceOperation))
                ResetLostReportRecovery();
            healingSequenceOperation = operation;
            return IsSyncSequenceOperationCurrent(operation);
        }

        private void ResetLostReportRecovery()
        {
            healing.Reset();
            pendingFishReports.Clear();
            lastHostKnownSnapshot = null;
            lastHostClearSnapshot = null;
            healingSequenceOperation = null;
        }

        // The host takes a member's new species into its own lists: add if
        // missing, never remove. Its periodic snapshot then spreads the species
        // to every player, silently, and a player who joins later receives it
        // with the host's world.
        private void HandleFishDiscoveryReport(BinaryReader reader, CSteamID senderID,
            byte subType, FishingReceiveContext context)
        {
            if (!IsReceiveContextCurrent(context, senderID, subType, true)) return;

            uint sequence = reader.ReadUInt32();
            string fishId = BoundedBinaryReads.ReadString(reader);
            string fishClearName = BoundedBinaryReads.ReadString(reader);
            string filletCraftId = BoundedBinaryReads.ReadString(reader);

            if (!IsAtEndOfFrame(reader))
            {
                NoteRefusedFrameShape(senderID);
                return;
            }

            if (context.KnownFishes == null || context.KnownFishClear == null) return;
            object acceptance = CaptureSequenceAcceptance(sequence, senderID);
            if (acceptance == null) return;

            FishReportVerdict verdict = FishDiscoveryRules.JudgeReport(
                fishId, fishClearName, filletCraftId, CatalogSource());
            if (!CommitReceiveSequence(acceptance, context, senderID, subType, true)) return;
            if (verdict != FishReportVerdict.Admit)
            {
                NoteRefusedReport(verdict, senderID);
                return;
            }

            GameSave save = context.Save;
            string species = string.IsNullOrEmpty(fishId)
                ? fishClearName
                : FishDiscoveryRules.SpeciesOf(fishId);
            int added = 0;
            if (!string.IsNullOrEmpty(fishId) && !save.known_fishes.Contains(fishId))
            {
                save.known_fishes.Add(fishId);
                added++;
            }
            if (!string.IsNullOrEmpty(species) && !save.known_fishes_clear.Contains(species))
            {
                save.known_fishes_clear.Add(species);
                added++;
            }

            bool earnsLine = appliedReports.Record();
            if (added > 0)
            {
                // Only a species the host did not hold asks for a fresh snapshot. A
                // repeated report changes nothing, so it cannot cause a broadcast.
                MarkDirty();
            }
            if (added > 0 || earnsLine)
                CoopMod.Logger.LogInfo($"{LogPrefix} Applied FishDiscoveryReport from {senderID}: " +
                    $"id={LaneObserver.Name(fishId)}, clear={LaneObserver.Name(fishClearName)}, added={added}");
        }

        private void NoteRefusedFrame(FishingFrameVerdict verdict, byte subType, CSteamID senderID)
        {
            if (!refusedFrames.Record()) return;
            CoopMod.Logger.LogWarning($"{LogPrefix} Refused sub-type {subType} from {senderID}: " +
                $"{FishingSyncAdmission.Describe(verdict)} (refused frames so far: {refusedFrames.Count})");
        }

        private void NoteRefusedReport(FishReportVerdict verdict, CSteamID senderID)
        {
            if (!refusedReports.Record()) return;
            CoopMod.Logger.LogWarning($"{LogPrefix} Refused a discovery report from {senderID}: " +
                $"{FishDiscoveryRules.Describe(verdict)} (refused reports so far: {refusedReports.Count})");
        }

        private void NoteRefusedList(string list, int count, CSteamID senderID)
        {
            if (!refusedFrames.Record()) return;
            CoopMod.Logger.LogWarning($"{LogPrefix} Refused a fish snapshot from {senderID}: its {list} " +
                $"list claims {count} entries, above the {MaxFishEntries} a sender writes " +
                $"(refused frames so far: {refusedFrames.Count})");
        }

        private static double MonotonicSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        // The sender facts the receiver judges by: a remote player of this
        // world that the lobby currently admits, and whether it is the exact
        // lobby owner this session is bound to. A failed lookup describes nobody.
        private static FishingSenderFacts ReadSenderFacts(CSteamID sender)
        {
            try
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                bool remote = online != null && online.IsRemotePlayer(sender);
                bool admitted = false;
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (transport != null && sender.m_SteamID != 0UL)
                {
                    CSteamID[] peers = transport.GetCurrentAdmittedRemotePeers();
                    for (int i = 0; i < peers.Length; i++)
                    {
                        if (peers[i].m_SteamID == sender.m_SteamID)
                        {
                            admitted = true;
                            break;
                        }
                    }
                }
                return new FishingSenderFacts(remote, admitted, SteamP2PManager.IsExactCurrentLobbyOwner(sender));
            }
            catch (Exception)
            {
                return default(FishingSenderFacts);
            }
        }
    }
}
