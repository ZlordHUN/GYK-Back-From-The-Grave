using System;
using System.Collections.Generic;
using DarkTonic.MasterAudio;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // Kept out of the harness-linked presentation sources: the native effects
    // of an observed scene's end that need the live game.
    public static partial class CutsceneSyncPatches
    {
        // The last observed-control lease was released while something else
        // still held the screen, so the controls stayed locked. Give them back
        // once that clears, unless another lease or the game took or restored
        // them meanwhile.
        private static ObservedControlLease deferredControlRestoreLease;
        private static float deferredControlRestoreSince;
        private const float DeferredControlRestoreWindowSeconds = 20f;

        private static void NoteDeferredControlRestore(ObservedControlLease lease)
        {
            if (lease == null)
                return;
            deferredControlRestoreLease = lease;
            deferredControlRestoreSince = Time.realtimeSinceStartup;
            CoopMod.Logger.LogInfo(
                "[CutsceneSync] Kept the local player's controls after the observed scene ended (held by: " +
                DescribeControlCustody() +
                "); they come back once that clears");
        }

        private static void TickDeferredControlRestore()
        {
            ObservedControlLease lease = deferredControlRestoreLease;
            if (lease == null)
                return;

            BaseCharacterComponent target =
                lease.LocalControlTarget as BaseCharacterComponent;
            bool expired = Time.realtimeSinceStartup - deferredControlRestoreSince >
                DeferredControlRestoreWindowSeconds;
            if (observedControlLeases.Count != 0 || target == null ||
                target.control_enabled || expired)
            {
                deferredControlRestoreLease = null;
                if (expired && target != null && !target.control_enabled &&
                    observedControlLeases.Count == 0)
                {
                    CoopMod.Logger.LogWarning(
                        "[CutsceneSync] Stopped waiting to give the local player's controls back (still held by: " +
                        DescribeControlCustody() + ")");
                }
                return;
            }

            ObservedControlLeaseReleaseHooks hooks =
                CreateObservedControlLeaseReleaseHooks();
            if (!IsObservedControlLeaseTargetCurrent(lease, hooks))
            {
                deferredControlRestoreLease = null;
                return;
            }
            if (HasObservedControlSuccessorCustody(hooks, null, lease))
                return;

            deferredControlRestoreLease = null;
            RestoreLocalPlayerControls(lease, null);
            CoopMod.Logger.LogInfo(
                "[CutsceneSync] Gave the local player's controls back after the observed scene " +
                $"(enabled={target.control_enabled})");
        }

        // Online co-op ended: the deferred restore and the bell mark belong to
        // that session's scenes.
        internal static void ResetSceneEndControls()
        {
            deferredControlRestoreLease = null;
            deferredControlRestoreSince = 0f;
            gerryDonkeyBellSession = null;
            gerryArrivalBellAlreadyRang = false;
            MuteDonkeyArrivalBell = false;
        }

        private static string DescribeControlCustody()
        {
            var held = new List<string>();
            try
            {
                ObservedControlLeaseReleaseHooks hooks =
                    CreateObservedControlLeaseReleaseHooks();
                if (FindCurrentObservedControlLease(hooks) != null)
                    held.Add("another observed scene");
                if (HasActiveLocalCutscenePresentationExceptExactRetiringEngine(null, null))
                    held.Add("a local scene");
                if (remoteCutsceneSession != null &&
                    IsSelectedRemoteCutsceneCurrent(remoteCutsceneSession))
                    held.Add("a remote scene");
                if (NpcInteractionSyncPatches.HasLocalNpcVisualAuthority())
                    held.Add("a local NPC conversation");
                int widgets = OnlineDialoguePatches.GetVisibleLocalDialogueWidgets().Count;
                if (widgets != 0)
                    held.Add(widgets + " local dialogue widget(s)");
            }
            catch (Exception ex)
            {
                held.Add("unknown (" + ex.Message + ")");
            }
            return held.Count == 0 ? "nothing now" : string.Join(", ", held.ToArray());
        }

        // Gerry's dig-up: Donkey's arrival event rings his bell. A watching
        // player fires that event only when the scene ends, long after the
        // bell rang for the player running it ("I remember that sound").
        // Ring it here when Donkey arrives in the scene, and keep the event's
        // own bell silent when the scene's end fires it.
        private const string DonkeyBellSound = "donkey_bell";
        private static RemoteCutsceneSession gerryDonkeyBellSession;
        // Set while the scene's end applies Gerry's final state for a session
        // that already rang the bell.
        private static bool gerryArrivalBellAlreadyRang;
        internal static bool MuteDonkeyArrivalBell { get; private set; }

        internal static void NotifyCanonicalPuffFx(ulong originSteamId, string objId)
        {
            try
            {
                RemoteCutsceneSession session = remoteCutsceneSession;
                if (!string.Equals(objId, DONKEY_WGO_ID, StringComparison.Ordinal) ||
                    session == null ||
                    session.SenderID.m_SteamID != originSteamId ||
                    session.MirrorsLocalExecution ||
                    ReferenceEquals(gerryDonkeyBellSession, session) ||
                    !IsGerryDigUpScript(session.ScriptName) ||
                    !IsRemoteCutsceneSessionLiveForVisuals(session))
                {
                    return;
                }

                gerryDonkeyBellSession = session;
                MasterAudio.PlaySound(DonkeyBellSound, 1f, null, 0f, null, null, false, false);
                CoopMod.Logger.LogInfo(
                    "[CutsceneSync] Rang Donkey's bell as he arrived in the observed Gerry dig-up");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CutsceneSync] Could not ring Donkey's bell: " + ex.Message);
            }
        }

        // Whether this completing session already rang the bell. Consumes the mark.
        private static bool TakeGerryDonkeyBellRang(RemoteCutsceneSession session)
        {
            bool rang = session != null && ReferenceEquals(gerryDonkeyBellSession, session);
            if (rang)
                gerryDonkeyBellSession = null;
            return rang;
        }

        private static void FireDonkeyArrivalEvent(WorldGameObject donkey, bool muteBell)
        {
            MuteDonkeyArrivalBell = muteBell;
            try
            {
                donkey.FireEvent(DONKEY_CEMETERY_ARRIVAL_EVENT, 0f);
            }
            finally
            {
                MuteDonkeyArrivalBell = false;
            }
        }

        internal static bool ShouldMuteSound(string sType) =>
            MuteDonkeyArrivalBell &&
            string.Equals(sType, DonkeyBellSound, StringComparison.Ordinal);
    }

    /// <summary>
    /// Keeps the second ring of Donkey's bell silent while the scene's end
    /// fires his arrival event on a player who already heard it.
    /// </summary>
    [HarmonyPatch]
    internal static class DonkeyArrivalBellMutePatch
    {
        private static readonly Type[] PlaySoundArgs =
        {
            typeof(string), typeof(float), typeof(float?), typeof(float), typeof(string), typeof(double?),
            typeof(bool), typeof(bool)
        };

        private static bool Prepare() =>
            AccessTools.Method(typeof(MasterAudio), "PlaySound", PlaySoundArgs) != null;

        [HarmonyPatch(typeof(MasterAudio), "PlaySound", new[]
        {
            typeof(string), typeof(float), typeof(float?), typeof(float), typeof(string), typeof(double?),
            typeof(bool), typeof(bool)
        })]
        [HarmonyPrefix]
        private static bool PlaySoundPrefix(string sType, ref PlaySoundResult __result)
        {
            if (!CutsceneSyncPatches.ShouldMuteSound(sType))
                return true;
            __result = null;
            return false;
        }
    }
}
