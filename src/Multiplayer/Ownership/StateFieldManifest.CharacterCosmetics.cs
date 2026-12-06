using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateCharacterCosmeticsPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = CharacterCosmeticsPayloadId, PrimaryFile = "Multiplayer/Cosmetics/CharacterCosmeticsState.cs",
                CaptureSiteToken = "public static bool TryCreate(", CodecSiteToken = "public byte[] ToBytes()",
                MemberTypeName = "CharacterCosmeticsState", RequiresMemberCoverage = true,
                RequiredLanes = new[] { StateFieldLane.CharacterRecord }, BuildRules = BuildCharacterCosmeticsRules
            }
        };
        private static StateFieldRule[] BuildCharacterCosmeticsRules()
        {
            string[] names = { "PantsColor", "ShirtColor", "HairColor", "SkinTone", "EyeColor", "PantsTone", "ShirtTone", "HairTone", "SkinShade", "EyeTone" };
            var rules = new StateFieldRule[names.Length];
            for (int i = 0; i < names.Length; i++) rules[i] = Rule(names[i], StateOwnershipKind.Character,
                StateFieldLane.CharacterRecord, true, StateFieldDisposition.InstallAdmittedOwner,
                StateFieldAnchor.CharacterCosmeticsSelection, names[i], names[i] + " = values[" + i + "];",
                "(byte)" + names[i], "state = candidate;", "Multiplayer/Cosmetics/CharacterCosmeticsState.cs",
                "Multiplayer/Cosmetics/CharacterCosmeticsState.cs", "Multiplayer/Cosmetics/CharacterCosmeticsScope.cs");
            return rules;
        }
    }
    internal static class CharacterCosmeticsVocabulary
    {
        private static readonly string[] Names = { "PantsColor", "ShirtColor", "HairColor", "SkinTone", "EyeColor", "PantsTone", "ShirtTone", "HairTone", "SkinShade", "EyeTone" };
        internal static bool IsPayload(string payload) => string.Equals(payload, StateFieldManifest.CharacterCosmeticsPayloadId, StringComparison.OrdinalIgnoreCase);
        internal static bool IsField(string name) => Array.IndexOf(Names, name) >= 0;
        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            var seen = new HashSet<string>();
            foreach (var r in rules ?? new StateFieldRule[0])
            {
                int i = r == null ? -1 : Array.IndexOf(Names, r.FieldName);
                if (i < 0 || !seen.Add(r.FieldName)) { result.Add(Failure(r?.FieldName, "unknown or repeated appearance selection")); continue; }
                if (r.Ownership != StateOwnershipKind.Character || r.Lane != StateFieldLane.CharacterRecord || !r.Serialized ||
                    r.Disposition != StateFieldDisposition.InstallAdmittedOwner || r.AnchorKind != StateFieldAnchor.CharacterCosmeticsSelection ||
                    r.AnchorName != r.FieldName || r.CaptureToken != Names[i] + " = values[" + i + "];" || r.CodecToken != "(byte)" + Names[i] ||
                    r.InstallToken != "state = candidate;" || r.CaptureFile != "Multiplayer/Cosmetics/CharacterCosmeticsState.cs" ||
                    r.CodecFile != r.CaptureFile || r.InstallFile != "Multiplayer/Cosmetics/CharacterCosmeticsScope.cs" || !string.IsNullOrEmpty(r.SerializationCondition))
                    result.Add(Failure(r.FieldName, "appearance selection ownership or source role changed"));
            }
            foreach (string name in Names) if (!seen.Contains(name)) result.Add(Failure(name, "required appearance selection missing"));
            return result.ToArray();
        }
        internal static StateFieldDiagnostic[] ValidateRecordType(string payload, Type type)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            if (type == null || !type.IsSealed || type.FullName != "GraveyardKeeperCoop.Multiplayer.CharacterCosmeticsState" || type.BaseType != typeof(object))
                result.Add(Failure("type", "exact immutable appearance record required"));
            if (type == null) return result.ToArray();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            if (type.GetFields(flags).Length != 10 || type.GetProperties(flags).Length != 10) result.Add(Failure("shape", "exact ten immutable selections required"));
            foreach (string name in Names)
            {
                var property = type.GetProperty(name, flags);
                var field = type.GetField("<" + name + ">k__BackingField", flags);
                if (property == null || property.PropertyType != typeof(int) || property.GetSetMethod(true) != null ||
                    property.GetGetMethod() == null || field == null || !field.IsPrivate || !field.IsInitOnly || field.FieldType != typeof(int))
                    result.Add(Failure(name, "getter/backing-field selection changed"));
            }
            return result.ToArray();
        }
        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read)
        {
            var result = new List<StateFieldDiagnostic>();
            foreach (var pin in new[]
            {
                new[] { "Multiplayer/Cosmetics/CharacterCosmeticsState.cs", "public static bool TryCreate(", "!EnsureCoverage()" },
                new[] { "Multiplayer/Cosmetics/CharacterCosmeticsState.cs", "public byte[] ToBytes()", "!EnsureCoverage()" },
                new[] { "Multiplayer/Cosmetics/CharacterCosmeticsScope.cs", "public bool TryInstall(", "!CharacterCosmeticsState.EnsureCoverage()" },
                new[] { "Multiplayer/Cosmetics/CharacterCosmeticsScope.cs", "public bool TryGetState(", "!CharacterCosmeticsState.EnsureCoverage()" },
                new[] { "Multiplayer/Cosmetics/CharacterCosmeticsScope.cs", "public bool TryCommit(", "!CharacterCosmeticsState.EnsureCoverage()" },
                new[] { "Multiplayer/Cosmetics/CosmeticsSync.Network.cs", "private void OnCosmeticsReceived(", "!IsRemoteAppearanceCurrent(receipt)" },
                new[] { "Multiplayer/Cosmetics/CosmeticsSync.Network.cs", "private void ApplyRemoteAppearance(", "!ReferenceEquals(currentDriver, driver)" },
                new[] { "Network/Steam/SteamP2PManager.Cosmetics.cs", "private void QueueCosmetics(", "IsCosmeticsPeerAdmissionCurrent(admission)" },
                new[] { "Network/Steam/SteamP2PManager.Cosmetics.cs", "private void HandleCosmeticsMessage(", "IsCosmeticsPeerAdmissionCurrent(admission)" },
                new[] { "Multiplayer/Players/JoinerProfileManager.cs", "public void SaveScoped(", "byte[] appearanceBytes = cosmeticsState.ToBytes();" }
            })
                if (!ControlFieldSourcePin.ContainsInMethod(read?.Invoke(pin[0]) ?? "", pin[1], pin[2])) result.Add(Failure(pin[1], "missing production binding " + pin[2]));
            return result.ToArray();
        }
        private static StateFieldDiagnostic Failure(string name, string message) => new StateFieldDiagnostic(
            StateFieldDiagnosticCode.WireVocabularyMismatch, StateFieldManifest.CharacterCosmeticsPayloadId, name ?? "", message);
    }
}
