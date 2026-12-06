using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.UI;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        private bool UpdateRedEyeIntroFormation()
        {
            RedEyeIntroFormationState state = redEyeIntroFormation;
            if (state == null)
                return false;

            if (GameLoadSync.Instance?.IsInIntroPhase != true)
            {
                if (IsRedEyeIntroFormationStateCurrent(
                        state,
                        requireActiveIntro: false,
                        allowNativeGraphInstance: true))
                    EndRedEyeIntroFormation("intro phase no longer active");
                else
                    AbortStaleRedEyeIntroFormation(state);
                return false;
            }

            if (!IsRedEyeIntroFormationStateCurrent(
                    state, allowNativeGraphInstance: true))
            {
                AbortStaleRedEyeIntroFormation(state);
                return false;
            }

            if (Time.realtimeSinceStartup - state.StartedAt >
                RedEyeFormationTimeoutSeconds)
            {
                EndRedEyeIntroFormation("source changed or timeout");
                return false;
            }

            PlayerComponent presentation = state.LocalPresentationPlayer;
            if (presentation == null)
            {
                EndRedEyeIntroFormation("presentation avatar missing");
                return false;
            }

            if (state.PostIntroSlotsCommitted)
            {
                MaintainRedEyePostIntroHouseFormation(state);
                return true;
            }

            for (int i = 0; i < state.HiddenRenderers.Count; i++)
            {
                Renderer renderer = state.HiddenRenderers[i].Key;
                if (renderer != null)
                    renderer.enabled = false;
            }

            if (state.LocalNameTag == null)
            {
                if (!EnsureRedEyeIntroFormationNameTag(state) ||
                    !IsRedEyeIntroFormationStateCurrent(state))
                    return false;
            }

            ApplyRedEyeIntroNameTagVisibility(
                state, state.StartAttempt.LocalActor.SteamId);

            RedEyeLineupRoster roster = GetRedEyeLineup(state);
            if (roster.Count == 0)
                return true;

            WorldGameObject redEyeActor = ResolveRedEyeActor(state);
            Vector3 anchor = state.LocalSourcePlayer.transform.position;
            Vector3 towardRedEye = Vector3.right;
            // The raw vector from the anchor to Red Eye goes to the calculator,
            // which applies the one shared threshold: zero means "no usable
            // direction" and lays the party out as if Red Eye stood to the right.
            float towardX = 0f;
            float towardY = 0f;
            if (redEyeActor != null)
            {
                Vector3 delta = redEyeActor.transform.position - anchor;
                delta.z = 0f;
                towardX = delta.x;
                towardY = delta.y;
                if (delta.sqrMagnitude > 0.01f)
                    towardRedEye = delta.normalized;
            }

            // Party members stand beside one another across the encounter axis.
            // Additional rows extend away from Red Eye, leaving the front pair
            // centered on the original single-player anchor. The calculator owns
            // the arithmetic; the roster is the players that have loaded.
            float columnSpacing = CalculateRedEyeFormationSpacing();
            CSteamID localSteamID =
                new CSteamID(state.StartAttempt.LocalActor.SteamId);

            if (!state.LayoutLogged && redEyeActor != null)
            {
                state.LayoutLogged = true;
                CoopMod.Logger.LogInfo(
                    $"[IntroFormation] Layout anchor={anchor}, RedEye={redEyeActor.transform.position}, " +
                    $"toward={towardRedEye}, spacing={columnSpacing:F1}");
            }

            PartyFormationSlot[] formationSlots = state.FormationSlots;
            if (formationSlots == null)
            {
                formationSlots =
                    new PartyFormationSlot[PartyFormationLayout.MaxPartySize];
                state.FormationSlots = formationSlots;
            }

            if (PartyFormationLayout.TryBuild(
                    PartyFormationKind.Encounter,
                    roster.Ids,
                    towardX,
                    towardY,
                    columnSpacing,
                    formationSlots,
                    out int placedCount,
                    out PartyFormationFault layoutFault))
            {
                state.LastLayoutAnchor = anchor;
                for (int i = 0; i < placedCount; i++)
                {
                    state.SlotPositions[formationSlots[i].SteamId] = anchor +
                        new Vector3(
                            formationSlots[i].OffsetX,
                            formationSlots[i].OffsetY,
                            0f);
                }

                // A player who is no longer in the line-up holds no place in it.
                RemoveRedEyeSlotsOutsideLineup(
                    state, formationSlots, placedCount);
            }
            else if (!state.LayoutRefusalLogged)
            {
                // Keep the slots placed so far and say why, once.
                state.LayoutRefusalLogged = true;
                CoopMod.Logger.LogWarning(
                    $"[IntroFormation] Layout refused ({layoutFault}); keeping the last placed slots");
            }

            if (!state.SlotPositions.TryGetValue(
                    localSteamID.m_SteamID,
                    out Vector3 localSlot))
            {
                return true;
            }

            PlaceRedEyePresentationPlayer(
                presentation,
                localSlot,
                null,
                redEyeActor,
                towardRedEye);

            Transform presentationHead = presentation.wgo?.bubble_pos_tf;
            Vector3 canonicalBubbleOffset = presentationHead != null
                ? presentationHead.position - presentation.transform.position
                : new Vector3(0f, 72f, 0f);

            for (int i = 0; i < roster.Count && i < 4; i++)
            {
                CSteamID steamID = roster[i];
                if (!state.SlotPositions.TryGetValue(
                        steamID.m_SteamID,
                        out Vector3 slotPosition))
                {
                    continue;
                }

                PlayerComponent representedPlayer;
                if (steamID == localSteamID)
                {
                    representedPlayer = presentation;
                }
                else
                {
                    representedPlayer = GetRemotePlayerComponent(steamID);
                    if (representedPlayer == null)
                        continue;

                    GhostDriver ghost = steamID == remotePlayerSteamID
                        ? ghostDriver
                        : secondaryRemotePeers.TryGetValue(
                            steamID.m_SteamID,
                            out SecondaryRemotePeer peer)
                            ? peer.Ghost
                            : null;
                    PlaceRedEyePresentationPlayer(
                        representedPlayer,
                        slotPosition,
                        ghost,
                        redEyeActor,
                        towardRedEye);
                }

                Transform dialogueAnchor = UpdateRedEyeDialogueAnchor(
                    state,
                    steamID,
                    slotPosition + canonicalBubbleOffset);
                RetargetPlayerNameTag(
                    state, steamID, representedPlayer, dialogueAnchor);
                if (steamID == localSteamID)
                    ApplyRedEyeIntroNameTagVisibility(
                        state, state.StartAttempt.LocalActor.SteamId);
                else
                    ApplyDialogueNameTagVisibility(steamID);
            }

            if (!IsRedEyeIntroFormationStateCurrent(state))
            {
                AbortStaleRedEyeIntroFormation(state);
                return false;
            }

            if (state.LocalBubbleAnchor != null)
            {
                state.LocalBubbleAnchor.position =
                    localSlot + canonicalBubbleOffset;
            }

            ApplyRedEyeFormationNameTagLayout(state, roster);

            return true;
        }

        // The line-up is read from the transport at most this often, not every
        // frame: asking who has loaded costs lobby and session queries per member.
        private const float RedEyeLineupRefreshSeconds = 0.25f;

        // The loaded roster for the line-up, refreshed every
        // RedEyeLineupRefreshSeconds and otherwise reused as it is, so a member
        // that loads, or leaves, is placed or dropped within that interval.
        // A new formation starts with no line-up and reads it on its first frame.
        private static RedEyeLineupRoster GetRedEyeLineup(
            RedEyeIntroFormationState state)
        {
            float now = Time.realtimeSinceStartup;
            if (state.Lineup != null && now < state.NextLineupRefreshAt)
                return state.Lineup;

            if (state.Lineup == null)
                state.Lineup = new RedEyeLineupRoster();
            List<CSteamID> loaded = GetDeterministicLobbyRoster();
            state.Lineup.Replace(loaded);
            state.NextLineupRefreshAt = now + RedEyeLineupRefreshSeconds;

            string signature = BuildRosterSignature(loaded);
            if (state.RosterSignature != signature)
            {
                state.RosterSignature = signature;
                CoopMod.Logger.LogInfo(
                    $"[IntroFormation] Roster slots: {signature}");
            }
            return state.Lineup;
        }

        // One line-up roster, kept between refreshes and reused. The members
        // are held as slots with no offset (the buffer type the layout already
        // fills), so the roster is one object that is replaced in place and
        // never a collection of Steam IDs that outlives a formation.
        private sealed class RedEyeLineupRoster
        {
            private readonly PartyFormationSlot[] members =
                new PartyFormationSlot[PartyFormationLayout.MaxPartySize];
            private readonly IdView ids;
            private int count;

            internal RedEyeLineupRoster()
            {
                ids = new IdView(this);
            }

            internal int Count
            {
                get { return count; }
            }

            // The members as the ordered ids the layout takes.
            internal IReadOnlyList<ulong> Ids
            {
                get { return ids; }
            }

            internal CSteamID this[int index]
            {
                get
                {
                    if (index < 0 || index >= count)
                        throw new ArgumentOutOfRangeException("index");
                    return new CSteamID(members[index].SteamId);
                }
            }

            internal void Replace(List<CSteamID> roster)
            {
                int next = roster == null
                    ? 0
                    : Math.Min(roster.Count, members.Length);
                for (int i = 0; i < members.Length; i++)
                {
                    members[i] = i < next
                        ? new PartyFormationSlot(
                            roster[i].m_SteamID, i, 0, 0f, 0f)
                        : default(PartyFormationSlot);
                }
                count = next;
            }

            private sealed class IdView : IReadOnlyList<ulong>
            {
                private readonly RedEyeLineupRoster owner;

                internal IdView(RedEyeLineupRoster owner)
                {
                    this.owner = owner;
                }

                public int Count
                {
                    get { return owner.count; }
                }

                public ulong this[int index]
                {
                    get
                    {
                        if (index < 0 || index >= owner.count)
                            throw new ArgumentOutOfRangeException("index");
                        return owner.members[index].SteamId;
                    }
                }

                public IEnumerator<ulong> GetEnumerator()
                {
                    for (int i = 0; i < owner.count; i++)
                        yield return owner.members[i].SteamId;
                }

                System.Collections.IEnumerator
                    System.Collections.IEnumerable.GetEnumerator()
                {
                    return GetEnumerator();
                }
            }
        }

        // Drops every placed slot whose player is not one of the first
        // <count> built slots, so a player who left, or who is not loaded,
        // neither keeps a place nor is moved to a stale one.
        private static void RemoveRedEyeSlotsOutsideLineup(
            RedEyeIntroFormationState state,
            PartyFormationSlot[] slots,
            int count)
        {
            List<ulong> outside = null;
            foreach (ulong placed in state.SlotPositions.Keys)
            {
                bool inLineup = false;
                for (int i = 0; i < count; i++)
                {
                    if (slots[i].SteamId == placed)
                    {
                        inLineup = true;
                        break;
                    }
                }

                if (inLineup)
                    continue;
                if (outside == null)
                    outside = new List<ulong>();
                outside.Add(placed);
            }

            if (outside == null)
                return;
            for (int i = 0; i < outside.Count; i++)
                state.SlotPositions.Remove(outside[i]);
        }

        private static Transform UpdateRedEyeDialogueAnchor(
            RedEyeIntroFormationState state,
            CSteamID steamID,
            Vector3 position)
        {
            if (state == null || steamID == CSteamID.Nil)
                return null;

            if (!state.DialogueAnchors.TryGetValue(
                    steamID.m_SteamID,
                    out Transform anchor) || anchor == null)
            {
                var anchorObject = new GameObject
                { name = $"IntroDialogueAnchor_{steamID.m_SteamID}" };
                anchor = anchorObject.transform;
                state.DialogueAnchors[steamID.m_SteamID] = anchor;
                CoopMod.Logger.LogInfo(
                    $"[IntroFormation] Created stable dialogue anchor for {steamID.m_SteamID}");
            }

            anchor.position = position;
            return anchor;
        }

        private void RetargetPlayerNameTag(
            RedEyeIntroFormationState state,
            CSteamID steamID,
            PlayerComponent player,
            Transform anchor)
        {
            if (state == null || steamID == CSteamID.Nil ||
                player == null || anchor == null)
                return;

            if (steamID.m_SteamID ==
                state.StartAttempt.LocalActor.SteamId)
            {
                PlayerNameTag localTag = state.LocalNameTag != null
                    ? state.LocalNameTag.GetComponent<PlayerNameTag>()
                    : null;
                if (localTag != null)
                    localTag.Target = anchor;
                return;
            }

            WorldGameObject playerWgo = player.wgo;
            if (playerWgo == null)
                return;

            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> records =
                remotePeerRecords?.SnapshotOrdered();
            SecondaryRemotePeer record = null;
            if (records != null)
            {
                for (int i = 0; i < records.Count; i++)
                {
                    SecondaryRemotePeer candidate = records[i].Record;
                    if (candidate != null &&
                        candidate.SteamID.m_SteamID == steamID.m_SteamID &&
                        ReferenceEquals(candidate.Player, player))
                    {
                        record = candidate;
                        break;
                    }
                }
            }

            if (record == null || record.Player == null ||
                record.NameTag == null)
                return;

            WorldGameObject recordWgo = record.Player.wgo;
            if (recordWgo == null ||
                !ReferenceEquals(recordWgo, playerWgo) ||
                !ReferenceEquals(recordWgo.gameObject, player.gameObject))
                return;

            PlayerNameTag tag = record.NameTag.GetComponent<PlayerNameTag>();
            if (tag == null)
                return;

            RedEyeRemoteNameTagLease lease = null;
            for (int i = 0; i < state.RemoteNameTagLeases.Count; i++)
            {
                RedEyeRemoteNameTagLease candidate =
                    state.RemoteNameTagLeases[i];
                if (ReferenceEquals(candidate.Record, record) &&
                    ReferenceEquals(candidate.Player, player) &&
                    ReferenceEquals(candidate.NameTagObject, record.NameTag) &&
                    ReferenceEquals(candidate.NameTag, tag))
                {
                    lease = candidate;
                    break;
                }
            }

            if (lease == null)
            {
                lease = new RedEyeRemoteNameTagLease
                {
                    SteamId = steamID.m_SteamID,
                    Record = record,
                    Player = player,
                    WorldObject = player.wgo,
                    NameTagObject = record.NameTag,
                    NameTag = tag,
                    PreviousTarget = tag.Target
                };
                state.RemoteNameTagLeases.Add(lease);
            }

            lease.DialogueAnchor = anchor;
            tag.Target = anchor;
        }

        private bool IsRedEyeRemoteNameTagLeaseHeld(
            RedEyeRemoteNameTagLease lease)
        {
            if (lease?.Record == null || remotePeerRecords == null ||
                lease.Player == null || lease.WorldObject == null ||
                lease.NameTagObject == null || lease.NameTag == null)
                return false;

            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> records =
                remotePeerRecords.SnapshotOrdered();
            for (int i = 0; i < records.Count; i++)
            {
                if (ReferenceEquals(records[i].Record, lease.Record))
                    return ReferenceEquals(lease.Record.Player, lease.Player) &&
                        ReferenceEquals(lease.Player.wgo, lease.WorldObject) &&
                        ReferenceEquals(lease.WorldObject.gameObject,
                            lease.Player.gameObject) &&
                        ReferenceEquals(lease.Record.NameTag,
                            lease.NameTagObject) &&
                        ReferenceEquals(lease.NameTagObject.GetComponent<PlayerNameTag>(),
                            lease.NameTag);
            }
            return false;
        }

        private void ApplyRedEyeFormationNameTagLayout(
            RedEyeIntroFormationState state,
            RedEyeLineupRoster roster)
        {
            if (state == null || roster == null)
                return;

            Vector3 worldCenter = Vector3.zero;
            int playerCount = 0;
            for (int i = 0; i < roster.Count && i < 4; i++)
            {
                if (!state.SlotPositions.TryGetValue(
                        roster[i].m_SteamID,
                        out Vector3 slotPosition))
                    continue;
                worldCenter += slotPosition;
                playerCount++;
            }

            if (playerCount == 0)
                return;

            worldCenter /= playerCount;
            Camera worldCamera = MainGame.me?.world_cam ?? Camera.main;
            Vector2 screenCenter = worldCamera != null
                ? (Vector2)worldCamera.WorldToScreenPoint(worldCenter)
                : Vector2.zero;

            for (int i = 0; i < roster.Count && i < 4; i++)
            {
                CSteamID steamID = roster[i];
                if (!state.SlotPositions.TryGetValue(
                        steamID.m_SteamID,
                        out Vector3 slotPosition))
                    continue;

                GameObject nameTag = null;
                if (state.StartAttempt?.LocalActor?.SteamId ==
                    steamID.m_SteamID)
                {
                    nameTag = state.LocalNameTag;
                }
                else
                {
                    for (int j = state.RemoteNameTagLeases.Count - 1;
                         j >= 0; j--)
                    {
                        RedEyeRemoteNameTagLease lease =
                            state.RemoteNameTagLeases[j];
                        if (lease.SteamId == steamID.m_SteamID &&
                            ReferenceEquals(lease.NameTag?.Target,
                                lease.DialogueAnchor) &&
                            IsRedEyeRemoteNameTagLeaseHeld(lease))
                        {
                            nameTag = lease.NameTagObject;
                            break;
                        }
                    }
                }

                ApplyRedEyeNameTagOffset(
                    nameTag,
                    worldCamera,
                    screenCenter,
                    slotPosition,
                    playerCount);
            }
        }

        private static void ApplyRedEyeNameTagOffset(
            GameObject nameTagObject,
            Camera worldCamera,
            Vector2 screenCenter,
            Vector3 slotPosition,
            int playerCount)
        {
            PlayerNameTag nameTag = nameTagObject != null
                ? nameTagObject.GetComponent<PlayerNameTag>()
                : null;
            if (nameTag == null)
                return;

            Vector2 direction = Vector2.zero;
            if (playerCount > 1 && worldCamera != null)
            {
                Vector2 slotScreen =
                    worldCamera.WorldToScreenPoint(slotPosition);
                direction = slotScreen - screenCenter;
            }
            Vector2 offset = playerCount > 1 &&
                Mathf.Abs(direction.x) > 0.01f
                    ? new Vector2(
                        Mathf.Sign(direction.x) * RedEyeFormationNameTagOffset,
                        0f)
                    : Vector2.zero;
            nameTag.SetFormationLayout(true, offset);
        }

        private bool ReleaseRedEyeIntroDialoguePresentation(
            RedEyeIntroFormationState state)
        {
            RedEyeIntroFormationStartAttempt attempt = state?.StartAttempt;
            OnlineCoopManager current = Instance;
            RedEyeIntroFormationState successor = current?.redEyeIntroFormation;
            bool hasSuccessor = current != null &&
                (!ReferenceEquals(current, this) ||
                 successor != null && !ReferenceEquals(successor, state));
            bool successorOwnsSource = hasSuccessor && successor != null &&
                (ReferenceEquals(successor.LocalSourcePlayer, attempt?.Source) ||
                 ReferenceEquals(successor.LocalBubbleAnchor,
                     state.LocalBubbleAnchor));

            if (!successorOwnsSource && state.LocalBubbleAnchor != null &&
                attempt != null && attempt.Game != null &&
                attempt.WorldRoot != null && attempt.Source != null &&
                attempt.SourceRoot != null &&
                attempt.SourceTransform != null &&
                attempt.SourceWgo != null &&
                ReferenceEquals(state.LocalSourcePlayer, attempt.Source) &&
                ReferenceEquals(MainGame.me, attempt.Game) &&
                ReferenceEquals(attempt.Game.save, attempt.Save) &&
                ReferenceEquals(attempt.Game.world_root, attempt.WorldRoot) &&
                ReferenceEquals(attempt.Source.wgo, attempt.SourceWgo) &&
                ReferenceEquals(attempt.Source.gameObject,
                    attempt.SourceRoot) &&
                ReferenceEquals(attempt.Source.transform,
                    attempt.SourceTransform) &&
                ReferenceEquals(attempt.SourceWgo.gameObject,
                    attempt.SourceRoot) &&
                ReferenceEquals(attempt.Source.transform.parent,
                    attempt.WorldRoot) &&
                ReferenceEquals(attempt.SourceWgo.bubble_pos_tf,
                    state.LocalBubbleAnchor))
            {
                state.LocalBubbleAnchor.localPosition =
                    state.OriginalBubbleAnchorLocalPosition;
            }

            for (int i = 0; i < state.RemoteNameTagLeases.Count; i++)
            {
                RedEyeRemoteNameTagLease lease =
                    state.RemoteNameTagLeases[i];
                if (ReferenceEquals(lease.DialogueAnchor, null) ||
                    !state.DialogueAnchors.TryGetValue(
                        lease.SteamId, out Transform ownedAnchor) ||
                    !ReferenceEquals(ownedAnchor, lease.DialogueAnchor) ||
                    lease.NameTag == null || lease.NameTagObject == null ||
                    !ReferenceEquals(lease.NameTag.Target,
                        lease.DialogueAnchor) ||
                    !ReferenceEquals(
                        lease.NameTagObject.GetComponent<PlayerNameTag>(),
                        lease.NameTag) ||
                    hasSuccessor && current != null &&
                        (IsRedEyeIntroNameTagAdoptedByManager(
                             current, lease.NameTagObject) ||
                         IsRedEyeIntroNameTagAdoptedByManager(
                             current, null, lease.DialogueAnchor, state)))
                    continue;

                lease.NameTag.Target = lease.PreviousTarget;
                lease.NameTag.SetFormationLayout(false, Vector2.zero);
            }

            foreach (Transform anchor in state.DialogueAnchors.Values)
            {
                if (anchor != null &&
                    !(hasSuccessor && current != null &&
                      IsRedEyeIntroNameTagAdoptedByManager(
                          current, null, anchor, state)))
                    UnityEngine.Object.Destroy(anchor.gameObject);
            }

            state.RemoteNameTagLeases.Clear();
            state.DialogueAnchors.Clear();
            return !successorOwnsSource;
        }

        public void EndRedEyeIntroFormation(string reason)
        {
            CancelRedEyeIntroFormationStart(
                redEyeIntroFormationStartAttempt);
            RedEyeIntroFormationState state = redEyeIntroFormation;
            if (state == null)
                return;
            redEyeIntroFormation = null;

            bool committedPostIntroSlots = state.PostIntroSlotsCommitted;
            if (!committedPostIntroSlots &&
                string.Equals(
                    reason,
                    "intro phase ended",
                    System.StringComparison.Ordinal))
            {
                committedPostIntroSlots = CommitRedEyePostIntroSlots(state);
            }

            if (committedPostIntroSlots)
                MaintainRedEyePostIntroHouseFormation(state);

            bool restoreSourceVisuals =
                ReleaseRedEyeIntroDialoguePresentation(state);
            if (restoreSourceVisuals)
            {
                for (int i = 0; i < state.HiddenRenderers.Count; i++)
                {
                    Renderer renderer = state.HiddenRenderers[i].Key;
                    if (renderer != null)
                        renderer.enabled = state.HiddenRenderers[i].Value;
                }
            }

            if (committedPostIntroSlots)
                ApplyRedEyePostIntroHouseFacing(state.LocalSourcePlayer);

            if (state.LocalNameTag != null)
                DestroyUnadoptedRedEyeIntroNameTag(state.LocalNameTag);
            if (state.LocalPresentationPlayer != null &&
                state.StartAttempt != null &&
                IsExactRedEyeProxyOwnedByAttempt(state.StartAttempt) &&
                !IsRedEyeIntroPresentationAdopted(state.StartAttempt))
            {
                ForgetRemoteOverheadProjection(
                    state.LocalPresentationPlayer);
                UnityEngine.Object.Destroy(state.LocalPresentationPlayer.gameObject);
            }

            if (!committedPostIntroSlots)
            {
                if (ghostDriver != null && hasReceivedRemotePlayerPosition)
                    ghostDriver.ForcePosition(targetRemotePosition);
                foreach (SecondaryRemotePeer peer in secondaryRemotePeers.Values)
                {
                    if (peer?.Ghost != null && peer.HasPosition)
                        peer.Ghost.ForcePosition(peer.TargetPosition);
                }
            }

            InvalidateRemoteFacingAfterFormation();
            // Direct action packets were cached without touching the formation.
            // Restore facing while the avatar is still idle: native LookAt can
            // be ignored once work/attack playback has resumed.
            UpdateRemotePlayerAnimation();
            if (remoteAnimIsToolActive)
                ApplyRemoteAnimationState();
            foreach (SecondaryRemotePeer peer in secondaryRemotePeers.Values)
            {
                UpdateSecondaryRemoteAnimation(peer);
                if (peer?.ToolAnimationActive == true)
                    ApplySecondaryAnimationState(peer);
            }

            CoopMod.Logger.LogInfo(
                $"[IntroFormation] Ended '{state.ScriptName}' ({reason})");
        }

    }
}
