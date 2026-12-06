using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The product-side identity source of the producer ledger: the live
    /// application session, the character registry and the campaign enrollment.
    /// A test project that does not link this file has no live source, so the
    /// ledger calls it only where the product built it in.
    /// <para>
    /// It runs inside <see cref="Begin"/>'s guard, so an exception here costs the
    /// attribution only. It reads callback-capable Steam and storage state, which
    /// is why the ledger spends an authority budget before asking and refuses a
    /// reentrant request raised from inside these reads.
    /// </para>
    /// </summary>
    internal static partial class NativeProducerAttribution
    {
        static NativeProducerAttribution()
        {
            // The core ledger has no game-type dependency so the portable seam
            // suites can link it alone. The product build supplies the real
            // destination classification and the pure digest/worker capture.
            InventoryDestinationSource = DescribeLiveInventoryDestination;
            InventoryOutputSource = CaptureLiveInventoryOutput;
            WorkerCustodyResolver = ResolveLiveWorkerCustody;
            WorkerCustodyEvidenceResolver = ResolveLiveInventoryWorkerCustody;
        }

        private static NativeProducerOutput? CaptureLiveInventoryOutput(
            Item item, NativeProducerDestination destination)
            => NativeProducerInventoryOutputPolicy.TryCreate(
                item, in destination, out NativeProducerOutput output)
                ? output
                : (NativeProducerOutput?)null;

        private static NativeProducerDestination DescribeLiveInventoryDestination(
            object destination)
        {
            if (destination is WorldGameObject wgo)
            {
                return NativeProducerInventoryOutputPolicy.DescribeWorldObject(
                    wgo.is_player,
                    ReferenceEquals(wgo, MainGame.me?.player),
                    wgo.obj_id, wgo.unique_id);
            }
            if (destination is Item owner)
            {
                WorldGameObject ownerWgo = FindWorldObjectByData(owner);
                if (ownerWgo != null)
                {
                    return NativeProducerInventoryOutputPolicy.DescribeWorldObject(
                        ownerWgo.is_player,
                        ReferenceEquals(ownerWgo, MainGame.me?.player),
                        ownerWgo.obj_id, ownerWgo.unique_id);
                }
                return NativeProducerInventoryOutputPolicy.DescribeItemInventory(
                    owner.id);
            }
            return default(NativeProducerDestination);
        }

        /// <summary>
        /// Resolves the observed item's worker references against the exact
        /// operation authority and the live campaign worker registry. A missing
        /// authority, stale head or refused registry is reported as such, never
        /// as resolved custody.
        /// </summary>
        private static NativeProducerWorkerCustodyStatus ResolveLiveWorkerCustody(
            object authorityObject, Item item)
        {
            if (!(authorityObject is ItemProducerOperationAuthority authority))
                return NativeProducerWorkerCustodyStatus.NoAuthority;
            if (!NativeItemStateBoundary.TryClaim(item, out ItemProducerClaim claim, out _))
                return NativeProducerWorkerCustodyStatus.RegistryRefused;
            if (!claim.ClaimsWorkerCustody)
                return NativeProducerWorkerCustodyStatus.NoClaim;
            if (!WorkerSync.TryResolveLiveWorkerCustodyClaims(
                    authority.CampaignHead.CampaignId, claim.WorkerIds,
                    authority.CampaignHead, authority.ReadCurrentHead,
                    () => authority.IsCurrent(out _),
                    () => NativeItemStateBoundary.TryClaim(item,
                            out ItemProducerClaim current, out _)
                        ? current.WorkerIds
                        : null,
                    out WorkerSync.CampaignWorkerRegistryEvidence registryEvidence,
                    out string refusal))
                return refusal.IndexOf("authority", StringComparison.Ordinal) >= 0 ||
                    refusal.IndexOf("campaign head", StringComparison.Ordinal) >= 0
                    ? NativeProducerWorkerCustodyStatus.HeadStale
                    : NativeProducerWorkerCustodyStatus.RegistryRefused;
            if (!authority.IsPassiveCurrent(out _) ||
                !registryEvidence.IsCurrentFor(authority.CampaignHead.CampaignId,
                    claim.WorkerIds))
                return NativeProducerWorkerCustodyStatus.RegistryRefused;
            return NativeProducerWorkerCustodyStatus.Resolved;
        }

        private static NativeProducerWorkerCustodyEvidence ResolveLiveInventoryWorkerCustody(
            NativeProducerScope scope, object authorityObject, Item item,
            NativeProducerOperation operation, NativeProducerOutput output)
        {
            if (!(authorityObject is ItemProducerOperationAuthority authority) ||
                scope == null || operation == null || item == null)
                return new NativeProducerWorkerCustodyEvidence(
                    NativeProducerWorkerCustodyStatus.NoAuthority, scope, operation,
                    authorityObject, item, output, null, null);

            if (output.ContentDigest == null ||
                !NativeItemStateBoundary.TryClaim(item,
                    out ItemProducerClaim claim, out _) ||
                !SameWorkerIds(claim.WorkerIds, output.WorkerIds))
                return new NativeProducerWorkerCustodyEvidence(
                    NativeProducerWorkerCustodyStatus.RegistryRefused, scope,
                    operation, authority, item, output, null, null);
            if (!claim.ClaimsWorkerCustody)
                return new NativeProducerWorkerCustodyEvidence(
                    NativeProducerWorkerCustodyStatus.NoClaim, scope, operation,
                    authority, item, output, null, null);

            if (!WorkerSync.TryResolveLiveWorkerCustodyClaims(
                    authority.CampaignHead.CampaignId, claim.WorkerIds,
                    authority.CampaignHead, authority.ReadCurrentHead,
                    () => authority.IsCurrent(out _),
                    () => NativeItemStateBoundary.TryClaim(item,
                            out ItemProducerClaim current, out _)
                        ? current.WorkerIds
                        : null,
                    out WorkerSync.CampaignWorkerRegistryEvidence registryEvidence,
                    out string refusal))
            {
                NativeProducerWorkerCustodyStatus status =
                    refusal.IndexOf("authority", StringComparison.Ordinal) >= 0 ||
                    refusal.IndexOf("campaign head", StringComparison.Ordinal) >= 0
                        ? NativeProducerWorkerCustodyStatus.HeadStale
                        : NativeProducerWorkerCustodyStatus.RegistryRefused;
                return new NativeProducerWorkerCustodyEvidence(status, scope,
                    operation, authority, item, output, null, null);
            }

            NativeProducerDestination expectedDestination = output.Destination;
            long[] admittedWorkerIds = claim.WorkerIds == null
                ? new long[0]
                : (long[])claim.WorkerIds.Clone();
            return new NativeProducerWorkerCustodyEvidence(
                NativeProducerWorkerCustodyStatus.Resolved, scope, operation,
                authority, item, output,
                () => authority.IsCurrent(out _),
                () => authority.IsPassiveCurrent(out _) &&
                    registryEvidence.IsCurrentFor(authority.CampaignHead.CampaignId,
                        admittedWorkerIds) &&
                    NativeProducerInventoryOutputPolicy.TryCreate(item,
                        in expectedDestination, out NativeProducerOutput current) &&
                    output.HasSameObservation(current));
        }

        private static bool SameWorkerIds(long[] left, long[] right)
        {
            left = left ?? new long[0];
            right = right ?? new long[0];
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }

        /// <summary>
        /// Maps a native inventory data Item to a candidate outer world-object
        /// owner for direct data.AddItem paths that do not pass through a WGO
        /// method. This is a bounded live-world lookup used only while a producer
        /// operation is open; a missing owner is described as ItemInventory. The
        /// lookup does not identify the resulting copied or merged item.
        /// </summary>
        private static WorldGameObject FindWorldObjectByData(Item data)
        {
            if (data == null) return null;
            WorldGameObject player = MainGame.me?.player;
            if (player != null && ReferenceEquals(player.data, data)) return player;
            List<WorldGameObject> objects = WorldMap.objs;
            if (objects == null) return null;
            for (int i = 0; i < objects.Count; i++)
            {
                WorldGameObject wgo = objects[i];
                if (wgo != null && ReferenceEquals(wgo.data, data)) return wgo;
            }
            return null;
        }

        static partial void ResolveLiveIdentity(NativeProducerRequest request,
            NativeProducerIdentity identity)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || transport == null ||
                !SteamManager.Initialized)
            {
                identity.AuthorityStatus = "no_online_session";
                return;
            }
            if (!transport.TryCaptureStateReceiverSessionBinding(
                    out ActorOperationSessionBinding session) ||
                session == null || session.LocalActorSteamId == 0UL || session.Epoch == 0UL)
            {
                identity.AuthorityStatus = "no_session";
                return;
            }
            NativeProducerAuthorityBinder.ApplySession(identity, session);
            if (!request.BuildAuthority) return;

            if (!SteamIdCharacterResolver.TryResolve(session.LocalActorSteamId,
                    out SteamIdCharacterHandle handle, out CharacterHandleFailure _) ||
                handle == null ||
                !SteamIdCharacterResolver.TryCapture(handle,
                    out CharacterHandleContinuation continuation,
                    out CharacterHandleFailure _) ||
                continuation == null)
            {
                identity.AuthorityStatus = "character_not_admitted";
                return;
            }

            CampaignOperationBindingStatus campaign =
                ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(
                    transport, session, out CampaignOperationBinding binding);
            if (campaign != CampaignOperationBindingStatus.Bound || binding == null)
            {
                identity.AuthorityStatus = campaign == CampaignOperationBindingStatus.NoTypedCampaign
                    ? "no_typed_campaign"
                    : "campaign_head_unreadable";
                return;
            }

            ulong lobbyId = session.LobbyId;
            var inputs = new NativeProducerAuthorityInputs
            {
                Session = session,
                Continuation = continuation,
                AcknowledgedHead = binding.AdmittedHead,
                CurrentLobbyOwnerSteamId = () =>
                    SteamMatchmaking.GetLobbyOwner(new CSteamID(lobbyId)).m_SteamID,
                CurrentCampaignHead = binding.ReadCurrentHead,
                CurrentCampaignBinding = binding.IsPassiveCurrent
            };
            NativeProducerAuthorityBinder.ApplyAuthority(request, identity, inputs);
        }

        static partial void WriteLiveLog(bool warning, string message)
        {
            if (warning) CoopMod.Logger.LogWarning(message);
            else CoopMod.Logger.LogInfo(message);
        }
    }
}
