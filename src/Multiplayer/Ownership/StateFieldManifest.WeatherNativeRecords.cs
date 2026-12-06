namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string WeatherNativeStateFile = "Multiplayer/Environment/WeatherSnapshotState.cs";
        private const string WeatherNativeCodecFile = "Multiplayer/Environment/WeatherSnapshotCodec.cs";

        private static PayloadDefinition[] CreateWeatherNativeRecordPayloads() => new[]
        {
            NativeWeatherPayload(WeatherNativeEngineDataPayloadId, "EnvironmentEngine+EnvironmentEngineData",
                new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign,
                    StateFieldLane.MatchingEnvironmentPresentation, StateFieldLane.LocalDerived }, BuildWeatherNativeEngineDataRules,
                requiresScopedChildSplit: true),
            NativeWeatherPayload(WeatherNativeBaseSharedPayloadId, "WeatherStateBase",
                new[] { StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived }, BuildWeatherNativeBaseSharedRules),
            NativeWeatherPayload(WeatherNativeBasePresentationPayloadId, "WeatherStateBase",
                new[] { StateFieldLane.MatchingEnvironmentPresentation, StateFieldLane.LocalDerived }, BuildWeatherNativeBasePresentationRules),
            NativeWeatherPayload(WeatherNativeSwitchableSharedPayloadId, "SwitchableWeatherState",
                new[] { StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived }, BuildWeatherNativeSwitchableSharedRules),
            NativeWeatherPayload(WeatherNativeSwitchablePresentationPayloadId, "SwitchableWeatherState",
                new[] { StateFieldLane.MatchingEnvironmentPresentation, StateFieldLane.LocalDerived }, BuildWeatherNativeSwitchablePresentationRules),
            NativeWeatherPayload(WeatherNativeForcedPayloadId, "ForcedWeatherState",
                new[] { StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived }, BuildWeatherNativeForcedRules),
            NativeWeatherPayload(WeatherNativeLutAtomPayloadId, "LUTAtom",
                new[] { StateFieldLane.MatchingEnvironmentPresentation, StateFieldLane.LocalDerived }, BuildWeatherNativeLutAtomRules),
            NativeWeatherPayload(WeatherNativeSerializedStatePayloadId, "SmartWeatherState+SerializedWeatherState",
                new[] { StateFieldLane.Envelope, StateFieldLane.MatchingEnvironmentPresentation }, BuildWeatherNativeSerializedStateRules)
        };

        private static PayloadDefinition NativeWeatherPayload(string id, string memberType,
            StateFieldLane[] lanes, System.Func<StateFieldRule[]> rules,
            bool requiresScopedChildSplit = false) => new PayloadDefinition
        {
            Id = id,
            PrimaryFile = WeatherNativeStateFile,
            CaptureSiteToken = "private WeatherSnapshot CaptureBody()",
            CodecSiteToken = "private static void WriteScalar(",
            InstallSiteToken = "internal bool Apply(Func<bool> isStillAuthorized)",
            MemberTypeName = memberType,
            RequiresMemberCoverage = true,
            RequiresScopedChildSplit = requiresScopedChildSplit,
            RequiredLanes = lanes,
            BuildRules = rules
        };

        private static StateFieldRule[] BuildWeatherNativeEngineDataRules() => Rules(
            NativeWeatherRule("state", StateOwnershipKind.SessionRuntime,
                StateFieldLane.MatchingEnvironmentPresentation, true, StateFieldDisposition.MatchLocalWeatherContext,
                "(int)data.state", "writer.Write(snapshot.EngineState);", string.Empty),
            NativeWeatherRule("prev_state", StateOwnershipKind.SessionRuntime,
                StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                "(int)data.prev_state", "writer.Write(snapshot.PreviousState);", string.Empty),
            NativeWeatherRule("stored_state", StateOwnershipKind.SessionRuntime,
                StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                "data.stored_state.HasValue ? (int?)data.stored_state.Value", "writer.Write(snapshot.StoredState.Value);", string.Empty),
            NativeWeatherRule("nature_weather_line", StateOwnershipKind.ContextualSplit,
                StateFieldLane.SharedCampaign, true, StateFieldDisposition.RecurseIntoChildren,
                "CaptureSwitchable(data.nature_weather_line)", "WriteSwitchableLine(writer, snapshot.NatureWeatherLine);", string.Empty),
            NativeWeatherRule("local_weather_line", StateOwnershipKind.ContextualSplit,
                StateFieldLane.MatchingEnvironmentPresentation, true, StateFieldDisposition.RecurseIntoChildren,
                "CaptureSwitchable(data.local_weather_line)", "WriteSwitchableLine(writer, snapshot.LocalWeatherLine);", string.Empty),
            NativeWeatherRule("forced_weather_line", StateOwnershipKind.ContextualSplit,
                StateFieldLane.SharedCampaign, true, StateFieldDisposition.RecurseIntoChildren,
                "new ForcedWeatherWire(CaptureBase(item), item.t_flat, item.t_dec)",
                "foreach (ForcedWeatherWire state in snapshot.ForcedWeatherLine)", string.Empty),
            NativeWeatherRule("lut_line", StateOwnershipKind.ContextualSplit,
                StateFieldLane.MatchingEnvironmentPresentation, true, StateFieldDisposition.RecurseIntoChildren,
                "new LutAtomWire(name ?? string.Empty, atom.value)", "foreach (LutAtomWire atom in snapshot.LutLine)",
                string.Empty),
            NativeWeatherRule("lut_controller", StateOwnershipKind.Derived,
                StateFieldLane.LocalDerived, false, StateFieldDisposition.RecomputeLocally,
                "data.lut_controller", string.Empty, string.Empty),
            NativeWeatherRule("serialized_states", StateOwnershipKind.ContextualSplit,
                StateFieldLane.MatchingEnvironmentPresentation, true, StateFieldDisposition.RecurseIntoChildren,
                "savedStates = data.serialized_states", "foreach (SerializedWeatherStateWire state in snapshot.SerializedStates)",
                string.Empty)
        );

        private static StateFieldRule[] BuildWeatherNativeBaseSharedRules() => WeatherNativeBaseRules(
            StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
            StateFieldDisposition.InstallAuthoritative, "env.data.nature_weather_line = nature;");

        private static StateFieldRule[] BuildWeatherNativeBasePresentationRules() => WeatherNativeBaseRules(
            StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation,
            StateFieldDisposition.InstallMatchingEnvironmentPresentation, "env.data.local_weather_line = local;");

        private static StateFieldRule[] WeatherNativeBaseRules(StateOwnershipKind owner, StateFieldLane lane,
            StateFieldDisposition disposition, string install) => Rules(
            NativeWeatherRule("t_start", owner, lane, true, disposition,
                "state.t_start", "writer.Write(state.StartTime);", install),
            NativeWeatherRule("t_atk", owner, lane, true, disposition,
                "state.t_atk", "writer.Write(state.AttackTime);", install),
            NativeWeatherRule("type", owner, lane, true, disposition,
                "(int)state.type", "writer.Write(state.Type);", install),
            NativeWeatherRule("value", owner, lane, true, disposition,
                "state.value", "writer.Write(state.Value);", install),
            NativeWeatherRule("_lut_texture", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                false, StateFieldDisposition.RecomputeLocally, "LutCache.GetValue(lines[i]) as Texture2D", string.Empty, string.Empty),
            NativeWeatherRule("_lut_texture_name", owner, lane, true, disposition,
                "LutName.GetValue(state) as string", "WriteString(writer, state.LutTextureName);", install),
            NativeWeatherRule("_cached_lut_texture_name", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                false, StateFieldDisposition.RecomputeLocally, "LutCacheName.GetValue(lines[i]) as string", string.Empty, string.Empty)
        );

        private static StateFieldRule[] BuildWeatherNativeSwitchableSharedRules() => WeatherNativeSwitchableRules(
            StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
            StateFieldDisposition.InstallAuthoritative, "env.data.nature_weather_line = nature;");

        private static StateFieldRule[] BuildWeatherNativeSwitchablePresentationRules() => WeatherNativeSwitchableRules(
            StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation,
            StateFieldDisposition.InstallMatchingEnvironmentPresentation, "env.data.local_weather_line = local;");

        private static StateFieldRule[] WeatherNativeSwitchableRules(StateOwnershipKind owner, StateFieldLane lane,
            StateFieldDisposition disposition, string install) => Rules(
            NativeWeatherRule("preset_name", owner, lane, true, disposition,
                "state.preset_name ?? string.Empty", "WriteString(writer, state.PresetName);", install),
            NativeWeatherRule("t_start", owner, lane, true, disposition,
                "state.t_start", "writer.Write(state.StartTime);", install),
            NativeWeatherRule("t_atk", owner, lane, true, disposition,
                "state.t_atk", "writer.Write(state.AttackTime);", install),
            NativeWeatherRule("type", owner, lane, true, disposition,
                "(int)state.type", "writer.Write(state.Type);", install),
            NativeWeatherRule("value", owner, lane, true, disposition,
                "state.value", "writer.Write(state.Value);", install),
            NativeWeatherRule("_lut_texture", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                false, StateFieldDisposition.RecomputeLocally, "LutCache.GetValue(lines[i]) as Texture2D", string.Empty, string.Empty),
            NativeWeatherRule("_lut_texture_name", owner, lane, true, disposition,
                "LutName.GetValue(state) as string", "WriteString(writer, state.LutTextureName);", install),
            NativeWeatherRule("_cached_lut_texture_name", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                false, StateFieldDisposition.RecomputeLocally, "LutCacheName.GetValue(lines[i]) as string", string.Empty, string.Empty),
            NativeWeatherRule("do_dec_now", owner, lane, true, disposition,
                "state.do_dec_now", "writer.Write(state.DoDecNow);", install),
            NativeWeatherRule("start_removing_time", owner, lane, true, disposition,
                "state.start_removing_time", "writer.Write(state.StartRemovingTime);", install),
            NativeWeatherRule("t_dec", owner, lane, true, disposition,
                "state.t_dec", "writer.Write(state.DecTime);", install)
        );

        private static StateFieldRule[] BuildWeatherNativeForcedRules() => Rules(
            NativeWeatherRule("t_start", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "state.t_start", "writer.Write(state.StartTime);", "env.data.forced_weather_line = forced;"),
            NativeWeatherRule("t_atk", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "state.t_atk", "writer.Write(state.AttackTime);", "env.data.forced_weather_line = forced;"),
            NativeWeatherRule("type", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "(int)state.type", "writer.Write(state.Type);", "env.data.forced_weather_line = forced;"),
            NativeWeatherRule("value", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "state.value", "writer.Write(state.Value);", "env.data.forced_weather_line = forced;"),
            NativeWeatherRule("_lut_texture", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, false,
                StateFieldDisposition.RecomputeLocally, "LutCache.GetValue(lines[i]) as Texture2D", string.Empty, string.Empty),
            NativeWeatherRule("_lut_texture_name", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "LutName.GetValue(state) as string", "WriteString(writer, state.LutTextureName);", "env.data.forced_weather_line = forced;"),
            NativeWeatherRule("_cached_lut_texture_name", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, false,
                StateFieldDisposition.RecomputeLocally, "LutCacheName.GetValue(lines[i]) as string", string.Empty, string.Empty),
            NativeWeatherRule("t_flat", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "item.t_flat", "writer.Write(state.FlatTime);", "env.data.forced_weather_line = forced;"),
            NativeWeatherRule("t_dec", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, "item.t_dec", "writer.Write(state.DecTime);", "env.data.forced_weather_line = forced;")
        );

        private static StateFieldRule[] BuildWeatherNativeLutAtomRules() => Rules(
            NativeWeatherRule("lut_texture", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, false,
                StateFieldDisposition.RecomputeLocally, "atom.lut_texture", string.Empty, string.Empty),
            NativeWeatherRule("lut_name", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "atom.lut_name", "WriteString(writer, atom.LutName);", "env.data.lut_line = luts;"),
            NativeWeatherRule("value", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "atom.value", "writer.Write(atom.Value);", "env.data.lut_line = luts;")
        );

        private static StateFieldRule[] BuildWeatherNativeSerializedStateRules() => Rules(
            NativeWeatherRule("name", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "state.name", "WriteString(writer, state.Name);", string.Empty),
            NativeWeatherRule("type", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "(int)state.type", "writer.Write(state.Type);", string.Empty),
            NativeWeatherRule("controller_value", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.controller.value", "writer.Write(state.ControllerValue);", "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());"),
            NativeWeatherRule("value", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.value", "writer.Write(state.Value);", "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());"),
            NativeWeatherRule("forced_value", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.forced_value", "writer.Write(state.ForcedValue);", "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());"),
            NativeWeatherRule("nature_value", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.nature_value", "writer.Write(state.NatureValue);", "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());"),
            NativeWeatherRule("cur_amount", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "amount,", "writer.Write(state.CurrentAmount);", "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());"),
            NativeWeatherRule("speed", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.speed", "writer.Write(state.Speed);", "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());"),
            NativeWeatherRule("max", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "state.max", "writer.Write(state.Max);", "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());"),
            NativeWeatherRule("enabled", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "(bool)Enabled.GetValue(state)", "writer.Write(state.Enabled);", "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());"),
            NativeWeatherRule("previously_enabled", StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation, true,
                StateFieldDisposition.InstallMatchingEnvironmentPresentation, "(bool)PreviouslyEnabled.GetValue(state)", "writer.Write(state.PreviouslyEnabled);", "serializedTargets[i].Deserialize(serializedEvidence[i].ToNative());")
        );

        private static StateFieldRule NativeWeatherRule(string field, StateOwnershipKind owner,
            StateFieldLane lane, bool wireField, StateFieldDisposition disposition,
            string capture, string codec, string install)
        {
            return Rule(field, owner, lane, wireField, disposition,
                StateFieldAnchor.RecordMember, field, capture, codec, install,
                WeatherNativeStateFile, wireField ? WeatherNativeCodecFile : string.Empty,
                string.IsNullOrEmpty(install) ? string.Empty : WeatherNativeStateFile);
        }
    }
}
