using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Produces the local host's own fresh checkpoint record at the revision a host
        /// checkpoint asks for. It composes only what the profile already has for a
        /// checkpoint character: a live capture of the admitted host, the profile's
        /// canonical body capture, and its exact-parent serializer with its own admission
        /// round trip. What the host already received survives the revision: the grant
        /// receipts are carried from the record the parent holds for the host (and, when the session
        /// tracks the host's grant transaction on this head, extended with exactly this revision's
        /// deliveries, captured as one pair with the body), so a later load cannot deliver a grant twice.
        /// <para>
        /// It refuses, with a stated reason, whenever any input is missing: no parent
        /// record to carry from, no admitted live character, no current mixed-stat
        /// custody, or a parent record whose artifact projections a live capture does
        /// not re-derive. It never writes a file and never changes the live character.
        /// </para>
        /// </summary>
        internal bool TryProduceHostCheckpointRecord(HostCheckpointMemberQuery query,
            out byte[] encodedRecord, out string refusal)
        {
            encodedRecord = null;
            refusal = "the host's live character could not be captured";
            if (!ReferenceEquals(Instance, this) || query == null || query.Context == null ||
                query.ExpectedRevision < 2UL)
            {
                refusal = "the host record request is not for an existing record";
                return false;
            }

            byte[] parentCapsule = query.CopyParentRecord();
            if (parentCapsule == null)
            {
                refusal = "the host's record in the campaign could not be read";
                return false;
            }

            Func<bool> admitted = query.Context.IsCurrent;
            if (admitted == null || !admitted())
            {
                refusal = "the session changed before the host's record was captured";
                return false;
            }

            if (!SteamIdCharacterResolver.TryResolveLocal(out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure handleFailure) || handle == null ||
                handle.SteamId != query.ActorSteamId)
            {
                refusal = "the host character could not be resolved (" + handleFailure + ")";
                return false;
            }

            MainGame game = MainGame.me;
            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(handle,
                    out WorldGameObject player, out CharacterHandleFailure worldFailure) ||
                player == null || game == null || !ReferenceEquals(player, game.player) ||
                player.data == null)
            {
                refusal = "the host's live player is unavailable (" + worldFailure + ")";
                return false;
            }

            if (LivePersonalMutationAuthority.TryCreateForGameRes(player.data.GetParams(),
                    out LivePersonalMutationAuthority authority, out _) !=
                    LivePersonalMutationResolution.Authorized || authority == null ||
                !MixedCharacterLiveCustody.TryGetCurrent(authority,
                    out MixedCharacterLiveCustody custody, out _))
            {
                refusal = "the host's mixed-stat custody is unavailable";
                return false;
            }

            bool Current() => admitted() &&
                custody.IsStillCurrentPassive(allowWorldRootTransition: false);

            // The host's body and its receipts are taken as one pair when the session tracks the host's
            // grant transaction on this head (the body is read inside it, after every delivery whose
            // receipt it carries); otherwise the host's body is captured as before and the receipts the
            // parent held are carried. A delivery whose native outcome is unresolved is left out of the
            // receipts, so its event stays owed: a later duplicate, never a lost item.
            var profile = new JoinerProfile();
            CampaignCharacterProfileBodyCapture body = null;
            string CaptureLive()
            {
                if (!profile.CaptureFromLivePlayer(player, handle, custody.Campaign,
                        custody.OwnerResiduals, Current) || !Current())
                    return "the host's live character could not be captured";
                if (!profile.TryCaptureCheckpointCharacterBody(handle, query.ExpectedRevision, Current,
                        out body, out CampaignCharacterRecordFailure bodyFailure) || body == null)
                    return "the host's character body was refused (" + bodyFailure + ")";
                return null;
            }

            if (!HostCheckpointMemberParts.TryBuild(StoryGrantLedger.TryCaptureRecordParts,
                    query.Context.ParentHead, handle.SteamId, query.ExpectedRevision, parentCapsule,
                    Current, CaptureLive, () => body.GetProfileBody(), () => body.GetProfileBodyDigest(),
                    out CampaignCharacterCapsuleGrantReceipts receipts,
                    out CampaignCharacterArtifactProjectionSection artifacts, out string partsRefusal))
            {
                refusal = partsRefusal;
                return false;
            }
            if (!profile.TrySerializeCheckpointCharacterAdvancingExactParent(
                    handle, body, Current, parentCapsule, receipts, artifacts,
                    out byte[] capsule, out CampaignCharacterRecordFailure encodeFailure) ||
                capsule == null || capsule.Length == 0 || !Current())
            {
                refusal = "the host's record was not framed (" + encodeFailure + ")";
                return false;
            }

            encodedRecord = capsule;
            refusal = string.Empty;
            return true;
        }
    }
}
