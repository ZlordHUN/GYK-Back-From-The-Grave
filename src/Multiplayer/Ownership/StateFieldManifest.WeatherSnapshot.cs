using System;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string WeatherCodecFile = "Multiplayer/Environment/WeatherSnapshotCodec.cs";
        private const string WeatherStateFile = "Multiplayer/Environment/WeatherSnapshotState.cs";

        private static PayloadDefinition[] CreateWeatherSnapshotPayloads()
        {
            return new[]
            {
                WeatherPayload(WeatherSnapshotPayloadId, "WeatherSnapshot",
                    new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign,
                        StateFieldLane.MatchingEnvironmentPresentation }, BuildWeatherSnapshotRules,
                    requiresScopedChildSplit: true),
                WeatherPayload(WeatherScalarSharedPayloadId, "WeatherScalar",
                    new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign }, BuildWeatherScalarSharedRules),
                WeatherPayload(WeatherScalarPresentationPayloadId, "WeatherScalar",
                    new[] { StateFieldLane.Envelope, StateFieldLane.MatchingEnvironmentPresentation }, BuildWeatherScalarPresentationRules),
                WeatherPayload(WeatherBaseSharedPayloadId, "WeatherBaseWire",
                    new[] { StateFieldLane.SharedCampaign }, BuildWeatherBaseSharedRules),
                WeatherPayload(WeatherBasePresentationPayloadId, "WeatherBaseWire",
                    new[] { StateFieldLane.MatchingEnvironmentPresentation }, BuildWeatherBasePresentationRules),
                WeatherPayload(WeatherSwitchableSharedPayloadId, "SwitchableWeatherWire",
                    new[] { StateFieldLane.SharedCampaign }, BuildWeatherSwitchableSharedRules,
                    requiresScopedChildSplit: true),
                WeatherPayload(WeatherSwitchablePresentationPayloadId, "SwitchableWeatherWire",
                    new[] { StateFieldLane.MatchingEnvironmentPresentation }, BuildWeatherSwitchablePresentationRules,
                    requiresScopedChildSplit: true),
                WeatherPayload(WeatherForcedPayloadId, "ForcedWeatherWire",
                    new[] { StateFieldLane.SharedCampaign }, BuildWeatherForcedRules,
                    requiresScopedChildSplit: true),
                WeatherPayload(WeatherLutPayloadId, "LutAtomWire",
                    new[] { StateFieldLane.MatchingEnvironmentPresentation }, BuildWeatherLutRules),
                WeatherPayload(WeatherSerializedStatePayloadId, "SerializedWeatherStateWire",
                    new[] { StateFieldLane.MatchingEnvironmentPresentation }, BuildWeatherSerializedStateRules)
            };
        }

        private static PayloadDefinition WeatherPayload(string id, string memberType,
            StateFieldLane[] lanes, Func<StateFieldRule[]> rules,
            bool requiresScopedChildSplit = false)
        {
            return new PayloadDefinition
            {
                Id = id,
                PrimaryFile = WeatherCodecFile,
                CaptureSiteToken = "private WeatherSnapshot CaptureBody()",
                CodecSiteToken = "private static void WriteScalar(",
                InstallSiteToken = "internal bool Apply(Func<bool> isStillAuthorized)",
                MemberTypeName = memberType,
                // The weather vocabulary maps logical properties to compiler
                // backing fields and validates the complete exact DTO shape.
                RequiresMemberCoverage = false,
                RequiresScopedChildSplit = requiresScopedChildSplit,
                RequiredLanes = lanes,
                BuildRules = rules
            };
        }

        private static StateFieldRule[] BuildWeatherSnapshotRules() => Rules(
            WeatherWire("LobbyId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "TryEncode(ulong lobby, ulong host, ulong epoch, ulong sequence,",
                "writer.Write(lobby);", string.Empty, WeatherCodecFile, WeatherCodecFile, string.Empty),
            WeatherWire("HostSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "TryEncode(ulong lobby, ulong host, ulong epoch, ulong sequence,",
                "writer.Write(host);", string.Empty, WeatherCodecFile, WeatherCodecFile, string.Empty),
            WeatherWire("Epoch", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "TryEncode(ulong lobby, ulong host, ulong epoch, ulong sequence,",
                "writer.Write(epoch);", string.Empty, WeatherCodecFile, WeatherCodecFile, string.Empty),
            WeatherWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "TryEncode(ulong lobby, ulong host, ulong epoch, ulong sequence,",
                "writer.Write(sequence);", string.Empty, WeatherCodecFile, WeatherCodecFile, string.Empty),
            WeatherWire("Day", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.ReadOnlySource, "save.day", "writer.Write(snapshot.Day);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("TimeK", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.ReadOnlySource, "clock.GetTimeK()", "writer.Write(snapshot.TimeK);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("WeatherIsForced", StateOwnershipKind.SessionRuntime,
                StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "env.weather_is_forced",
                "writer.Write(snapshot.WeatherIsForced);", "env.weather_is_forced = snapshot.WeatherIsForced;",
                WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("Scalars", StateOwnershipKind.ContextualSplit,
                StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.RecurseIntoChildren, "scalars,", "foreach (WeatherScalar scalar in snapshot.Scalars)",
                string.Empty, WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("NatureWeatherLine", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.RecurseIntoChildren, "CaptureSwitchable(data.nature_weather_line)",
                "WriteSwitchableLine(writer, snapshot.NatureWeatherLine);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("ForcedWeatherLine", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.RecurseIntoChildren, "new ForcedWeatherWire(CaptureBase(item), item.t_flat, item.t_dec)",
                "foreach (ForcedWeatherWire state in snapshot.ForcedWeatherLine)", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("EngineState", StateOwnershipKind.SessionRuntime,
                StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.MatchLocalWeatherContext, "(int)data.state", "writer.Write(snapshot.EngineState);",
                string.Empty, WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("PreviousState", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "(int)data.prev_state", "writer.Write(snapshot.PreviousState);",
                string.Empty, WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("StoredState", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "data.stored_state.HasValue ? (int?)data.stored_state.Value : null",
                "writer.Write(snapshot.StoredState.Value);", string.Empty, WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("HasStoredState", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, true,
                StateFieldDisposition.RecomputeLocally, "public bool HasStoredState => StoredState.HasValue;",
                "writer.Write(snapshot.HasStoredState);", string.Empty, WeatherCodecFile, WeatherCodecFile, string.Empty),
            WeatherWire("AutoAdjustTime", StateOwnershipKind.SessionRuntime,
                StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.ReadOnlySource, "env.auto_adjust_time",
                "writer.Write(snapshot.AutoAdjustTime);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("EnvironmentPresetName", StateOwnershipKind.SessionRuntime,
                StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.MatchLocalWeatherContext, "Preset.GetValue(save) as string",
                "WriteString(writer, snapshot.EnvironmentPresetName);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("StoredEnvironmentPresetName", StateOwnershipKind.SessionRuntime,
                StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.ReadOnlySource, "StoredPreset.GetValue(save) as string",
                "WriteString(writer, snapshot.StoredEnvironmentPresetName);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("LocalWeatherLine", StateOwnershipKind.ContextualSplit,
                StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.RecurseIntoChildren, "CaptureSwitchable(data.local_weather_line)",
                "WriteSwitchableLine(writer, snapshot.LocalWeatherLine);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("LutLine", StateOwnershipKind.ContextualSplit,
                StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.RecurseIntoChildren, "new LutAtomWire(name ?? string.Empty, atom.value)",
                "foreach (LutAtomWire atom in snapshot.LutLine)", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("SerializedStates", StateOwnershipKind.ContextualSplit,
                StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.RecurseIntoChildren, "new SerializedWeatherStateWire(state.name, (int)state.type",
                "foreach (SerializedWeatherStateWire state in snapshot.SerializedStates)",
                string.Empty, WeatherStateFile, WeatherCodecFile, string.Empty)
        );

        private static StateFieldRule[] BuildWeatherScalarSharedRules() => Rules(
            WeatherWire("Type", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "(int)state.type", "writer.Write(scalar.Type);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("NatureValue", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "state.nature_value", "writer.Write(scalar.NatureValue);",
                "scalarTargets[i].nature_value = snapshot.Scalars[i].NatureValue;",
                WeatherStateFile, WeatherCodecFile, WeatherStateFile)
        );

        private static StateFieldRule[] BuildWeatherScalarPresentationRules() => Rules(
            WeatherWire("Type", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "(int)state.type", "writer.Write(scalar.Type);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("Value", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.ReadOnlySource, "state.value", "writer.Write(scalar.Value);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("ForcedValue", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.ReadOnlySource, "state.forced_value", "writer.Write(scalar.ForcedValue);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("NatureValue", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.ReadOnlySource, "state.nature_value", "writer.Write(scalar.NatureValue);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("ControllerValue", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.ReadOnlySource, "state.controller.value", "writer.Write(scalar.ControllerValue);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("CurrentAmount", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.ReadOnlySource, "amount,", "writer.Write(scalar.CurrentAmount);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("Speed", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.speed", "writer.Write(scalar.Speed);",
                "state.max = snapshot.Scalars[i].Max; state.speed = snapshot.Scalars[i].Speed;",
                WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("Max", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.max", "writer.Write(scalar.Max);",
                "state.max = snapshot.Scalars[i].Max; state.speed = snapshot.Scalars[i].Speed;",
                WeatherStateFile, WeatherCodecFile, WeatherStateFile)
        );

        private static StateFieldRule[] BuildWeatherBaseSharedRules() => WeatherBaseRules(
            StateFieldLane.SharedCampaign, StateOwnershipKind.Campaign,
            StateFieldDisposition.InstallAuthoritative, "env.data.nature_weather_line = nature;");

        private static StateFieldRule[] BuildWeatherBasePresentationRules() => WeatherBaseRules(
            StateFieldLane.MatchingEnvironmentPresentation, StateOwnershipKind.SessionRuntime,
            StateFieldDisposition.InstallMatchingEnvironmentPresentation, "env.data.local_weather_line = local;");

        private static StateFieldRule[] WeatherBaseRules(StateFieldLane lane, StateOwnershipKind ownership,
            StateFieldDisposition disposition, string installToken) => Rules(
            WeatherWire("StartTime", ownership, lane, true, disposition, "state.t_start", "writer.Write(state.StartTime);",
                installToken, WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("AttackTime", ownership, lane, true, disposition, "state.t_atk", "writer.Write(state.AttackTime);",
                installToken, WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("Type", ownership, lane, true, disposition, "(int)state.type", "writer.Write(state.Type);",
                installToken, WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("Value", ownership, lane, true, disposition, "state.value", "writer.Write(state.Value);",
                installToken, WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("LutTextureName", ownership, lane, true, disposition, "LutName.GetValue(state) as string",
                "WriteString(writer, state.LutTextureName);", installToken, WeatherStateFile, WeatherCodecFile, WeatherStateFile)
        );

        private static StateFieldRule[] BuildWeatherSwitchableSharedRules() => WeatherSwitchableRules(
            StateFieldLane.SharedCampaign, StateOwnershipKind.Campaign,
            StateFieldDisposition.InstallAuthoritative, "env.data.nature_weather_line = nature;");

        private static StateFieldRule[] BuildWeatherSwitchablePresentationRules() => WeatherSwitchableRules(
            StateFieldLane.MatchingEnvironmentPresentation, StateOwnershipKind.SessionRuntime,
            StateFieldDisposition.InstallMatchingEnvironmentPresentation, "env.data.local_weather_line = local;");

        private static StateFieldRule[] WeatherSwitchableRules(StateFieldLane lane, StateOwnershipKind ownership,
            StateFieldDisposition disposition, string installToken) => Rules(
            WeatherWire("PresetName", ownership, lane, true, disposition, "state.preset_name ?? string.Empty",
                "WriteString(writer, state.PresetName);", installToken, WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("BaseState", StateOwnershipKind.ContextualSplit, lane, true,
                StateFieldDisposition.RecurseIntoChildren, "CaptureBase(state)", "WriteBase(writer, state.BaseState);",
                string.Empty, WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("DoDecNow", ownership, lane, true, disposition, "state.do_dec_now",
                "writer.Write(state.DoDecNow);", installToken, WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("StartRemovingTime", ownership, lane, true, disposition, "state.start_removing_time",
                "writer.Write(state.StartRemovingTime);", installToken, WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("DecTime", ownership, lane, true, disposition, "state.t_dec",
                "writer.Write(state.DecTime);", installToken, WeatherStateFile, WeatherCodecFile, WeatherStateFile)
        );

        private static StateFieldRule[] BuildWeatherForcedRules() => Rules(
            WeatherWire("BaseState", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.RecurseIntoChildren, "CaptureBase(item)", "WriteBase(writer, state.BaseState);",
                string.Empty, WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("FlatTime", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "item.t_flat", "writer.Write(state.FlatTime);",
                "env.data.forced_weather_line = forced;", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("DecTime", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "item.t_dec", "writer.Write(state.DecTime);",
                "env.data.forced_weather_line = forced;", WeatherStateFile, WeatherCodecFile, WeatherStateFile)
        );

        private static StateFieldRule[] BuildWeatherLutRules() => Rules(
            WeatherWire("LutName", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "atom.lut_name", "WriteString(writer, atom.LutName);",
                "env.data.lut_line = luts;", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("Value", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "atom.value", "writer.Write(atom.Value);",
                "env.data.lut_line = luts;", WeatherStateFile, WeatherCodecFile, WeatherStateFile)
        );

        private static StateFieldRule[] BuildWeatherSerializedStateRules() => Rules(
            WeatherWire("Name", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "state.name", "WriteString(writer, state.Name);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("Type", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "(int)state.type", "writer.Write(state.Type);", string.Empty,
                WeatherStateFile, WeatherCodecFile, string.Empty),
            WeatherWire("ControllerValue", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.controller.value", "writer.Write(state.ControllerValue);",
                "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("Value", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.value", "writer.Write(state.Value);",
                "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("ForcedValue", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.forced_value", "writer.Write(state.ForcedValue);",
                "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("NatureValue", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.nature_value", "writer.Write(state.NatureValue);",
                "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("CurrentAmount", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "amount,", "writer.Write(state.CurrentAmount);",
                "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("Speed", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.speed", "writer.Write(state.Speed);",
                "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("Max", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.max", "writer.Write(state.Max);",
                "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("Enabled", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "(bool)Enabled.GetValue(state)", "writer.Write(state.Enabled);",
                "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());", WeatherStateFile, WeatherCodecFile, WeatherStateFile),
            WeatherWire("PreviouslyEnabled", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "(bool)PreviouslyEnabled.GetValue(state)", "writer.Write(state.PreviouslyEnabled);",
                "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());", WeatherStateFile, WeatherCodecFile, WeatherStateFile)
        );

        private static StateFieldRule WeatherWire(string name, StateOwnershipKind ownership,
            StateFieldLane lane, bool serialized, StateFieldDisposition disposition,
            string captureToken, string codecToken, string installToken,
            string captureFile, string codecFile, string installFile)
        {
            return Rule(name, ownership, lane, serialized, disposition,
                StateFieldAnchor.WeatherWireField, name,
                captureToken, codecToken, installToken,
                captureFile, codecFile, installFile);
        }
    }
}
