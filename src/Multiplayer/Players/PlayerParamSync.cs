using System;
using System.Reflection;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Compatibility facade for call sites that historically requested the
    /// unrevisioned player-parameter snapshot. Protocol revision 4 routes every
    /// campaign parameter through PlayerParitySync's revisioned baseline instead;
    /// this component no longer emits or applies its legacy wire payload.
    /// </summary>
    public class PlayerParamSync : PeriodicSyncBehaviour
    {
        private static readonly FieldInfo NpcCellOwner = AccessTools.Field(typeof(NPCItemGUI), "_linked_npc");
        public static PlayerParamSync Instance => GetInstance<PlayerParamSync>();

        protected override string LogPrefix => "[PlayerParamSync]";
        protected override float SyncIntervalSeconds => 5f;

        protected override void SubscribeEvents()
        {
        }

        protected override void UnsubscribeEvents()
        {
        }

        protected override bool ShouldUpdate() => false;
        protected override bool ShouldSend() => false;

        public override void SendLocalSnapshot(bool force)
        {
            ForceNextSend = false;
            PlayerParitySync.Instance?.SendLocalSnapshot(force);
        }

        protected override byte[] CaptureSnapshot(out string fingerprint)
        {
            fingerprint = string.Empty;
            return new byte[0];
        }

        protected override void BroadcastPayload(byte[] payload)
        {
        }

        internal static void RefreshRelationshipUi()
        {
            try
            {
                RelationGUI relation = GUIElements.me?.relation;
                if (relation != null && relation.gameObject.activeInHierarchy)
                    relation.RedrawRelation();

                RelationGUI additional = GUIElements.me?.relation_additional;
                if (additional != null && additional.gameObject.activeInHierarchy)
                    additional.RedrawRelation();

                // The Known NPCs tab is separate from the dialogue relationship
                // widgets. Update its existing cells without reopening the tab,
                // resetting scroll, or replaying NPC tasks/dialogue.
                NPCsListGUI journal = GUIElements.me?.npcs_list;
                if (journal != null && journal.gameObject.activeInHierarchy && NpcCellOwner != null)
                {
                    foreach (NPCItemGUI cell in journal.GetComponentsInChildren<NPCItemGUI>())
                    {
                        if (cell == null || !cell.gameObject.activeInHierarchy ||
                            !(NpcCellOwner.GetValue(cell) is KnownNPC npc) ||
                            string.IsNullOrEmpty(npc.npc_id)) continue;
                        int value = GetDisplayedRelationship(npc.npc_id);
                        if (cell.relation_txt != null) cell.relation_txt.text = value.ToString();
                        if (cell.relation_pb != null) cell.relation_pb.value = value / 100f;
                    }
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug(
                    $"[PlayerParamSync] Relationship UI refresh skipped: {ex.Message}");
            }
        }

        private static int GetDisplayedRelationship(string npcId)
        {
            ObjectDefinition definition = GameBalance.me?.GetDataOrNull<ObjectDefinition>(npcId);
            string key = !string.IsNullOrEmpty(definition?.npc_alias) ? definition.npc_alias : npcId;
            // Native GetRelation also clamps the backing parameter by writing
            // it. A journal refresh must only clamp presentation, not campaign state.
            int value = MainGame.me?.player?.GetParamInt("_rel_" + key) ?? 0;
            return Math.Max(0, Math.Min(100, value));
        }
    }
}
