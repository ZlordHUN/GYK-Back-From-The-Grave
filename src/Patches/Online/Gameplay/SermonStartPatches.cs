using System;
using System.Reflection;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Decision 78: one ordinary sermon per bishop week and one winner per church.
    /// A member's press is held and sent to the host, and the menu's native close
    /// block (PrayCraftGUI._block_close) stays on until the answer or the 5 s timeout.
    /// On an accepting answer the press is replayed once, and the native press,
    /// roll and drops run on the member's game. An accepted start that cannot run
    /// (the menu is gone or the timeout passed) is given back with an abandon. A
    /// replay that runs is reported with a begun, so the start cannot be given back
    /// afterwards. A refused press runs nothing and shows one short line. The host
    /// decides the same way for its own press. Offline play keeps the native path.
    /// </summary>
    [HarmonyPatch(typeof(PrayCraftGUI))]
    internal static class SermonStartPatches
    {
        /// <summary>How long a held press waits for the host's answer before the menu is released.</summary>
        internal const float AnswerTimeoutSeconds = 5f;

        private static readonly FieldInfo Blocked = Field(typeof(PrayCraftGUI), "_block_close");
        private static readonly FieldInfo Resources = Field(typeof(PrayCraftGUI), "_res_craft");
        private static bool replayPermit;
        private static bool hostAccepted;
        private static ulong localOperation;
        private static Hold hold;

        /// <summary>The live host inputs: the host's own flag and the host clock.</summary>
        internal static SermonStartHostSeams LiveSeams()
        {
            return new SermonStartHostSeams(
                new NativeHostFlag(),
                () => SteamP2PManager.HostCommandNowTicks() / 10000000f);
        }

        [HarmonyPatch(typeof(PrayCraftGUI), nameof(PrayCraftGUI.OnPrayButtonPressed))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static bool OnPrayButtonPressed_Prefix(PrayCraftGUI __instance)
        {
            // The one replayed press, sent by an accepting answer, runs natively.
            if (replayPermit)
            {
                replayPermit = false;
                return true;
            }

            // The native first no-op for a blocked menu stays native. A held menu is blocked, so a second press is a no-op.
            if (__instance == null || IsBlocked(__instance))
                return true;
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            if (coop == null || !coop.IsOnlineCoopEnabled)
                return true;

            if (!TryReadPress(__instance, out long altarId, out string zoneId, out string prayerId))
            {
                ShowLine("The sermon could not start here.");
                return false;
            }

            if (coop.IsHost)
            {
                DecideOnHost(altarId, zoneId, prayerId);
                return hostAccepted;
            }

            // A member holds the press and asks the host. Nothing runs until the answer.
            var held = new Hold
            {
                Gui = __instance,
                AltarId = altarId,
                ZoneId = zoneId,
                PrayerId = prayerId,
                Nonce = SermonStartSend.NewNonce(),
            };
            hold = held;
            SetBlocked(__instance, true);
            bool sent = SermonStartSend.TrySend(SermonStartWire.StartKind, altarId, held.Nonce, zoneId, prayerId,
                code => OnMemberAnswer(held, code), out string _);
            if (!sent)
            {
                hold = null;
                SetBlocked(__instance, false);
                ShowLine("The sermon could not start here.");
                return false;
            }

            GJTimer.AddTimer(AnswerTimeoutSeconds, () => OnTimeout(held));
            return false;
        }

        [HarmonyPatch(typeof(PrayCraftGUI), nameof(PrayCraftGUI.OnPrayButtonPressed))]
        [HarmonyFinalizer]
        internal static Exception OnPrayButtonPressed_Finalizer(Exception __exception)
        {
            // A replay that throws must not leave the permit set for a later press.
            if (__exception != null)
                replayPermit = false;
            return __exception;
        }

        /// <summary>
        /// The host's own press. The host records its start in its book and runs
        /// its native press. The week's flag is then set by that native press.
        /// </summary>
        private static void DecideOnHost(long altarId, string zoneId, string prayerId)
        {
            hostAccepted = false;
            HostCommandComposition host = HostCommandComposition.Current;
            if (host == null || !SermonStartArbiter.TryCreateChurchKey((ulong)altarId, zoneId, out HostCommandResourceKey church))
            {
                ShowLine("The sermon could not start here.");
                return;
            }

            if (!new NativeHostFlag().TryReadPrayedThisWeek(out bool spent))
            {
                ShowLine("The sermon could not start here.");
                return;
            }

            ulong local = SteamIdCharacterResolver.LocalSteamId;
            localOperation = localOperation == ulong.MaxValue ? 1UL : localOperation + 1UL;
            byte code = host.SermonStarts.Decide(local, host.SermonStarts.SessionEpoch, localOperation, church,
                prayerId, spent, SteamP2PManager.HostCommandNowTicks() / 10000000f, out bool accepted);
            hostAccepted = accepted;
            if (!accepted)
                ShowLine(LineFor(code));
        }

        /// <summary>The host's answer to one held press. A late answer for a press whose time ran out still answers it.</summary>
        private static void OnMemberAnswer(Hold held, byte code)
        {
            if (held.Answered)
                return;
            held.Answered = true;
            if (ReferenceEquals(hold, held))
                hold = null;

            if (code == SermonStartWire.AcceptedCode)
            {
                if (!held.TimedOut && IsCurrent(held.Gui))
                {
                    // The accepted press is the starter's: its pray graph may write under the sermon's token (decision CX).
                    SceneWriteGuestLive.OpenSermon(held.Nonce);
                    Replay(held);
                    return;
                }

                // The accept cannot run: give the start back, so the week is not lost.
                SendFollowUp(SermonStartWire.AbandonKind, held);
                if (!held.TimedOut)
                {
                    Unblock(held.Gui);
                    ShowLine("The sermon could not start here.");
                }

                return;
            }

            if (!held.TimedOut)
            {
                Unblock(held.Gui);
                ShowLine(LineFor(code));
            }
        }

        /// <summary>The 5 s bound: the menu is released, and the press is no longer held. A late accept is still given back.</summary>
        private static void OnTimeout(Hold held)
        {
            if (held.Answered || held.TimedOut)
                return;
            held.TimedOut = true;
            Unblock(held.Gui);
            ShowLine("The sermon could not start here.");
        }

        /// <summary>Runs the one replayed press. The begun is sent first, so an abandon can no longer name this start.</summary>
        private static void Replay(Hold held)
        {
            Unblock(held.Gui);
            SendFollowUp(SermonStartWire.BegunKind, held);
            replayPermit = true;
            try
            {
                held.Gui.OnPrayButtonPressed();
            }
            finally
            {
                replayPermit = false;
            }
        }

        private static void SendFollowUp(byte kind, Hold held)
        {
            // Abandon and begun carry the start's nonce and fields. Their answers are not waited for.
            SermonStartSend.TrySend(kind, held.AltarId, held.Nonce, held.ZoneId, held.PrayerId, null, out string _);
        }

        private static string LineFor(byte code)
        {
            if (code == SermonStartWire.UnderWayCode) return "Another sermon is under way.";
            if (code == SermonStartWire.WeekSpentCode) return "The sermon for this week is done.";
            return "The sermon could not start here.";
        }

        /// <summary>The menu still shows this press, and the native GUI still stands. Our own close block does not count.</summary>
        private static bool IsCurrent(PrayCraftGUI gui)
        {
            return gui != null && GUIElements.me != null &&
                ReferenceEquals(GUIElements.me.pray_craft, gui) && gui.isActiveAndEnabled;
        }

        private static void SetBlocked(PrayCraftGUI gui, bool value)
        {
            if (gui != null && Blocked != null)
                Blocked.SetValue(gui, value);
        }

        private static void Unblock(PrayCraftGUI gui)
        {
            SetBlocked(gui, false);
        }

        private static bool IsBlocked(PrayCraftGUI gui)
        {
            return Blocked != null && (bool)Blocked.GetValue(gui);
        }

        private static bool TryReadPress(PrayCraftGUI gui, out long altarId, out string zoneId, out string prayerId)
        {
            altarId = 0L;
            zoneId = null;
            prayerId = null;
            var menu = Resources == null ? null : Resources.GetValue(gui) as ResourceBasedCraftGUI;
            WorldGameObject altar = menu == null ? null : menu.GetCrafteryWGO();
            WorldZone zone = altar == null ? null : altar.GetMyWorldZone();
            string prayer = gui.pray_craft == null ? null : gui.pray_craft.id;
            if (altar == null || altar.unique_id <= 0L || zone == null || string.IsNullOrEmpty(zone.id) ||
                string.IsNullOrEmpty(prayer))
                return false;
            altarId = altar.unique_id;
            zoneId = zone.id;
            prayerId = prayer;
            return true;
        }

        private static void ShowLine(string text)
        {
            WorldGameObject speaker = MainGame.me?.player_char?.wgo;
            if (speaker == null)
                return;
            SpeechBubbleGUI.ShowMessage(
                speaker_id: speaker.unique_id,
                txt: text,
                link: speaker.transform,
                on_disappeared: null,
                show_to_left: false,
                use_world_cam: true,
                type: SpeechBubbleGUI.SpeechBubbleType.Talk,
                is_player: true);
        }

        private static FieldInfo Field(Type type, string name) =>
            type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        /// <summary>One held press of this member, from its send to its answer or its timeout.</summary>
        private sealed class Hold
        {
            internal PrayCraftGUI Gui;
            internal long AltarId;
            internal string ZoneId;
            internal string PrayerId;
            internal byte[] Nonce;
            internal bool Answered;
            internal bool TimedOut;
        }

        /// <summary>
        /// The host's prayed_this_week on its own player: the campaign flag it decides from,
        /// writes on a win and clears when a winner gives its start back. Each write is a
        /// campaign-key write, so the native player-parameter path publishes it to members.
        /// </summary>
        private sealed class NativeHostFlag : ISermonStartHostFlag
        {
            public bool TryReadPrayedThisWeek(out bool spent)
            {
                spent = false;
                GameRes parameters = MainGame.me?.player?.data?.GetParams();
                if (parameters == null)
                    return false;
                spent = parameters.Get("prayed_this_week", 0f) >= 1f;
                return true;
            }

            public bool TryMarkPrayedThisWeek()
            {
                return WriteFlag(1f);
            }

            public bool TryClearPrayedThisWeek()
            {
                return WriteFlag(0f);
            }

            private static bool WriteFlag(float value)
            {
                // Only the host writes the campaign flag, and only on its own live player.
                OnlineCoopManager coop = OnlineCoopManager.Instance;
                WorldGameObject player = MainGame.me?.player;
                if (coop == null || !coop.IsOnlineCoopEnabled || !coop.IsHost || player == null)
                    return false;
                player.SetParam("prayed_this_week", value);
                return true;
            }
        }
    }
}
