using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The game-bound facts the post-load completion needs once the game's host load of a legacy
    /// slot has finished (A38/L4). Main thread only; the production implementation reads the live
    /// game, tests double it.
    /// </summary>
    internal interface ILegacyPostLoadGame
    {
        /// <summary>The local player's Steam ID; false when it cannot be read.</summary>
        bool TryGetLocalSteamId(out ulong steamId);

        /// <summary>True once the loaded world holds the host's own live character.</summary>
        bool IsHostCharacterReady();

        /// <summary>Where the host stands in the loaded world; false when it cannot be read.</summary>
        bool TryReadHostPosition(out float x, out float y, out float z);
    }

    /// <summary>
    /// What the game finished loading through the native-import route: the slot and the SHA-256 of
    /// the exact bytes the load decoded. It holds no bytes. <see cref="StillLoaded"/> says whether that
    /// same world is still the one in play.
    /// </summary>
    internal sealed class LegacyConversionLoadedNote
    {
        private readonly byte[] datSha256;
        private readonly Func<bool> stillLoaded;

        internal LegacyConversionLoadedNote(string folder, string basename, byte[] decodedDatBytes,
            Func<bool> stillLoadedCheck, float notedAt)
        {
            Folder = folder;
            Basename = basename;
            datSha256 = LegacySlotEvidence.Sha256(decodedDatBytes);
            stillLoaded = stillLoadedCheck;
            NotedAt = notedAt;
        }

        internal string Folder { get; }
        internal string Basename { get; }
        internal float NotedAt { get; }
        internal float NextAttemptAt { get; set; }
        internal byte[] GetDatSha256() => (byte[])datSha256.Clone();

        internal bool StillLoaded()
        {
            try { return stillLoaded != null && stillLoaded(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// The live step's world port after a native load: it answers only inside a post-load completion
    /// (<see cref="LegacyConversionPostLoad"/> sets <see cref="Active"/> for the duration of the run) and
    /// only for the slot that load was of; at any other time it says "not now", so a selection never
    /// converts on its own authority. The digest it reports is that of the bytes the game decoded.
    /// </summary>
    internal sealed class LegacyLoadedWorldPort : ILegacyConversionLiveWorldWithOptionalPosition
    {
        private readonly ILegacyPostLoadGame game;

        internal LegacyLoadedWorldPort(ILegacyPostLoadGame postLoadGame)
        {
            game = postLoadGame ?? throw new ArgumentNullException(nameof(postLoadGame));
        }

        internal LegacyConversionLoadedNote Active { get; set; }

        /// <summary>True when the port answered the live step during the current run.</summary>
        internal bool Answered { get; set; }

        public bool TryDescribe(LegacyConversionClaim claim, Func<bool> isCurrent, out byte[] loadedDatSha256,
            out float x, out float y, out float z, out LegacyConversionLiveRefusal refusal) =>
            TryDescribe(claim, isCurrent, out loadedDatSha256, out x, out y, out z, out _, out refusal);

        public bool TryDescribe(LegacyConversionClaim claim, Func<bool> isCurrent, out byte[] loadedDatSha256,
            out float x, out float y, out float z, out bool hasPosition, out LegacyConversionLiveRefusal refusal)
        {
            loadedDatSha256 = null;
            x = y = z = 0f;
            hasPosition = false;
            refusal = LegacyConversionLiveRefusal.NotNow;
            LegacyConversionLoadedNote note = Active;
            if (note == null || claim == null || isCurrent == null || !isCurrent() || !note.StillLoaded() ||
                !string.Equals(note.Basename, claim.Basename, StringComparison.Ordinal))
                return false;
            try { hasPosition = game.TryReadHostPosition(out x, out y, out z); }
            catch (Exception) { hasPosition = false; }
            if (!hasPosition) x = y = z = 0f;
            loadedDatSha256 = note.GetDatSha256();
            refusal = LegacyConversionLiveRefusal.None;
            Answered = true;
            return true;
        }
    }

    /// <summary>
    /// Completes a legacy conversion after the game's own host load (A38/L4). The load is
    /// asynchronous and keeps its decoded bytes private, so the live step cannot run at the menu
    /// selection. Instead the load's publication calls <see cref="NoteNativeLoaded"/> with the bytes it
    /// decoded (only their digest is kept); a per-frame <see cref="Tick"/> then waits until the world
    /// holds the host's character and runs the coordinator once more, with the live port answering for
    /// that exact load. The coordinator takes the digest check, the zero-residual capture, the kept
    /// capture and the publications from there. A load that never completes (or a world the player has
    /// left, or a deadline that passed) notes nothing or drops the note, and the claim stays resumable.
    /// With the conversion switch off nothing here reads, writes or hashes anything.
    /// </summary>
    internal sealed class LegacyConversionPostLoad
    {
        /// <summary>How long a noted load may wait for the host's character before it is dropped.</summary>
        internal const float WaitSeconds = 120f;

        /// <summary>The pause between two runs while the world is not ready to be captured.</summary>
        internal const float RetrySeconds = 2f;

        private readonly LegacyLoadedWorldPort world;
        private readonly LegacyConversionCoordinator coordinator;
        private readonly ILegacyPostLoadGame game;
        private readonly Func<float> clock;
        private readonly Action<string> say;
        private readonly Action<string> log;
        private LegacyConversionLoadedNote pending;

        internal LegacyConversionPostLoad(LegacyLoadedWorldPort worldPort, LegacyConversionCoordinator conversion,
            ILegacyPostLoadGame postLoadGame, Func<float> secondsClock, Action<string> chat, Action<string> logSink)
        {
            world = worldPort ?? throw new ArgumentNullException(nameof(worldPort));
            coordinator = conversion ?? throw new ArgumentNullException(nameof(conversion));
            game = postLoadGame ?? throw new ArgumentNullException(nameof(postLoadGame));
            clock = secondsClock ?? throw new ArgumentNullException(nameof(secondsClock));
            say = chat ?? (_ => { });
            log = logSink ?? (_ => { });
        }

        internal bool HasPending => pending != null;

        /// <summary>
        /// The game finished decoding and publishing the host load of <paramref name="basename"/> from
        /// <paramref name="decodedDatBytes"/>. A fault is never the load's problem.
        /// </summary>
        internal void NoteNativeLoaded(string folder, string basename, byte[] decodedDatBytes, Func<bool> stillLoaded)
        {
            if (!LegacyConversionSwitch.IsEnabled) return;
            try
            {
                if (string.IsNullOrEmpty(folder) || !LegacySlotNames.IsLookupSafe(basename) ||
                    decodedDatBytes == null || decodedDatBytes.Length == 0 || stillLoaded == null)
                {
                    pending = null;
                    return;
                }
                pending = new LegacyConversionLoadedNote(folder, basename, decodedDatBytes, stillLoaded, clock());
            }
            catch (Exception)
            {
                pending = null;
            }
        }

        /// <summary>One frame: runs the completion when a noted world is ready; otherwise waits or drops.</summary>
        internal void Tick()
        {
            LegacyConversionLoadedNote note = pending;
            if (note == null) return;
            try
            {
                if (!LegacyConversionSwitch.IsEnabled || !note.StillLoaded()) { Drop(note); return; }
                float now = clock();
                if (now - note.NotedAt > WaitSeconds)
                {
                    log("[LegacyConversion] The loaded save never became ready to capture; the claim is kept and resumes at the next selection.");
                    Drop(note);
                    return;
                }
                if (now < note.NextAttemptAt || !game.IsHostCharacterReady()) return;
                note.NextAttemptAt = now + RetrySeconds;
                if (!game.TryGetLocalSteamId(out ulong local) || local == 0UL) return;

                var request = new LegacyConversionRequest(note.Folder, note.Basename, local, true,
                    () => ReferenceEquals(pending, note) && note.StillLoaded());
                LegacyConversionResult result;
                world.Active = note;
                world.Answered = false;
                try { result = coordinator.Run(request); }
                finally { world.Active = null; }
                Settle(note, result);
            }
            catch (Exception)
            {
                Drop(note);
            }
        }

        private void Settle(LegacyConversionLoadedNote note, LegacyConversionResult result)
        {
            switch (result.Status)
            {
                case LegacyConversionStatus.Converted:
                    Drop(note);
                    say(LegacyConversionWording.ConvertedInGameChatLine);
                    return;
                case LegacyConversionStatus.Quarantined:
                    Drop(note);
                    // A refusal the selection already announced (no live step ran) is not announced again.
                    if (world.Answered)
                        say("[System] " + note.Basename + ": " + LegacyConversionWording.NeedsAttentionTag + ". " +
                        result.PlainReason + " The save keeps playing as it is.");
                    return;
                case LegacyConversionStatus.Deferred:
                    // Only "the world could not be captured yet" waits for another frame; every other
                    // deferral leaves the durable claim for the next selection.
                    if (result.Reason != LegacyConversionReason.LiveRefused) Drop(note);
                    return;
                default:
                    Drop(note);
                    return;
            }
        }

        private void Drop(LegacyConversionLoadedNote note)
        {
            if (ReferenceEquals(pending, note)) pending = null;
        }
    }
}
