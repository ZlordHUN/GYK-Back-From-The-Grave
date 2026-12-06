namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string ZoneNavMessageFile = "Multiplayer/World/ZoneNavMessageCodec.cs";
        private const string ZoneNavEventFile = "Multiplayer/World/ZoneNavEventCodec.cs";
        private const string ZoneNavEventSinkFile = "Multiplayer/World/ZoneNavSync.Events.cs";

        private static PayloadDefinition[] CreateZoneNavMessageWirePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = ZoneNavMessagePayloadId,
                    PrimaryFile = ZoneNavMessageFile,
                    CaptureSiteToken = "internal ZoneNavMessage(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,",
                    CodecSiteToken = "public static bool TryEncode(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,",
                    MemberTypeName = "ZoneNavMessage",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.LocalDerived },
                    BuildRules = BuildZoneNavMessageRules
                },
                new PayloadDefinition
                {
                    Id = ZoneNavEventPayloadId,
                    PrimaryFile = ZoneNavEventFile,
                    CaptureSiteToken = "internal ZoneNavEvent(byte subtype, uint sequence, string id, bool enabled,",
                    CodecSiteToken = "public static bool TryEncode(byte subtype, uint sequence, string id, bool enabled,",
                    MemberTypeName = "ZoneNavEvent",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.Envelope,
                        StateFieldLane.AdmittedNavigationOperation,
                        StateFieldLane.SenderSessionRuntime
                    },
                    BuildRules = BuildZoneNavEventRules
                }
            };
        }

        private static StateFieldRule[] BuildZoneNavMessageRules()
        {
            return Rules(
                ZoneNavMessageEnvelope("LobbyId", "LobbyId = lobbyId;", "writer.Write(lobbyId);"),
                ZoneNavMessageEnvelope("HostSteamId", "HostSteamId = hostId;", "writer.Write(hostId);"),
                ZoneNavMessageEnvelope("Epoch", "Epoch = epoch;", "writer.Write(epoch);"),
                ZoneNavMessageEnvelope("ActorSteamId", "ActorSteamId = actorId;", "writer.Write(actorId);"),
                ZoneNavMessageDerived("Sequence", "Sequence = sequence;"),
                ZoneNavMessageDerived("Subtype", "Subtype = subtype;"),
                ZoneNavMessageEnvelope("payload", "payload = (byte[])body.Clone();", "writer.Write(frozen);"));
        }

        private static StateFieldRule[] BuildZoneNavEventRules()
        {
            return Rules(
                ZoneNavEventFraming("Subtype", "Always", "Subtype = subtype;", "writer.Write(subtype);"),
                ZoneNavEventFraming("Sequence", "Always", "Sequence = sequence;", "writer.Write(sequence);"),
                ZoneNavEventOperation("Id", "Subtype != 4", "Id = id;",
                    "if (subtype != 4) WriteString(writer, encodedId);", "save.known_world_zones.Add(incoming.Id);"),
                ZoneNavEventOperation("Enabled", "Subtype == 2 || Subtype == 3 || Subtype == 4 || Subtype == 6", "Enabled = enabled;",
                    "if (subtype == 2 || subtype == 3 || subtype == 4 || subtype == 6) writer.Write(enabled);",
                    "gameObject.SetActive(incoming.Enabled);"),
                ZoneNavEventOperation("LockParam", "Subtype == 4", "LockParam = lockParam;",
                    "if (subtype == 4) writer.Write(lockParam);",
                    "playerData.SetParam(\"lock_tp_param\", (float)incoming.LockParam);"),
                ZoneNavEventReadOnly("EventType", "EventType = eventType;",
                    "if (subtype == 5) { writer.Write(eventType); WriteString(writer, encodedMusic); }"),
                ZoneNavEventReadOnly("Music", "Music = music;",
                    "if (subtype == 5) { writer.Write(eventType); WriteString(writer, encodedMusic); }"));
        }

        private static StateFieldRule ZoneNavMessageEnvelope(string name, string capture, string codec)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.ZoneNavMessageWireField,
                name, capture, codec, string.Empty, ZoneNavMessageFile, ZoneNavMessageFile, string.Empty, "Always");
        }

        private static StateFieldRule ZoneNavMessageDerived(string name, string capture)
        {
            return Rule(name, StateOwnershipKind.Derived, StateFieldLane.LocalDerived, false,
                StateFieldDisposition.RecomputeLocally, StateFieldAnchor.ZoneNavMessageWireField,
                name, capture, string.Empty, string.Empty,
                ZoneNavMessageFile, string.Empty, string.Empty, string.Empty);
        }

        private static StateFieldRule ZoneNavEventFraming(string name, string condition, string capture, string codec)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.ZoneNavEventWireField,
                name, capture, codec, string.Empty, ZoneNavEventFile, ZoneNavEventFile, string.Empty, condition);
        }

        private static StateFieldRule ZoneNavEventOperation(string name, string condition,
            string capture, string codec, string consumer)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedNavigationOperation, true,
                StateFieldDisposition.ConsumeAsAdmittedNavigationOperation, StateFieldAnchor.ZoneNavEventWireField,
                name, capture, codec, consumer, ZoneNavEventFile, ZoneNavEventFile, ZoneNavEventSinkFile, condition);
        }

        private static StateFieldRule ZoneNavEventReadOnly(string name, string capture, string codec)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime, true,
                StateFieldDisposition.ReadOnlySource, StateFieldAnchor.ZoneNavEventWireField,
                name, capture, codec, string.Empty, ZoneNavEventFile, ZoneNavEventFile, string.Empty, "Subtype == 5");
        }
    }
}
