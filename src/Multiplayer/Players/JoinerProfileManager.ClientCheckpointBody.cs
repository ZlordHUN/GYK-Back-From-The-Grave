using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Produces this member's own canonical character body for a host's multiplayer save round
        /// (Phase A slice NP4): a live capture of the admitted local character under its own mixed-stat
        /// custody, then the profile's canonical body capture at exactly the revision the host asked
        /// for. The host frames the body into the member's record; this method sends nothing, writes no
        /// file and changes nothing in the live character.
        /// <para>
        /// It refuses, with a stated reason, whenever any input is missing or changed during the
        /// capture: no admitted live character, no current custody, or <paramref name="stillCurrent"/>
        /// (the round and the session the ask was for) no longer true. A member that is refused uploads
        /// nothing; the host's deadline handles it.
        /// </para>
        /// </summary>
        internal bool TryProduceClientCheckpointBody(ulong expectedRevision, Func<bool> stillCurrent,
            out byte[] body, out string refusal)
        {
            body = null;
            refusal = "the local character could not be captured";
            if (!ReferenceEquals(Instance, this) || expectedRevision < 2UL || stillCurrent == null ||
                !stillCurrent())
            {
                refusal = "the round or the session changed before the capture";
                return false;
            }

            if (!SteamIdCharacterResolver.TryResolveLocal(out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure handleFailure) || handle == null || handle.SteamId == 0UL)
            {
                refusal = "the local character could not be resolved (" + handleFailure + ")";
                return false;
            }

            MainGame game = MainGame.me;
            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(handle,
                    out WorldGameObject player, out CharacterHandleFailure worldFailure) ||
                player == null || game == null || !ReferenceEquals(player, game.player) ||
                player.data == null)
            {
                refusal = "the local player is unavailable (" + worldFailure + ")";
                return false;
            }

            if (LivePersonalMutationAuthority.TryCreateForGameRes(player.data.GetParams(),
                    out LivePersonalMutationAuthority authority, out _) !=
                    LivePersonalMutationResolution.Authorized || authority == null ||
                !MixedCharacterLiveCustody.TryGetCurrent(authority,
                    out MixedCharacterLiveCustody custody, out _))
            {
                refusal = "the local mixed-stat custody is unavailable";
                return false;
            }

            bool Current() => stillCurrent() &&
                custody.IsStillCurrentPassive(allowWorldRootTransition: false);

            var profile = new JoinerProfile();
            if (!profile.CaptureFromLivePlayer(player, handle, custody.Campaign,
                    custody.OwnerResiduals, Current) || !Current())
            {
                refusal = "the local character could not be captured";
                return false;
            }
            // WP-6 stage 2 (iii-a): the live payer marker of this character rides in the body, so the next round holds
            // the credits and the marker together. Only the bound owner's marker is written.
            // An unbound store writes Empty and logs once per session. The body is never refused for it: a missed route
            // costs only the duplicate protection.
            PayerCreditMarker liveMarker = LocalPayerCreditMarkerStore.Local.SnapshotFor(handle.SteamId);
            if (liveMarker != null) profile.SetPayerCreditMarker(liveMarker);
            else if (LocalPayerCreditMarkerStore.Local.TakeUnboundCaptureError())
                CoopMod.Logger.LogError("[JoinerProfile] The local payer marker is not bound; this checkpoint writes an empty marker.");
            if (!profile.TryCaptureCheckpointCharacterBody(handle, expectedRevision, Current,
                    out CampaignCharacterProfileBodyCapture capture,
                    out CampaignCharacterRecordFailure bodyFailure) || capture == null || !Current())
            {
                refusal = "the character body was refused (" + bodyFailure + ")";
                return false;
            }

            byte[] bytes = capture.GetProfileBody();
            if (bytes == null || bytes.Length == 0)
            {
                refusal = "the character body was empty";
                return false;
            }
            body = bytes;
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Reads the personal-grant receipt ids an uploaded client body already
        /// carries. The body is the client's own native profile; framing it with
        /// empty passive sidecars at the revision the host is about to use lets the
        /// host decode the profile without accepting any client-authored ledger
        /// state. The names are matched against the campaign ledger's event
        /// occurrence keys by the caller; this method only reports which of the
        /// asked keys the body holds. It returns false on any decode failure so the
        /// caller keeps the parent's carried receipts.
        /// <para>
        /// A key is held when it is in the body's catalogue receipt list, or when it
        /// is exactly the shared Gerry shovel receipt and the body's character
        /// parameters hold it (see <see cref="JoinerProfile.HoldsPersonalGrantReceipt"/>).
        /// No other character parameter is ever read as a receipt.
        /// </para>
        /// </summary>
        internal static bool TryReadCheckpointBodyGrantReceipts(ulong memberSteamId,
            ulong characterRevision, byte[] body, IReadOnlyList<string> receiptIds,
            out IReadOnlyList<string> heldReceiptIds)
        {
            heldReceiptIds = null;
            if (memberSteamId == 0UL || characterRevision == 0UL || body == null ||
                body.Length <= 0 ||
                body.Length > CampaignCharacterRecordCodec.MaximumProfileBodyBytes ||
                receiptIds == null || receiptIds.Count == 0 ||
                receiptIds.Count > PersonalCharacterParameters.MaxParameters)
                return false;

            try
            {
                byte[] digest;
                using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(body);
                CampaignCharacterCapsuleGrantReceipts receipts =
                    CampaignCharacterCapsuleGrantReceipts.CreateEmpty(memberSteamId,
                        characterRevision);
                if (!CampaignCharacterArtifactProjectionSection.CreateEmpty(memberSteamId,
                        characterRevision, digest,
                        out CampaignCharacterArtifactProjectionSection artifacts, out _) ||
                    artifacts == null)
                    return false;
                if (!CampaignCharacterRecordCodec.TryEncodeCapsuleV2(memberSteamId,
                        characterRevision, CampaignCharacterRecordCodec.FormatOfProfileBody(body),
                        body, receipts, artifacts, out CampaignCharacterRecordFrame frame,
                        out _) || frame == null)
                    return false;
                if (!JoinerProfile.TryDeserializeCheckpointCharacter(frame.GetEncodedBytes(),
                        memberSteamId, () => true, out JoinerProfile profile, out _) ||
                    profile == null)
                    return false;

                var held = new List<string>();
                for (int i = 0; i < receiptIds.Count; i++)
                {
                    string id = receiptIds[i];
                    if (!string.IsNullOrEmpty(id) && profile.HoldsPersonalGrantReceipt(id))
                        held.Add(id);
                }
                heldReceiptIds = held;
                return true;
            }
            catch (Exception)
            {
                heldReceiptIds = null;
                return false;
            }
        }

        private sealed partial class JoinerProfile
        {
            /// <summary>
            /// True when this decoded profile holds the asked personal-grant
            /// receipt: a catalogue receipt id in the dedicated receipt list, or
            /// exactly the shared Gerry shovel receipt in the character parameters.
            /// </summary>
            internal bool HoldsPersonalGrantReceipt(string receiptId)
            {
                if (string.IsNullOrEmpty(receiptId)) return false;
                for (int i = 0; i < personalGrantReceipts.Count; i++)
                    if (string.Equals(personalGrantReceipts[i], receiptId,
                            StringComparison.Ordinal))
                        return true;
                return string.Equals(receiptId, SharedGerryShovelGrantPolicy.ReceiptId,
                           StringComparison.Ordinal) &&
                       HoldsSharedGerryShovelReceipt();
            }

            /// <summary>
            /// The shared Gerry shovel receipt is the one personal-grant receipt
            /// that is not a catalogue receipt id: the drop adapter writes it as an
            /// ordinary character-owned parameter, so a profile carries it in the
            /// parameter lane and never in the receipt list. It is held on the same
            /// terms the native adapter and the ledger leaf read it (a value of at
            /// least one half). Only that exact key is read: no prefix, no neighbour
            /// and no other parameter can stand in for a receipt, and a key that is
            /// missing, repeated or not a finite number is not held.
            /// </summary>
            private bool HoldsSharedGerryShovelReceipt()
            {
                bool found = false;
                bool held = false;
                for (int i = 0; i < characterParameters.Count; i++)
                {
                    PersonalCharacterParameter parameter = characterParameters[i];
                    if (!string.Equals(parameter.Key, SharedGerryShovelGrantPolicy.ReceiptId,
                            StringComparison.Ordinal))
                        continue;
                    if (found) return false;
                    found = true;
                    float value = parameter.Value;
                    held = !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0.5f;
                }
                return held;
            }
        }
    }
}
