using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreatePersonalMixedStatResidualPayload()
        {
            const string mixedStatsFile = "Multiplayer/Players/MixedCharacterStats.cs";
            const string buffStateFile = "Multiplayer/Players/PersonalBuffState.cs";
            return new[]
            {
                new PayloadDefinition
                {
                    Id = PersonalMixedStatResidualPayloadId,
                    PrimaryFile = mixedStatsFile,
                    CaptureSiteToken = "TryCaptureOwnerResiduals(",
                    CodecSiteToken = "WriteTo(BinaryWriter writer)",
                    InstallSiteToken = "residuals.GetValue(mixedIndex)",
                    MemberTypeName = "PersonalMixedStatResiduals",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.CharacterRecord },
                    BuildRules = () => Rules(
                        Rule(
                            "values",
                            StateOwnershipKind.Character,
                            StateFieldLane.CharacterRecord,
                            serialized: true,
                            StateFieldDisposition.InstallAdmittedOwner,
                            StateFieldAnchor.RecordMember,
                            "values",
                            "this.values = (float[])values.Clone();",
                            "writer.Write(values[index]);",
                            "residuals.GetValue(mixedIndex)",
                            mixedStatsFile,
                            mixedStatsFile,
                            buffStateFile))
                }
            };
        }
    }
}
