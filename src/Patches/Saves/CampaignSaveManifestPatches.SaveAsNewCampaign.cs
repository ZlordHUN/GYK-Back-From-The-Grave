using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Utils;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The product's route for "Save as new campaign": the explicit fork of the running campaign
    /// into a separate campaign with its own identity, history and save slot. The product supplies
    /// one; a build or a test with none has no such option at all.
    /// </summary>
    internal interface IManagedSlotNewCampaignFork
    {
        /// <summary>The typed host save setting. A route that cannot read it is off.</summary>
        bool IsEnabled { get; }

        /// <summary>
        /// Runs one fork of the running campaign on the local host's authority and answers how it
        /// ended. The entry has already validated that this is the host of the running game's
        /// session slot and that no remote peer is admitted. Main thread only: it serializes the
        /// native world.
        /// </summary>
        NewCampaignForkAnswer Fork(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session);
    }

    /// <summary>What the save menu shows for "Save as new campaign".</summary>
    internal enum NewCampaignForkMenuState : byte
    {
        /// <summary>No entry: not the host's own campaign session, or the route is off.</summary>
        Hidden = 0,

        /// <summary>The entry is there but disabled: another player is admitted. Forks with other players come later.</summary>
        Unavailable = 1,

        /// <summary>The entry is there and works.</summary>
        Available = 2
    }

    /// <summary>
    /// "Save as new campaign": the host's explicit fork. It makes a separate campaign (a new
    /// campaign id, its own history and save slot) whose lineage names the running campaign's
    /// current head as its parent. The running campaign is untouched: its head, slot and history do
    /// not change, and the session stays on it.
    /// <list type="bullet">
    /// <item>Only the authenticated host of the running game's own managed campaign slot gets the
    /// entry; a client never sees it.</item>
    /// <item>It has the typed save's roster rule: the host must be the whole roster. With another
    /// player admitted the entry is disabled and says that forks with other players come in a
    /// later version.</item>
    /// <item>It runs on the next timer tick (the native capture gate refuses a capture inside a
    /// public SaveGame call, and the tick also gives the saving indicator a frame), shows the saving
    /// indicator while it runs, and ends with one chat line that names the new campaign, or says
    /// why none was made and that the original is unchanged.</item>
    /// <item>It is never a native save and never falls back to the interim redirect: it either
    /// makes the campaign or reports that it did not.</item>
    /// </list>
    /// </summary>
    public static partial class CampaignSaveManifestPatches
    {
        /// <summary>The line shown when the entry is used while another player is admitted.</summary>
        internal const string NewCampaignRosterLine =
            "[System] Save as new campaign is not available while other players are in the " +
            "session; forks with other players come in a later version.";

        /// <summary>
        /// Where the product supplies its route. Implemented only by the product build; a build
        /// without it has no route.
        /// </summary>
        static partial void ResolveProductNewCampaignForkRoute(ref IManagedSlotNewCampaignFork route);

        private static IManagedSlotNewCampaignFork newCampaignForkRoute;
        private static int newCampaignForkPending;

        /// <summary>The route set here (a test double), else the product's. Null leaves no option.</summary>
        internal static IManagedSlotNewCampaignFork NewCampaignForkRoute
        {
            get
            {
                IManagedSlotNewCampaignFork route = newCampaignForkRoute;
                if (route == null) ResolveProductNewCampaignForkRoute(ref route);
                return route;
            }
            set { newCampaignForkRoute = value; }
        }

        /// <summary>
        /// What the in-game save menu is to show: nothing for a client, a process that is not the
        /// host of its running campaign slot, or a route that is off; a disabled entry while
        /// another player is admitted; a working entry otherwise.
        /// </summary>
        internal static NewCampaignForkMenuState GetNewCampaignForkMenuState()
        {
            try
            {
                IManagedSlotNewCampaignFork route = NewCampaignForkRoute;
                if (route == null) return NewCampaignForkMenuState.Hidden;
                bool enabled;
                try { enabled = route.IsEnabled; }
                catch (Exception) { enabled = false; }
                if (!enabled) return NewCampaignForkMenuState.Hidden;

                MainGame game = MainGame.me;
                SaveSlotData sessionSlot = game?.save_slot;
                GameSave save = game?.save;
                if (!MainGame.game_started || game == null || save == null || sessionSlot == null ||
                    !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        sessionSlot.filename_no_extension))
                    return NewCampaignForkMenuState.Hidden;
                if (!IsForkableHostSave(sessionSlot, save, out _, out _, out _,
                        out SteamP2PManager transport, out _, out _, out _, out _))
                    return NewCampaignForkMenuState.Hidden;
                return IsTheHostTheWholeRoster(transport)
                    ? NewCampaignForkMenuState.Available
                    : NewCampaignForkMenuState.Unavailable;
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[CampaignFork] The menu state could not be read: " +
                    exception.GetType().Name + ": " + exception.Message);
                return NewCampaignForkMenuState.Hidden;
            }
        }

        /// <summary>
        /// Starts "Save as new campaign" for the host's running campaign. The callback runs exactly
        /// once, on the main thread, with how it ended; it runs at once for a refusal and on the next
        /// timer tick otherwise. A second start while one is pending is ignored.
        /// </summary>
        internal static void StartSaveAsNewCampaign(Action<NewCampaignForkAnswer> completed)
        {
            Action<NewCampaignForkAnswer> completeOnce = NewCampaignCompleteOnce(completed);
            if (Interlocked.CompareExchange(ref newCampaignForkPending, 1, 0) != 0)
            {
                CoopMod.Logger.LogInfo("[CampaignFork] A save as a new campaign is already running.");
                return;
            }
            Action<NewCampaignForkAnswer> finish = answer =>
            {
                Interlocked.Exchange(ref newCampaignForkPending, 0);
                completeOnce(answer);
            };

            NewCampaignForkMenuState state = GetNewCampaignForkMenuState();
            if (state == NewCampaignForkMenuState.Hidden)
            {
                // The entry is not shown in this state, so this is a stale click: say nothing new.
                CoopMod.Logger.LogInfo("[CampaignFork] The entry is not available in this session.");
                finish(NewCampaignForkAnswer.NotAttempted);
                return;
            }
            if (state == NewCampaignForkMenuState.Unavailable)
            {
                TellTheHost(NewCampaignRosterLine);
                finish(NewCampaignForkAnswer.NotCreated(
                    "other players are in the session; forks with other players come later"));
                return;
            }

            IManagedSlotNewCampaignFork route = NewCampaignForkRoute;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            SaveSlotData sessionSlot = game?.save_slot;
            string refusal = null;
            if (route == null || !IsForkableHostSave(sessionSlot, save, out MainGame validGame,
                    out SaveSlotData validSessionSlot, out ActorOperationSessionBinding session,
                    out SteamP2PManager transport, out SteamLobbyManager lobby,
                    out ulong localActorSteamId, out ulong worldGenerationId, out refusal))
            {
                TellTheHost(NewCampaignForkLine(NewCampaignForkAnswer.NotCreated(
                    string.IsNullOrEmpty(refusal) ? "the session changed" : refusal)));
                finish(NewCampaignForkAnswer.NotCreated(refusal));
                return;
            }

            ShowSavingIndicator(true);
            try
            {
                GJTimer.AddTimer(0f, delegate
                {
                    RunNewCampaignFork(route, validGame, save, validSessionSlot, session, transport,
                        lobby, localActorSteamId, worldGenerationId, finish);
                });
            }
            catch (Exception exception)
            {
                ShowSavingIndicator(false);
                CoopMod.Logger.LogWarning("[CampaignFork] The fork could not be scheduled: " +
                    exception.GetType().Name + ": " + exception.Message);
                NewCampaignForkAnswer answer = NewCampaignForkAnswer.NotCreated(
                    "the save could not be started");
                TellTheHost(NewCampaignForkLine(answer));
                finish(answer);
            }
        }

        private static void RunNewCampaignFork(IManagedSlotNewCampaignFork route, MainGame game,
            GameSave save, SaveSlotData sessionSlot, ActorOperationSessionBinding session,
            SteamP2PManager transport, SteamLobbyManager lobby, ulong localActorSteamId,
            ulong worldGenerationId, Action<NewCampaignForkAnswer> finish)
        {
            // The same custody the typed save holds: the host, the game, the session slot, the
            // binding, the lobby, the actor and the world generation validated when it was asked for.
            if (!IsForkableHostSave(sessionSlot, save, out MainGame currentGame,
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
                CoopMod.Logger.LogWarning("[CampaignFork] The fork was dropped: " +
                    (string.IsNullOrEmpty(refusal) ? "the session changed" : refusal));
                NewCampaignForkAnswer dropped = NewCampaignForkAnswer.NotCreated(
                    "the session changed");
                TellTheHost(NewCampaignForkLine(dropped));
                finish(dropped);
                return;
            }

            // A peer admitted since the click keeps the roster rule: nothing is made.
            if (!IsTheHostTheWholeRoster(transport))
            {
                ShowSavingIndicator(false);
                TellTheHost(NewCampaignRosterLine);
                finish(NewCampaignForkAnswer.NotCreated(
                    "other players are in the session; forks with other players come later"));
                return;
            }

            NewCampaignForkAnswer answer;
            try
            {
                answer = route.Fork(game, save, sessionSlot, session) ??
                    NewCampaignForkAnswer.NotAttempted;
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[CampaignFork] The fork threw: " +
                    exception.GetType().Name + ": " + exception.Message);
                answer = NewCampaignForkAnswer.CommitUncertain("it failed unexpectedly (" +
                    exception.GetType().Name + ")");
            }
            ShowSavingIndicator(false);

            CoopMod.Logger.LogInfo("[CampaignFork] Save as new campaign ended: " + answer.Kind +
                (answer.CampaignName.Length == 0 ? string.Empty : " " + answer.CampaignName));
            TellTheHost(NewCampaignForkLine(answer));
            finish(answer);
        }

        /// <summary>
        /// The one chat line that tells the host how "Save as new campaign" ended. A made campaign
        /// is named; a refusal or a failure says why and that the original campaign is unchanged.
        /// </summary>
        internal static string NewCampaignForkLine(NewCampaignForkAnswer answer)
        {
            if (answer == null) answer = NewCampaignForkAnswer.NotAttempted;
            switch (answer.Kind)
            {
                case NewCampaignForkKind.Created:
                    return "[System] Saved as a new campaign (" + answer.CampaignName + "). It is " +
                        "a separate save in the list; the original campaign is unchanged.";
                case NewCampaignForkKind.CreatedSlotOwed:
                    return "[System] The new campaign (" + answer.CampaignName + ") was created, " +
                        "but its save is not finished: " + answer.Message + ". The original " +
                        "campaign is unchanged. Choose Save as new campaign again to finish it.";
                case NewCampaignForkKind.CommitUncertain:
                    return "[System] Could not confirm the new campaign: " + answer.Message +
                        ". The original campaign is unchanged. Restart the game to recover it.";
                case NewCampaignForkKind.NotCreated:
                    return "[System] Could not save as a new campaign: " + answer.Message +
                        ". The original campaign is unchanged.";
                default:
                    return "[System] Save as new campaign is not available. The original " +
                        "campaign is unchanged.";
            }
        }

        private static Action<NewCampaignForkAnswer> NewCampaignCompleteOnce(
            Action<NewCampaignForkAnswer> completed)
        {
            int done = 0;
            return answer =>
            {
                if (Interlocked.Exchange(ref done, 1) != 0) return;
                try { completed?.Invoke(answer); }
                catch (Exception exception)
                {
                    CoopMod.Logger.LogWarning("[CampaignFork] Completion callback: " +
                        exception.GetType().Name + ": " + exception.Message);
                }
            };
        }
    }
}
