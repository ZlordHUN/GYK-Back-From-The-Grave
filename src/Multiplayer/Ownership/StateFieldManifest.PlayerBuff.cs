using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string BuffBoundaryFile = "Multiplayer/Ownership/PersonalBuffRecordBoundary.cs";
        private const string BuffInstallFile = "Multiplayer/Players/PersonalBuffState.cs";

        private static PayloadDefinition[] CreatePlayerBuffPayload()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = PlayerBuffPayloadId,
                    PrimaryFile = BuffBoundaryFile,
                    MemberTypeName = "PlayerBuff",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.CharacterRecord, StateFieldLane.LocalDerived },
                    BuildRules = () => Rules(
                        BuffRule("buff_id", StateOwnershipKind.Character),
                        BuffRule("end_time", StateOwnershipKind.Character),
                        BuffRule("_tick_time", StateOwnershipKind.Derived))
                }
            };
        }

        private static StateFieldRule BuffRule(string field, StateOwnershipKind ownership)
        {
            bool derived = ownership == StateOwnershipKind.Derived;
            return Rule(field, ownership, LaneFor(ownership), true,
                derived ? StateFieldDisposition.RecomputeLocally : StateFieldDisposition.InstallAdmittedOwner,
                StateFieldAnchor.RecordMember, field,
                "JsonUtility.ToJson(buff)", "case \"" + field + "\":",
                derived ? string.Empty : "save.buffs = newBuffs;",
                BuffBoundaryFile, BuffBoundaryFile,
                derived ? string.Empty : BuffInstallFile);
        }

        // Payload-wide corroboration cannot be bypassed by changing an anchor.
        // Native _tick_time is an accumulated frame phase, reset on installation;
        // buff identity and remaining duration belong to the character's buff lane.
        private static void ValidatePlayerBuffAnchor(string payload, StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            StateOwnershipKind expected;
            if (rule.FieldName == "_tick_time") expected = StateOwnershipKind.Derived;
            else if (rule.FieldName == "buff_id" || rule.FieldName == "end_time")
                expected = StateOwnershipPolicy.ClassifyPlayerRootField("buffs").Ownership;
            else
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.UnresolvedAnchor, payload,
                    rule.FieldName, "the native buff field is outside the audited vocabulary"));
                return;
            }
            if (rule.Ownership != expected)
                diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload,
                    rule.FieldName, "the buff field disagrees with its character/derived ownership"));
        }
    }
}
