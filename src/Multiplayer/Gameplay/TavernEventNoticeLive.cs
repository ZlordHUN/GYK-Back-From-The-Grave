using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's side of the tavern event notice (decision 113, note FY). The host sends one notice each time its own copy changes the
    /// tavern engine's visitors: through a guest's applier (the applier announces it, and the guest is excluded for the visitor move), or
    /// through the host's own native run (the Harmony postfixes in SceneWriteTavernEventPatches call <see cref="Announce"/>).
    /// </summary>
    internal static class TavernEventNoticeHost
    {
        private static ulong sequence;
        private static bool suppressed;

        /// <summary>
        /// True while an applier runs the host's native call itself: the postfix then does nothing, and the applier announces. Set and
        /// cleared only by <see cref="RunNative"/>.
        /// </summary>
        internal static bool Suppressed => suppressed;

        /// <summary>Runs one native host call with the postfix announce suppressed (the applier announces the change itself).</summary>
        internal static bool RunNative(Action call)
        {
            if (call == null)
                return false;
            bool previous = suppressed;
            suppressed = true;
            try
            {
                call();
                return true;
            }
            finally
            {
                suppressed = previous;
            }
        }

        /// <summary>
        /// Encodes the next host sequence and sends the record to every admitted member except the host and
        /// <paramref name="exceptSteamId"/>. False, with no send, when no session runs or the record cannot be encoded.
        /// </summary>
        internal static bool Announce(byte operation, ulong exceptSteamId, IList<TavernEventNoticeWire.Entry> entries)
        {
            ulong epoch = SceneStartSend.CurrentSessionGeneration();
            if (epoch == 0UL || sequence == ulong.MaxValue)
                return false;
            ulong next = sequence + 1UL;
            if (!TavernEventNoticeWire.TryEncode(operation, epoch, next, entries, out byte[] record) ||
                !HostCommandMessageCodec.TryEncodeTavernEventNotice(record, out byte[] message))
                return false;
            sequence = next;

            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null)
                return false;
            ulong host = SteamUser.GetSteamID().m_SteamID;
            foreach (ulong member in SceneStartLive.AdmittedMembers())
            {
                if (member != 0UL && member != host && member != exceptSteamId)
                    transport.SendHostCommandTavernNotice(member, message);
            }

            return true;
        }

        /// <summary>
        /// The host's own native change (postfix): announces it to every member, unless an applier is running the call. The spawn lists
        /// the objects the postfix found, with the flags the node set on them.
        /// </summary>
        internal static void AnnounceNative(byte operation, IList<TavernEventNoticeWire.Entry> entries)
        {
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            if (suppressed || coop == null || !coop.IsHost)
                return;
            Announce(operation, 0UL, entries ?? new TavernEventNoticeWire.Entry[0]);
        }
    }

    /// <summary>
    /// The member's apply of a tavern event notice (decision 113, note FY). The notice is applied once, by sequence, from the host only.
    /// A visitor flag for an object the member does not have yet is held (see <see cref="TavernEventNoticeMemberPlan.DeferSeconds"/>).
    /// </summary>
    internal static class TavernEventNoticeReceiver
    {
        private static readonly TavernEventNoticeMemberPlan plan = new TavernEventNoticeMemberPlan();

        /// <summary>Accepts one notice record from opcode 131. False when it is refused or skipped; nothing changes then.</summary>
        public static bool TryAccept(ulong sender, byte[] record)
        {
            HostCommandClientSender client = HostCommandClientSender.Current;
            bool senderIsHost = client != null && sender != 0UL && sender == client.HostSteamId;
            ulong currentEpoch = client == null ? 0UL : client.SessionEpoch;
            return plan.Accept(new Member(), senderIsHost, currentEpoch, record, Time.realtimeSinceStartup, Log);
        }

        /// <summary>Retries the held flags. Called when a world object is added, so a held entry lands as soon as its object exists.</summary>
        public static void Drain()
        {
            plan.Drain(new Member(), Time.realtimeSinceStartup, Log);
        }

        private static void Log(string message)
        {
            CoopMod.Logger.LogWarning("[TavernEvent] " + message);
        }

        /// <summary>The game's member copy: the tavern engine and the world object lookup.</summary>
        private sealed class Member : ITavernEventNoticeMember
        {
            public bool VisitorsRemoved
            {
                get
                {
                    PlayersTavernEngine engine = Engine();
                    return engine != null && engine.visitors_temporarily_removed;
                }
            }

            public bool TryRemoveVisitors()
            {
                PlayersTavernEngine engine = Engine();
                if (engine == null)
                    return false;
                engine.TemporarilyRemoveVisitors();
                return true;
            }

            public bool TryPlaceVisitorsBack()
            {
                PlayersTavernEngine engine = Engine();
                if (engine == null)
                    return false;
                engine.PlaceVisitorsBackAfterEvent();
                return true;
            }

            public bool TrySetFlags(long uniqueId, byte flags)
            {
                WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
                if (wgo == null || wgo.is_removed || wgo.data == null)
                    return false;
                if ((flags & TavernEventNoticeWire.IsInEventFlag) != 0)
                    wgo.SetParam("is_in_event", 1f);
                if ((flags & TavernEventNoticeWire.IsCustomAnimFlag) != 0)
                    wgo.SetParam("is_custom_anim", 1f);
                return true;
            }

            private static PlayersTavernEngine Engine()
            {
                return MainGame.game_started ? MainGame.me?.save?.players_tavern_engine : null;
            }
        }
    }
}
