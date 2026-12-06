using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        // Mutable compatibility records are also used by the legacy completion lane.
        // CraftSnapshot owns detached copies; these records are never its backing data.
        internal class CraftStateEntry
        {
            public long UniqueId;
            public string ObjId;
            public string CustomTag;
            public float PosX, PosY, PosZ;
            public bool Available;
            public bool IsCrafting;
            public string CurrentCraftId;
            public int CraftAmount;
            public float Progress;
            public string CurItemId;
            public float CurItemDur;
            public string DurItemId;
            public float DurItemDur;
            public string MultiqualityItemId;
            public bool HasMultiqualityResult;
            public float MultiqualityResultValueItems;
            public float MultiqualityResultValuePerks;
            public float MultiqualityResultValueDifficulty;
            public float MultiqualityResultQp1;
            public float MultiqualityResultQp2;
            public float MultiqualityResultQp3;
            public string LastCraftId;
            public string LastCraftId2;
            public int CurLastCraftSlot;
            public bool IsGratitudeSpent;
            public bool IsCurrentCraftGratitude;
            public bool WorkerIsPaused;
            // Phase B STORY-03 (B-Q3): the operation id of the job the station is running (0 = none known). A player who continues
            // the job echoes it in its completion.
            public ulong OperationId;
            public List<CraftQueueEntry> Queue;
            // Phase D d-craft4r: a body part's parameters (its item's own keys, sorted, aligned with the values). Only a running
            // autopsy or insertion job carries them; the host authors them and a member installs them.
            public List<string> CurItemParamKeys;
            public List<float> CurItemParamValues;
            // Phase A P1-02: the creation generation (WGOStateSync incarnation) the host issued for a station it created in this
            // session. That station is usually unsaved, but after the host saves it has a saved row and its row still names that
            // live generation. Only a full baseline row of such a station carries one; 0 is the row of any other station, one from
            // an earlier session included, and of every row that is not a full baseline row.
            public uint SpawnIncarnation;

            public string GetKey()
            {
                return $"{UniqueId}:{IsCrafting}:{CurrentCraftId}:{CraftAmount}:{Progress:F3}:{IsGratitudeSpent}:{IsCurrentCraftGratitude}:{Queue?.Count ?? 0}:{OperationId}:{ParameterKey()}";
            }

            private string ParameterKey()
            {
                if (CurItemParamKeys == null || CurItemParamKeys.Count == 0) return "";
                var text = new System.Text.StringBuilder();
                for (int i = 0; i < CurItemParamKeys.Count; i++)
                {
                    float value = CurItemParamValues != null && i < CurItemParamValues.Count ? CurItemParamValues[i] : 0f;
                    text.Append(CurItemParamKeys[i]).Append('=').Append(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
                }
                return text.ToString();
            }
        }

        internal class CraftQueueEntry
        {
            public string Id;
            public int N;
            public bool Infinite;
            public bool IsGratitudePointsCraft;
        }
    }
}
