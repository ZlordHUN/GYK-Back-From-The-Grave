using System;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The untyped glue of the host's craft custody (Phase A WP-6 stage 1). It reads the running game (the host
    /// session, the save slot and the admitted head) and encodes item documents. All decisions are in
    /// <see cref="CraftPayerCustodyBinder"/> and <see cref="CraftSync"/>, which the portable suites compile.
    /// </summary>
    internal static class CraftPayerCustodyRuntime
    {
        internal static void Install()
        {
            CraftPayerCustodyBinder.Log = message => CoopMod.Logger.LogInfo("[CraftCustody] " + message);
            CraftPayerCustodyBinder.SetSource(new HostSource());
            CampaignRecordsRuntime.Install();
            CraftSync.InstallPayerDocumentCodec(WriteDocument, ReadDocument);
            CraftSync.InstallPayerClaimDecoder(DecodeClaimDocument);
        }

        private sealed class HostSource : ICraftPayerCustodyIdleHostSource
        {
            private sealed class VerifiedReceiptBinding
            {
                internal SteamP2PManager Transport;
                internal ActorOperationSessionBinding Session;
                internal ulong WorldGeneration;
                internal MainGame Game;
                internal object Save;
                internal SaveSlotData Slot;
                internal CheckpointNativeMaterializationReadReceipt Receipt;
                internal CraftPayerCustodyBinding Binding;
            }

            private VerifiedReceiptBinding verifiedReceiptBinding;

            public bool TryReadBinding(out CraftPayerCustodyBinding binding)
            {
                binding = null;
                if (!TryCurrent(out SteamP2PManager transport, out MainGame game,
                        out ActorOperationSessionBinding session, out ulong worldGeneration, out object save,
                        out CheckpointNativeMaterializationReadReceipt receipt))
                {
                    verifiedReceiptBinding = null;
                    return false;
                }
                binding = new CraftPayerCustodyBinding(
                    new GameIdentity(game, transport, session, worldGeneration), receipt.CampaignId);
                verifiedReceiptBinding = new VerifiedReceiptBinding
                {
                    Transport = transport,
                    Session = session,
                    WorldGeneration = worldGeneration,
                    Game = game,
                    Save = save,
                    Slot = game.save_slot,
                    Receipt = receipt,
                    Binding = binding
                };
                return true;
            }

            public bool IsCurrentBindingWithoutStorageRead(CraftPayerCustodyBinding binding)
            {
                VerifiedReceiptBinding verified = verifiedReceiptBinding;
                if (verified == null || binding == null || binding.CampaignId != verified.Binding.CampaignId ||
                    !(binding.GameKey is GameIdentity key) || !key.Equals(verified.Binding.GameKey))
                {
                    verifiedReceiptBinding = null;
                    return false;
                }
                try
                {
                    SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                    ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
                    MainGame game = MainGame.me;
                    SaveSlotData slot = game?.save_slot;
                    if (!MainGame.game_started || !ReferenceEquals(transport, verified.Transport) ||
                        !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                        !ReferenceEquals(session, verified.Session) || session == null ||
                        session.Role != ActorOperationSessionRole.Host || session.LocalActorSteamId == 0UL ||
                        session.LocalActorSteamId != session.HostSteamId || session.LobbyId == 0UL ||
                        session.Epoch == 0UL || transport.ActiveWorldGenerationId == 0UL ||
                        transport.ActiveWorldGenerationId != verified.WorldGeneration ||
                        !ReferenceEquals(game, verified.Game) || game == null ||
                        !ReferenceEquals(game.save, verified.Save) || !ReferenceEquals(slot, verified.Slot) ||
                        slot == null || verified.Receipt.CampaignId != binding.CampaignId ||
                        verified.Receipt.Record == null ||
                        !key.IsCurrent(game, game.save, slot, transport, session,
                            transport.ActiveWorldGenerationId) ||
                        !CheckpointNativeMaterializationPatches.IsSameDiscoveredReceiptForSlot(
                            slot, verified.Receipt))
                    {
                        verifiedReceiptBinding = null;
                        return false;
                    }
                    return ReferenceEquals(verifiedReceiptBinding, verified);
                }
                catch (Exception)
                {
                    verifiedReceiptBinding = null;
                    return false;
                }
            }

            public bool TryReadHead(Guid campaignId, out CraftPayerCustodyLedger ledger, out string failure)
            {
                ledger = null;
                failure = "no admitted head";
                if (!TryCurrent(out SteamP2PManager transport, out MainGame game, out _, out _, out _,
                        out CheckpointNativeMaterializationReadReceipt receipt) ||
                    receipt.CampaignId != campaignId) return false;
                ActorOperationSessionBinding session = transport.WorldEntryAdmissionSession;
                if (ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session,
                        out CampaignOperationBinding binding) != CampaignOperationBindingStatus.Bound ||
                    binding?.AdmittedHead == null || binding.AdmittedHead.CampaignId != campaignId) return false;
                string root = CheckpointReplicaInstallStore.StoreRootPath(receipt.CatalogRoot, receipt.StoreId);
                if (!CampaignGrantAppendStore.TryReadTip(root, binding.AdmittedHead, out CampaignGrantTip tip,
                        out CampaignGrantAppendFailure reason) || tip?.Obligations == null ||
                    tip.Obligations.CampaignId != campaignId || tip.Obligations.CraftCustody == null)
                {
                    failure = reason.ToString();
                    return false;
                }
                ledger = tip.Obligations.CraftCustody;
                return true;
            }

            // The host's session of a campaign game: the transport, the game and the receipt of its save slot.
            private bool TryCurrent(out SteamP2PManager transport, out MainGame game,
                out ActorOperationSessionBinding session, out ulong worldGeneration, out object save,
                out CheckpointNativeMaterializationReadReceipt receipt)
            {
                if (!TryCurrentCore(out transport, out game, out session, out worldGeneration, out save,
                        out receipt))
                {
                    verifiedReceiptBinding = null;
                    return false;
                }
                return true;
            }

            private static bool TryCurrentCore(out SteamP2PManager transport, out MainGame game,
                out ActorOperationSessionBinding session, out ulong worldGeneration, out object save,
                out CheckpointNativeMaterializationReadReceipt receipt)
            {
                transport = SteamP2PManager.ExistingInstance;
                game = MainGame.me;
                session = transport?.WorldEntryAdmissionSession;
                worldGeneration = transport?.ActiveWorldGenerationId ?? 0UL;
                save = game?.save;
                receipt = null;
                if (session == null || session.Role != ActorOperationSessionRole.Host || session.LocalActorSteamId == 0UL ||
                    session.LocalActorSteamId != session.HostSteamId || session.LobbyId == 0UL || session.Epoch == 0UL ||
                    SteamUser.GetSteamID().m_SteamID != session.LocalActorSteamId ||
                    !ReferenceEquals(transport, SteamP2PManager.Instance) || worldGeneration == 0UL ||
                    !transport.IsCurrentWorldEntryAdmissionSession(session) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session) || game == null ||
                    game.save_slot == null) return false;
                if (CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(game.save_slot,
                        PlatformSpecific.GetSaveFolder(), out receipt) && receipt != null && receipt.Record != null)
                    return true;
                return false;
            }
        }

        // The game object identity of one binding: the same game, save and slot.
        private sealed class GameIdentity
        {
            private readonly object game, save, slot;
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding session;
            private readonly ulong worldGeneration;

            internal GameIdentity(MainGame game, SteamP2PManager transport,
                ActorOperationSessionBinding session, ulong worldGeneration)
            {
                this.game = game;
                save = game.save;
                slot = game.save_slot;
                this.transport = transport;
                this.session = session;
                this.worldGeneration = worldGeneration;
            }

            internal bool IsCurrent(MainGame currentGame, object currentSave, SaveSlotData currentSlot,
                SteamP2PManager currentTransport, ActorOperationSessionBinding currentSession,
                ulong currentWorldGeneration) =>
                ReferenceEquals(currentGame, game) && ReferenceEquals(currentSave, save) &&
                ReferenceEquals(currentSlot, slot) && ReferenceEquals(currentTransport, transport) &&
                ReferenceEquals(currentSession, session) && currentWorldGeneration == worldGeneration;

            public override bool Equals(object other) =>
                other is GameIdentity id && ReferenceEquals(id.game, game) && ReferenceEquals(id.save, save) &&
                ReferenceEquals(id.slot, slot) && ReferenceEquals(id.transport, transport) &&
                ReferenceEquals(id.session, session) && id.worldGeneration == worldGeneration;

            public override int GetHashCode() => 0;
        }

        // The item JSON of the item codec, bounded and strict; a null answer records nothing.
        private static byte[] WriteDocument(Item item)
        {
            return WriteDocument(item, CraftEventCodec.MaxClaimDocumentBytes, () => true);
        }

        // Confirmed-copy census documents are internal comparison data, not claim or refund wire documents. Keep the
        // profile item's own bound here; BuildClaimShape, CraftEventCodec, and the custody record retain their tighter
        // per-document limits when bytes are actually sent or persisted.
        private static byte[] WriteConfirmedNodeDocument(Item item, Func<bool> isCurrent)
        {
            return WriteDocument(item, BoundedNestedSecondaryItemJson.MaxProfileEncodedItemBytes,
                isCurrent);
        }

        private static byte[] WriteDocument(Item item, int maximumBytes,
            Func<bool> isCurrent)
        {
            if (item == null || !BoundedNestedSecondaryItemJson.TrySerialize(item,
                    ItemOwnershipContext.SteamIdCharacterState, isCurrent,
                    out string json, out string error) || string.IsNullOrEmpty(json))
                return null;
            try
            {
                byte[] bytes = new UTF8Encoding(false, true).GetBytes(json);
                return bytes.Length > 0 && bytes.Length <= maximumBytes
                    ? bytes : null;
            }
            catch (EncoderFallbackException) { return null; }
        }

        // WP-6 stage 2 (ii): decodes one start-claim document for the host's judgement. The bytes must be strict UTF-8
        // item JSON that validates as one tree; the canonical bytes are the item's own re-serialization.
        internal static CraftPayerDocument DecodeClaimDocument(byte[] bytes,
            Func<bool> isStillCurrent)
        {
            if (isStillCurrent == null || !isStillCurrent() ||
                bytes == null || bytes.Length == 0 ||
                bytes.Length > CraftEventCodec.MaxClaimDocumentBytes) return null;
            string json;
            try { json = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { return null; }
            int nodes = 0;
            int tokens = 0;
            int encodedBytes = 0;
            if (!BoundedNestedSecondaryItemJson.TryDeserializeWithBudget(json, false,
                    ItemOwnershipContext.SteamIdCharacterState, ref nodes, ref tokens,
                    ref encodedBytes, isStillCurrent, out Item item, out _, out _) ||
                item == null || !isStillCurrent()) return null;
            byte[] canonical = WriteDocument(item,
                CraftEventCodec.MaxClaimDocumentBytes, isStillCurrent);
            if (canonical == null || !isStillCurrent()) return null;
            return new CraftPayerDocument(item.id, item.value, canonical,
                IsPlainPiece(item, canonical, isStillCurrent));
        }

        // A plain piece is the item the start's removal builds for the materials it takes: a fresh Item(id, value)
        // (Item.cs:1066-1187 builds Item(id, count) for each piece). Its canonical bytes are those of that fresh item, so
        // it has no unique state: no durability below full, no contents or organs or soul data (ItemJsonStateValidation.cs:
        // 257-273 reject the other fields), no parameters (:261-264) and no multiquality items (:257-259). A difference
        // in the bytes is unique state, and only an exact node can match such a document.
        internal static bool IsPlainPiece(Item item, byte[] canonical)
        {
            return IsPlainPiece(item, canonical, () => true);
        }

        private static bool IsPlainPiece(Item item, byte[] canonical,
            Func<bool> isCurrent)
        {
            if (item == null || canonical == null || isCurrent == null ||
                !isCurrent()) return false;
            byte[] fresh = WriteDocument(new Item(item.id, item.value),
                CraftEventCodec.MaxClaimDocumentBytes, isCurrent);
            if (fresh == null || fresh.Length != canonical.Length || !isCurrent()) return false;
            for (int i = 0; i < fresh.Length; i++)
                if (fresh[i] != canonical[i]) return false;
            return true;
        }

        // The nodes of a confirmed copy: every item at any depth of the container's primary and secondary lists.
        internal static bool TryCollectNodes(Item container, System.Collections.Generic.List<CraftPayerDocument> nodes)
        {
            return TryCollectNodes(container, nodes, () => true);
        }

        internal static bool TryCollectNodes(Item container,
            System.Collections.Generic.List<CraftPayerDocument> nodes,
            Func<bool> isCurrent)
        {
            if (container == null || nodes == null || isCurrent == null || !isCurrent())
                return false;
            return CraftPayerNodeCollector.TryCollect<Item>(
                container.inventory, container.secondary_inventory,
                item => item.inventory, item => item.secondary_inventory,
                (Item item, out int canonicalByteBound) =>
                {
                    canonicalByteBound = 0;
                    if (!isCurrent()) return false;
                    int nodesUsed = 0;
                    int tokens = 0;
                    int bytes = 0;
                    bool accepted = BoundedNestedSecondaryItemJson.TryPreflightForSerialization(
                        item, ItemOwnershipContext.SteamIdCharacterState,
                        ref nodesUsed, ref tokens, ref bytes, out _);
                    canonicalByteBound = bytes;
                    return accepted && isCurrent();
                },
                (item, parentIndex) =>
                {
                    byte[] canonical = WriteConfirmedNodeDocument(item, isCurrent);
                    if (canonical == null || !isCurrent()) return null;
                    return new CraftPayerDocument(
                        item.id, item.value, canonical,
                        IsPlainPiece(item, canonical, isCurrent),
                        parentIndex);
                }, nodes, BoundedNestedSecondaryItemJson.MaxProfileEncodedItemBytes,
                isCurrent);
        }

        private static Item ReadDocument(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 ||
                bytes.Length > CraftPayerCustodyRecord.MaximumDocumentBytes) return null;
            string json;
            try { json = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { return null; }
            int nodes = 0;
            int tokens = 0;
            int encodedBytes = 0;
            return BoundedNestedSecondaryItemJson.TryDeserializeWithBudget(json, false,
                ItemOwnershipContext.SteamIdCharacterState, ref nodes, ref tokens,
                ref encodedBytes, () => true, out Item item, out _, out _) ? item : null;
        }
    }
}
