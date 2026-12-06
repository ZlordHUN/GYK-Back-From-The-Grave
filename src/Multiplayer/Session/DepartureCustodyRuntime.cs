using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's owner of departure custody (Phase A, DEPART slice S7). It holds the one live tracker and the
    /// one store of departed members, and binds both passively to the running game: <c>MainGame.me</c>, its
    /// save and the campaign named by the running save slot. Every call reads that identity again, so another
    /// game, save or campaign drops what was held for the old one. A client or an offline game never builds a
    /// tracker, so every call here does nothing for them.
    ///
    /// Nothing here reads or writes game state, takes a native callback or changes behaviour for a player: the
    /// tracker keeps the exact strings the host already accepted, and the store keeps what the freeze detached.
    /// Later slices read <see cref="Store"/> at the host's next save.
    /// </summary>
    internal static class DepartureCustodyRuntime
    {
        private static readonly object sync = new object();
        private static readonly DepartedCustodyStore store = new DepartedCustodyStore(Log);
        private static DepartureCustodyTracker tracker;
        private static int trackerEpoch;
        private static bool loggedUnbound;

        /// <summary>The departed members' custody, bound to the running game. Read it through <see cref="DepartedCustodyStore.CopyPending"/>.</summary>
        internal static DepartedCustodyStore Store => store;

        /// <summary>
        /// Notes one personal inventory checkpoint the host just accepted: the exact documents, by reference.
        /// Host-only: the session must be the host's own, and a client, an offline game or a legacy save slot
        /// (which names no campaign) notes nothing. Passive: no game state is read beyond the binding, no
        /// callback runs, and the caller has already validated the lease, the actor and the checkpoint.
        /// </summary>
        internal static bool NoteAcceptedCheckpoint(
            ActorOperationSessionBinding session, CharacterHandleContinuation actor, uint revision,
            string inventoryJson, IReadOnlyList<string> secondaryJsons)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Host || session.HostSteamId == 0UL ||
                session.LocalActorSteamId != session.HostSteamId || actor == null ||
                !PeerSessionKey.TryCreate(
                    actor.SteamId, actor.SessionGeneration, actor.AdmissionGeneration, out PeerSessionKey admission))
                return false;
            try
            {
                lock (sync)
                {
                    if (!BindToRunningGame()) return false;
                    if (tracker == null || tracker.HostSteamId != session.HostSteamId)
                        tracker = new DepartureCustodyTracker(session.HostSteamId, Log);
                    return tracker.NoteCheckpoint(actor.SteamId, admission, revision, inventoryJson, secondaryJsons);
                }
            }
            catch (Exception ex)
            {
                return Failed("note", ex);
            }
        }

        /// <summary>
        /// Freezes the custody of the incarnation whose release is running into the store. Both departure
        /// entry points call it; the first call for an incarnation wins and the second finds nothing. True
        /// only when this call froze a custody and the store kept it. Only the named incarnation is frozen:
        /// a delayed leave of an older admission never reaches its replacement.
        /// </summary>
        internal static bool Freeze(PeerSessionKey admission)
        {
            try
            {
                lock (sync)
                {
                    if (tracker == null) return false;
                    BindToRunningGame();
                    return tracker.TryFreeze(admission.SteamId, admission, out DepartedCustody custody) &&
                           store.TryAdd(custody);
                }
            }
            catch (Exception ex)
            {
                return Failed("freeze", ex);
            }
        }

        /// <summary>A read-only copy of what the tracker holds now for one incarnation (diagnostics); nothing is detached.</summary>
        internal static bool TryPeek(PeerSessionKey admission, out DepartedCustody custody)
        {
            lock (sync)
            {
                custody = null;
                return tracker != null && tracker.TryPeek(admission, out custody);
            }
        }

        /// <summary>
        /// The inventory sync was reset. While the game keeps running, every live member is frozen into the
        /// store (the lobby is gone but the world is not, and what they hold is still owed); otherwise the
        /// custody belongs to no game and everything is cleared. Returns how many custodies the store kept.
        /// </summary>
        internal static int ResetSession()
        {
            try
            {
                lock (sync)
                {
                    if (tracker == null) return 0;
                    if (!BindToRunningGame())
                    {
                        tracker.Clear();
                        return 0;
                    }

                    int kept = 0;
                    foreach (DepartedCustody custody in tracker.FreezeAll())
                    {
                        if (store.TryAdd(custody)) kept++;
                    }

                    return kept;
                }
            }
            catch (Exception ex)
            {
                Failed("reset", ex);
                return 0;
            }
        }

        // Binds the store to the running game, save and campaign, and drops the tracker's live entries when the
        // identity changed since the last call: they belong to the game that is gone. False when no campaign
        // game is running, in which case the store holds nothing and nothing can be converted.
        private static bool BindToRunningGame()
        {
            MainGame game = MainGame.me;
            Guid campaign = Guid.Empty;
            bool running = game != null && MainGame.game_started && game.save != null && game.save_slot != null &&
                SteamP2PManager.TryGetCheckpointCampaignId(game.save_slot.filename_no_extension, out campaign);
            bool bound = running ? store.Bind(game, game.save, campaign) : store.Bind(null, null, Guid.Empty);
            int epoch = store.BindingEpoch;
            if (epoch != trackerEpoch)
            {
                trackerEpoch = epoch;
                tracker?.Clear();
            }

            if (bound) loggedUnbound = false;
            else if (!loggedUnbound)
            {
                loggedUnbound = true;
                Log("[DepartCustody] No campaign game is running, so a leaving member's items are not kept.");
            }

            return bound;
        }

        // A fault here must never stop the lane that called: it is logged and the call reports nothing kept.
        private static bool Failed(string step, Exception ex)
        {
            CoopMod.Logger.LogWarning("[DepartCustody] The " + step + " step failed: " + ex.GetType().Name);
            return false;
        }

        private static void Log(string message) => CoopMod.Logger.LogInfo(message);
    }
}
