using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The live readings one operation's producer authority is built from: the
    /// application session, the acting account's character admission, the campaign
    /// head acknowledged when the operation began, and the two readers the
    /// authority uses to recheck the lobby owner and the head. The binder only
    /// combines them; where they come from is the caller's business.
    /// </summary>
    internal sealed class NativeProducerAuthorityInputs
    {
        internal ActorOperationSessionBinding Session { get; set; }
        internal CharacterHandleContinuation Continuation { get; set; }
        internal CampaignRevisionReference AcknowledgedHead { get; set; }
        internal Func<ulong> CurrentLobbyOwnerSteamId { get; set; }
        internal Func<CampaignRevisionReference> CurrentCampaignHead { get; set; }
        internal Func<bool> CurrentCampaignBinding { get; set; }
    }

    /// <summary>
    /// Builds the <see cref="ItemProducerOperationAuthority"/> of one attributed
    /// native operation from the registry site that classifies it and the live
    /// readings above. The producer evidence names the operation's registry site
    /// and the lane's producer kind; it is character-scoped to the acting account
    /// for the local player's own operation (and then targets that account's
    /// character record) and campaign-wide for work the machine runs for the
    /// campaign (and then targets campaign world state, which only a host may do).
    /// <para>
    /// The result is attribution, not custody: the authority decides whether this
    /// evidence may be applied to this target while the session stays current, it
    /// does not prove the site ran, and nothing here consults a worker registry
    /// (worker custody belongs to later items). A refusal returns a closed token
    /// and never throws.
    /// </para>
    /// </summary>
    internal static class NativeProducerAuthorityBinder
    {
        /// <summary>The producer kind of the custody vocabulary each operation class maps to.</summary>
        internal static ItemProducerKind ProducerKindOf(NativeProducerKind kind)
        {
            switch (kind)
            {
                case NativeProducerKind.CraftOutput: return ItemProducerKind.CraftRecipe;
                case NativeProducerKind.AutopsyOutput: return ItemProducerKind.Autopsy;
                case NativeProducerKind.CraftCancel: return ItemProducerKind.ContainerTransfer;
                case NativeProducerKind.ItemUse: return ItemProducerKind.DropTable;
                case NativeProducerKind.WorldDrop: return ItemProducerKind.WorldDrop;
                default: return ItemProducerKind.Unknown;
            }
        }

        /// <summary>
        /// Copies the acting account, session epoch, lobby and role of one bound
        /// application session into an operation identity. The identity source calls
        /// it before any authority reading, so an operation whose authority cannot be
        /// built is still attributed to the right player and session.
        /// </summary>
        internal static void ApplySession(NativeProducerIdentity identity,
            ActorOperationSessionBinding session)
        {
            identity.ActorSteamId = session.LocalActorSteamId;
            identity.SessionEpoch = session.Epoch;
            identity.LobbyId = session.LobbyId;
            identity.ActorIsHost = session.Role == ActorOperationSessionRole.Host;
        }

        /// <summary>
        /// Builds the operation's authority from the live readings and records the
        /// result, the authority or the closed reason there is none, on the identity.
        /// </summary>
        internal static void ApplyAuthority(NativeProducerRequest request,
            NativeProducerIdentity identity, NativeProducerAuthorityInputs inputs)
        {
            if (TryBind(request.Kind, request.PlayerInitiated, inputs,
                    out ItemProducerOperationAuthority authority, out string status))
            {
                identity.Authority = authority;
                identity.AuthorityStatus = NativeProducerAttribution.StatusConstructed;
            }
            else
            {
                identity.AuthorityStatus = status;
            }
        }

        internal static bool TryBind(NativeProducerKind kind, bool playerInitiated,
            NativeProducerAuthorityInputs inputs,
            out ItemProducerOperationAuthority authority, out string status)
        {
            authority = null;
            try
            {
                return TryBindCore(kind, playerInitiated, inputs, out authority, out status);
            }
            catch (Exception)
            {
                authority = null;
                status = "authority_exception";
                return false;
            }
        }

        private static bool TryBindCore(NativeProducerKind kind, bool playerInitiated,
            NativeProducerAuthorityInputs inputs,
            out ItemProducerOperationAuthority authority, out string status)
        {
            authority = null;
            string site = NativeProducerSites.SiteOf(kind);
            if (site.Length == 0)
            {
                status = "unknown_operation";
                return false;
            }
            if (inputs == null || inputs.Session == null || inputs.AcknowledgedHead == null)
            {
                status = "missing_inputs";
                return false;
            }

            Guid campaignId = inputs.AcknowledgedHead.CampaignId;
            ulong actor = inputs.Session.LocalActorSteamId;
            ulong character = playerInitiated ? actor : 0UL;

            if (!ItemProducerEvidence.TryCreate(ProducerKindOf(kind), site, campaignId,
                    character, out ItemProducerEvidence evidence,
                    out ItemProducerFailure evidenceFailure))
            {
                status = "evidence_" + ItemProducerCustodyPolicy.Describe(evidenceFailure);
                return false;
            }
            ItemOwnershipContext context = playerInitiated
                ? ItemOwnershipContext.SteamIdCharacterState
                : ItemOwnershipContext.CampaignWorldState;
            if (!ItemInstallTarget.TryCreate(context, campaignId, character,
                    out ItemInstallTarget target, out ItemProducerFailure targetFailure))
            {
                status = "target_" + ItemProducerCustodyPolicy.Describe(targetFailure);
                return false;
            }
            if (!ItemProducerOperationAuthority.TryCreate(evidence, in target,
                    inputs.Session, inputs.Continuation, inputs.AcknowledgedHead,
                    inputs.CurrentLobbyOwnerSteamId, inputs.CurrentCampaignHead,
                    inputs.CurrentCampaignBinding,
                    out ItemProducerOperationAuthority built,
                    out ItemProducerOperationFailure failure))
            {
                status = ItemProducerOperationAuthority.Describe(failure);
                return false;
            }
            authority = built;
            status = NativeProducerAttribution.StatusConstructed;
            return true;
        }
    }
}
