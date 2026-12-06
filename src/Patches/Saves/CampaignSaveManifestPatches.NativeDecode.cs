using System.IO;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class CampaignSaveManifestPatches
    {
        [HarmonyPatch(typeof(GameSave), "FromBinary")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void NativeDecode_Prefix(byte[] __0)
        {
            if (!CanUseNativeSaveType())
                throw new InvalidDataException(
                    "Online save decoder refused unclassified GameSave fields.");
            if (IsOnlineBoundary() && !NativeSaveDecodePermit.TryConsume(__0, out _))
                throw new InvalidDataException(
                    "Online binary save decoder requires an exact admitted native ingress permit.");
        }
    }
}
