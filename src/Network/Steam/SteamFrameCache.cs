using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// At most one Steam client query per frame for the local Steam ID, the
    /// queried lobby's owner and its ordered member list. Per-packet peer and
    /// session checks read these through Steam's inter-process API many times
    /// per message; under Wine each read crosses into the Windows Steam client
    /// and costs milliseconds per packet. SteamFrameCachePatches serves the
    /// Steamworks reads from here, so every caller shares one snapshot.
    ///
    /// The snapshot is cleared when the frame changes, before and after Steam
    /// dispatches its callbacks, and by the lobby callbacks themselves, so a
    /// member who left is never reported current after the callback that
    /// reports it; otherwise the answer is at most one frame old. Off the main
    /// thread (no frame counter) and while the cache itself refreshes, every
    /// read goes to Steam directly.
    /// </summary>
    internal static class SteamFrameCache
    {
        private static readonly object Gate = new object();
        private static readonly List<ulong> Members = new List<ulong>();
        private static int membersFrame = -1;
        private static ulong membersLobby;
        private static int ownerFrame = -1;
        private static CSteamID lobbyOwner = CSteamID.Nil;
        private static int localFrame = -1;
        private static CSteamID localSteamId = CSteamID.Nil;
        [ThreadStatic] private static int refreshing;

        /// <summary>True while the cache reads Steam itself; its patches must pass through.</summary>
        internal static bool IsRefreshing => refreshing > 0;

        internal static CSteamID LocalSteamId =>
            TryGetLocalSteamId(out CSteamID id) ? id : SteamUser.GetSteamID();

        internal static bool TryGetLocalSteamId(out CSteamID id)
        {
            id = CSteamID.Nil;
            if (refreshing > 0 || !TryGetFrame(out int frame))
                return false;
            lock (Gate)
            {
                if (localFrame != frame)
                {
                    CSteamID fresh;
                    refreshing++;
                    try { fresh = SteamUser.GetSteamID(); }
                    finally { refreshing--; }
                    localSteamId = fresh;
                    localFrame = frame;
                }
                id = localSteamId;
                return true;
            }
        }

        internal static bool TryGetLobbyOwner(CSteamID lobby, out CSteamID owner)
        {
            owner = CSteamID.Nil;
            if (lobby == CSteamID.Nil || refreshing > 0 || !TryGetFrame(out int frame))
                return false;
            lock (Gate)
            {
                SelectLobby(lobby);
                if (ownerFrame != frame)
                {
                    CSteamID fresh;
                    refreshing++;
                    try { fresh = SteamMatchmaking.GetLobbyOwner(lobby); }
                    finally { refreshing--; }
                    lobbyOwner = fresh;
                    ownerFrame = frame;
                }
                owner = lobbyOwner;
                return true;
            }
        }

        internal static bool TryGetLobbyMemberCount(CSteamID lobby, out int count)
        {
            count = 0;
            if (lobby == CSteamID.Nil || refreshing > 0 || !TryGetFrame(out int frame))
                return false;
            lock (Gate)
            {
                RefreshMembers(lobby, frame);
                count = Members.Count;
                return true;
            }
        }

        /// <summary>
        /// The member at <paramref name="index"/> in Steam's own order. An index
        /// outside the snapshot is left to Steam, which defines that answer.
        /// </summary>
        internal static bool TryGetLobbyMemberByIndex(CSteamID lobby, int index, out CSteamID member)
        {
            member = CSteamID.Nil;
            if (lobby == CSteamID.Nil || refreshing > 0 || !TryGetFrame(out int frame))
                return false;
            lock (Gate)
            {
                RefreshMembers(lobby, frame);
                if (index < 0 || index >= Members.Count)
                    return false;
                member = new CSteamID(Members[index]);
                return true;
            }
        }

        internal static bool IsLobbyMember(CSteamID lobby, CSteamID peer)
        {
            if (lobby == CSteamID.Nil || peer == CSteamID.Nil)
                return false;
            if (refreshing > 0 || !TryGetFrame(out int frame))
                return QueryIsMember(lobby, peer);
            lock (Gate)
            {
                RefreshMembers(lobby, frame);
                return Members.Contains(peer.m_SteamID);
            }
        }

        /// <summary>Lobby entered, left, or membership changed.</summary>
        internal static void InvalidateMembers()
        {
            lock (Gate)
            {
                membersFrame = -1;
                membersLobby = 0UL;
                Members.Clear();
                ownerFrame = -1;
                lobbyOwner = CSteamID.Nil;
            }
        }

        /// <summary>Steam login, session change, or Steam callback dispatch.</summary>
        internal static void InvalidateAll()
        {
            lock (Gate)
            {
                localFrame = -1;
                localSteamId = CSteamID.Nil;
            }
            InvalidateMembers();
        }

        // Caller holds Gate. One lobby is cached at a time; asking about another
        // lobby drops the previous lobby's members and owner.
        private static void SelectLobby(CSteamID lobby)
        {
            if (membersLobby == lobby.m_SteamID)
                return;
            membersLobby = lobby.m_SteamID;
            membersFrame = -1;
            Members.Clear();
            ownerFrame = -1;
            lobbyOwner = CSteamID.Nil;
        }

        // Caller holds Gate.
        private static void RefreshMembers(CSteamID lobby, int frame)
        {
            SelectLobby(lobby);
            if (membersFrame == frame)
                return;
            Members.Clear();
            refreshing++;
            try
            {
                int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
                for (int i = 0; i < count; i++)
                    Members.Add(SteamMatchmaking.GetLobbyMemberByIndex(lobby, i).m_SteamID);
            }
            finally { refreshing--; }
            membersFrame = frame;
        }

        private static bool QueryIsMember(CSteamID lobby, CSteamID peer)
        {
            refreshing++;
            try
            {
                int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
                for (int i = 0; i < count; i++)
                {
                    if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i) == peer)
                        return true;
                }
                return false;
            }
            finally { refreshing--; }
        }

        private static bool TryGetFrame(out int frame)
        {
            try
            {
                frame = Time.frameCount;
                return true;
            }
            catch (UnityException)
            {
                frame = -1;
                return false;
            }
        }
    }
}
