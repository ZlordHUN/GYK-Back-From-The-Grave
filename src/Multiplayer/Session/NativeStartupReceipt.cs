using System;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Test-model evidence only. Production startup authority is minted by the
    /// private JoinerProfileManager startup owner from native roots; this open
    /// object/delegate shape is deliberately not accepted by product hooks.
    /// </summary>
    internal sealed class NativeStartupModelInstallEvidence
    {
        internal NativeStartupModelInstallEvidence(object startCall, object game,
            object save, object slot, object worldRoot, object worldGeneration,
            object actorBinding, ulong actorSteamId, object preparation,
            object preparedAttempt, object selectedCheckpoint, object selectedHead,
            object installedItem, float positionX, float positionY, float positionZ,
            Func<bool> isPreparedCurrent, Func<bool> isPromotedWorldCurrent)
        {
            StartCall = startCall;
            Game = game;
            Save = save;
            Slot = slot;
            WorldRoot = worldRoot;
            WorldGeneration = worldGeneration;
            ActorBinding = actorBinding;
            ActorSteamId = actorSteamId;
            Preparation = preparation;
            PreparedAttempt = preparedAttempt;
            SelectedCheckpoint = selectedCheckpoint;
            SelectedHead = selectedHead;
            InstalledItem = installedItem;
            PositionX = positionX;
            PositionY = positionY;
            PositionZ = positionZ;
            IsPreparedCurrent = isPreparedCurrent;
            IsPromotedWorldCurrent = isPromotedWorldCurrent;
        }

        internal object StartCall { get; }
        internal object Game { get; }
        internal object Save { get; }
        internal object Slot { get; }
        internal object WorldRoot { get; }
        internal object WorldGeneration { get; }
        internal object ActorBinding { get; }
        internal ulong ActorSteamId { get; }
        internal object Preparation { get; }
        internal object PreparedAttempt { get; }
        internal object SelectedCheckpoint { get; }
        internal object SelectedHead { get; }
        internal object InstalledItem { get; }
        internal float PositionX { get; }
        internal float PositionY { get; }
        internal float PositionZ { get; }
        internal Func<bool> IsPreparedCurrent { get; }
        internal Func<bool> IsPromotedWorldCurrent { get; }
    }

    internal enum NativeStartupPhase
    {
        Prepared = 0,
        SpawnPromoted = 1,
        TailCompleted = 2,
        Retired = 3
    }

    /// <summary>
    /// Non-authoritative harness model. It exercises identity and lifetime
    /// transitions without representing a production/native receipt.
    /// </summary>
    internal sealed class NativeStartupReceiptModel
    {
        private readonly Func<bool> isPreparedCurrent;
        private readonly Func<bool> isPromotedWorldCurrent;
        private int phase;
        private object promotedPlayer;

        internal NativeStartupReceiptModel(NativeStartupModelInstallEvidence evidence)
        {
            StartCall = evidence.StartCall;
            Game = evidence.Game;
            Save = evidence.Save;
            Slot = evidence.Slot;
            WorldRoot = evidence.WorldRoot;
            WorldGeneration = evidence.WorldGeneration;
            ActorBinding = evidence.ActorBinding;
            ActorSteamId = evidence.ActorSteamId;
            Preparation = evidence.Preparation;
            PreparedAttempt = evidence.PreparedAttempt;
            SelectedCheckpoint = evidence.SelectedCheckpoint;
            SelectedHead = evidence.SelectedHead;
            InstalledItem = evidence.InstalledItem;
            PositionX = evidence.PositionX;
            PositionY = evidence.PositionY;
            PositionZ = evidence.PositionZ;
            isPreparedCurrent = evidence.IsPreparedCurrent;
            isPromotedWorldCurrent = evidence.IsPromotedWorldCurrent;
            phase = (int)NativeStartupPhase.Prepared;
        }

        internal object StartCall { get; }
        internal object Game { get; }
        internal object Save { get; }
        internal object Slot { get; }
        internal object WorldRoot { get; }
        internal object WorldGeneration { get; }
        internal object ActorBinding { get; }
        internal ulong ActorSteamId { get; }
        internal object Preparation { get; }
        internal object PreparedAttempt { get; }
        internal object SelectedCheckpoint { get; }
        internal object SelectedHead { get; }
        internal object InstalledItem { get; }
        internal float PositionX { get; }
        internal float PositionY { get; }
        internal float PositionZ { get; }
        internal NativeStartupPhase Phase => (NativeStartupPhase)Volatile.Read(ref phase);
        internal object PromotedPlayer => Volatile.Read(ref promotedPlayer);

        internal bool IsCurrent
        {
            get
            {
                NativeStartupPhase currentPhase = Phase;
                if (currentPhase == NativeStartupPhase.Retired ||
                    currentPhase == NativeStartupPhase.TailCompleted)
                    return false;
                return currentPhase == NativeStartupPhase.Prepared
                    ? isPreparedCurrent != null && isPreparedCurrent()
                    : isPromotedWorldCurrent != null && isPromotedWorldCurrent();
            }
        }

        /// <summary>
        /// The native local SpawnPlayer call may promote this receipt exactly
        /// once from no player to the one player carrying the installed Item.
        /// Repeated postfix observation of that same player is idempotent.
        /// </summary>
        internal bool TryPromoteSpawn(object player, object playerItem,
            Func<bool> exactNativePromotionCurrent)
        {
            if (player == null || playerItem == null ||
                !ReferenceEquals(playerItem, InstalledItem) ||
                exactNativePromotionCurrent == null || !IsCurrent)
                return false;
            bool exact = exactNativePromotionCurrent();
            if (!exact || !IsCurrent) return false;

            object prior = Interlocked.CompareExchange(ref promotedPlayer, player, null);
            if (prior != null && !ReferenceEquals(prior, player)) return false;
            if (prior == null && Interlocked.CompareExchange(ref phase,
                    (int)NativeStartupPhase.SpawnPromoted,
                    (int)NativeStartupPhase.Prepared) !=
                (int)NativeStartupPhase.Prepared)
            {
                Interlocked.CompareExchange(ref promotedPlayer, null, player);
                return false;
            }
            return IsCurrent && ReferenceEquals(PromotedPlayer, player);
        }

        internal bool CompleteTail()
        {
            if (Phase != NativeStartupPhase.SpawnPromoted || !IsCurrent)
                return false;
            return Interlocked.CompareExchange(ref phase,
                (int)NativeStartupPhase.TailCompleted,
                (int)NativeStartupPhase.SpawnPromoted) ==
                (int)NativeStartupPhase.SpawnPromoted;
        }

        /// <summary>Retires only this receipt; a caller never retires a successor.</summary>
        internal void Retire() => Interlocked.Exchange(ref phase,
            (int)NativeStartupPhase.Retired);

        internal bool IsSameInstall(NativeStartupModelInstallEvidence evidence) =>
            evidence != null &&
            ReferenceEquals(StartCall, evidence.StartCall) &&
            ReferenceEquals(Game, evidence.Game) &&
            ReferenceEquals(Save, evidence.Save) &&
            ReferenceEquals(Slot, evidence.Slot) &&
            ReferenceEquals(WorldRoot, evidence.WorldRoot) &&
            ReferenceEquals(WorldGeneration, evidence.WorldGeneration) &&
            ReferenceEquals(ActorBinding, evidence.ActorBinding) &&
            ActorSteamId == evidence.ActorSteamId &&
            ReferenceEquals(Preparation, evidence.Preparation) &&
            ReferenceEquals(PreparedAttempt, evidence.PreparedAttempt) &&
            ReferenceEquals(SelectedCheckpoint, evidence.SelectedCheckpoint) &&
            ReferenceEquals(SelectedHead, evidence.SelectedHead) &&
            ReferenceEquals(InstalledItem, evidence.InstalledItem) &&
            SameFloatBits(PositionX, evidence.PositionX) &&
            SameFloatBits(PositionY, evidence.PositionY) &&
            SameFloatBits(PositionZ, evidence.PositionZ);

        private static bool SameFloatBits(float left, float right) =>
            BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
            BitConverter.ToInt32(BitConverter.GetBytes(right), 0);
    }
}
