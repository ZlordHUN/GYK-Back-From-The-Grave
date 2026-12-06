using System;
using System.Collections.Generic;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// One field of a lane frame: its name, the kind of rule it takes and the
    /// discriminants (sub-types, prefixes or kinds) it is written for. No
    /// discriminant means the field is on the wire for every frame.
    /// F framing, P member value the host installs, H host-authored install,
    /// S sender session value, C container that splits into children.
    /// </summary>
    internal sealed class LaneField
    {
        internal LaneField(string name, char kind, params string[] keys)
        {
            Name = name;
            Kind = kind;
            Keys = keys ?? new string[0];
        }

        internal string Name { get; }
        internal char Kind { get; }
        internal string[] Keys { get; }
    }

    /// <summary>
    /// The independent, exact description of one wire frame that has no CLR
    /// record: every field, the kind of rule each takes, the discriminants each
    /// is written for, who may author each discriminant (the route), what
    /// decides its effect, and the method-local source pins that keep those
    /// statements true. A route is "AnyPeer" (any admitted peer authors it and
    /// every receiver applies it), "HostToClient" (only the lobby owner),
    /// "MemberToHost" (a member asks and the host decides) or "Refused". The
    /// manifest and this description are written separately and must agree.
    /// </summary>
    internal sealed class LaneVocabulary
    {
        private readonly string payloadId;
        private readonly StateFieldAnchor anchor;
        private readonly string conditionFormat;
        private readonly string[] keys;
        private readonly string[] routes;
        private readonly string[] validations;
        private readonly string[] effects;
        private readonly string[] peerRoutes;
        private readonly string[] hostInstallRoutes;
        private readonly LaneField[] fields;

        internal LaneVocabulary(
            string payloadId, StateFieldAnchor anchor, string conditionFormat,
            string[] keys, string[] routes, string[] validations, string[] effects,
            string[] peerRoutes, string[] hostInstallRoutes, LaneField[] fields,
            string[][] pins, string[][] counts, string[][] absent,
            string[][] filePins, string[] transportLines)
        {
            this.payloadId = payloadId;
            this.anchor = anchor;
            this.conditionFormat = conditionFormat;
            this.keys = keys;
            this.routes = routes;
            this.validations = validations;
            this.effects = effects ?? new string[0];
            this.peerRoutes = peerRoutes;
            this.hostInstallRoutes = hostInstallRoutes;
            this.fields = fields;
            Pins = pins;
            Counts = counts;
            Absent = absent;
            FilePins = filePins;
            TransportLines = transportLines;
        }

        /// <summary>Each pin is { file, method marker, token }.</summary>
        internal string[][] Pins { get; }

        /// <summary>Each count pin is { file, method marker, token, exact count }.</summary>
        internal string[][] Counts { get; }

        /// <summary>Each absence pin is { file, method marker, token... }.</summary>
        internal string[][] Absent { get; }

        /// <summary>Each file pin is { file, token }, matched with whitespace ignored.</summary>
        internal string[][] FilePins { get; }

        internal string[] TransportLines { get; }

        internal const string TransportFile = "Network/Steam/SteamP2PManager.cs";

        internal int KeyCount => keys.Length;
        internal string[] GetKeys() => (string[])keys.Clone();

        internal bool IsPayload(string payload) => string.Equals(
            payload?.Trim(), payloadId, StringComparison.OrdinalIgnoreCase);

        internal bool IsField(string name) => Find(name) != null;

        internal bool IsPeerEditField(string payload, string name, StateFieldAnchor anchorKind)
        {
            LaneField field = Find(name);
            return IsPayload(payload) && field != null && field.Kind == 'P' && anchorKind == anchor;
        }

        /// <summary>The route of one discriminant; every value past the table is refused.</summary>
        internal string RouteOf(string key)
        {
            int index = IndexOf(key);
            return index < 0 ? "Refused" : routes[index];
        }

        /// <summary>
        /// What decides the discriminant's effect: "host-authored", "host-validated"
        /// (a member asks and the host decides), "observed" (applied with no host
        /// decision) or "refused".
        /// </summary>
        internal string ValidationOf(string key)
        {
            int index = IndexOf(key);
            return index < 0 ? "refused" : validations[index];
        }

        /// <summary>What the host and a member do on receipt, where the lane records it; empty otherwise.</summary>
        internal string EffectOf(string key)
        {
            int index = IndexOf(key);
            return index < 0 || index >= effects.Length ? string.Empty : effects[index];
        }

        internal string[] GetFieldNames()
        {
            var names = new string[fields.Length];
            for (int i = 0; i < names.Length; i++) names[i] = fields[i].Name;
            return names;
        }

        internal char KindOf(string field) => Find(field)?.Kind ?? '\0';

        /// <summary>The discriminants a rule is written for; empty for a field on every frame.</summary>
        internal string[] GetKeys(string field) => (string[])(Find(field)?.Keys ?? new string[0]).Clone();

        internal string ConditionOf(string field)
        {
            LaneField spec = Find(field);
            return spec == null ? null : Condition(spec);
        }

        internal static void Describe(char kind, out StateOwnershipKind owner, out StateFieldLane lane,
            out StateFieldDisposition disposition)
        {
            switch (kind)
            {
                case 'P':
                    owner = StateOwnershipKind.Campaign; lane = StateFieldLane.AdmittedPeerWorldEdit;
                    disposition = StateFieldDisposition.InstallAdmittedPeerWorldEdit; break;
                case 'H':
                    owner = StateOwnershipKind.Campaign; lane = StateFieldLane.SharedCampaign;
                    disposition = StateFieldDisposition.InstallAuthoritative; break;
                case 'S':
                    owner = StateOwnershipKind.SessionRuntime; lane = StateFieldLane.SenderSessionRuntime;
                    disposition = StateFieldDisposition.InstallSenderSession; break;
                case 'C':
                    owner = StateOwnershipKind.ContextualSplit; lane = StateFieldLane.SharedCampaign;
                    disposition = StateFieldDisposition.RecurseIntoChildren; break;
                default:
                    owner = StateOwnershipKind.SessionRuntime; lane = StateFieldLane.Envelope;
                    disposition = StateFieldDisposition.ConsumeAsFraming; break;
            }
        }

        internal StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in rules ?? new StateFieldRule[0])
            {
                LaneField spec = r == null ? null : Find(r.FieldName);
                if (spec == null || !seen.Add(r.FieldName))
                { result.Add(Failure(r?.FieldName, "unknown or repeated frame field")); continue; }
                Describe(spec.Kind, out StateOwnershipKind owner, out StateFieldLane lane, out StateFieldDisposition disposition);
                bool installs = spec.Kind == 'P' || spec.Kind == 'H' || spec.Kind == 'S';
                if (r.Ownership != owner || r.Lane != lane || r.Disposition != disposition || !r.Serialized ||
                    r.AnchorKind != anchor || r.AnchorName != r.FieldName ||
                    r.SerializationCondition != Condition(spec) ||
                    string.IsNullOrEmpty(r.CaptureToken) || string.IsNullOrEmpty(r.CodecToken) ||
                    string.IsNullOrEmpty(r.CaptureFile) || string.IsNullOrEmpty(r.CodecFile) ||
                    installs != (!string.IsNullOrEmpty(r.InstallToken) && !string.IsNullOrEmpty(r.InstallFile)) ||
                    (!installs && (!string.IsNullOrEmpty(r.InstallToken) || !string.IsNullOrEmpty(r.InstallFile))))
                    result.Add(Failure(r.FieldName, "frame owner, lane, condition or source role drift"));
                // A field with no discriminant is on every frame, so every route must admit it.
                string[] written = spec.Keys.Length == 0 ? keys : spec.Keys;
                if (spec.Kind == 'P')
                    for (int i = 0; i < written.Length; i++)
                        if (!Contains(peerRoutes, RouteOf(written[i])))
                            result.Add(Failure(r.FieldName, "a member or peer value is installed only for a route that admits one"));
                if (spec.Kind == 'H')
                    for (int i = 0; i < written.Length; i++)
                        if (!Contains(hostInstallRoutes, RouteOf(written[i])))
                            result.Add(Failure(r.FieldName, "a host-authored install is written only for a host-to-client route"));
            }
            foreach (LaneField spec in fields)
                if (!seen.Contains(spec.Name))
                    result.Add(Failure(spec.Name, "the pinned frame requires this field"));
            return result.ToArray();
        }

        internal StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read)
        {
            var result = new List<StateFieldDiagnostic>();
            var cache = new Dictionary<string, string>(StringComparer.Ordinal);
            Func<string, string> source = file =>
            {
                if (!cache.TryGetValue(file, out string text)) cache[file] = text = read?.Invoke(file) ?? "";
                return text;
            };
            foreach (string[] pin in Pins)
                if (!LaneSourcePins.ContainsInMethod(source(pin[0]), pin[1], pin[2]))
                    result.Add(Failure(pin[1], "missing method-local guard " + pin[2]));
            foreach (string[] count in Counts)
                if (LaneSourcePins.CountInMethod(source(count[0]), count[1], count[2]) != int.Parse(count[3]))
                    result.Add(Failure(count[1], "the method no longer holds exactly " + count[3] + " of " + count[2]));
            foreach (string[] absent in Absent)
                for (int i = 2; i < absent.Length; i++)
                    if (!LaneSourcePins.AbsentFromMethod(source(absent[0]), absent[1], absent[i]))
                        result.Add(Failure(absent[1], "the method gained or lost " + absent[i]));
            foreach (string[] file in FilePins)
                if (!LaneSourcePins.ContainsInFile(source(file[0]), file[1]))
                    result.Add(Failure(file[0], "missing declaration " + file[1]));
            string transport = source(TransportFile);
            foreach (string line in TransportLines)
                if (transport.IndexOf(line, StringComparison.Ordinal) < 0)
                    result.Add(Failure("transport", "missing transport line " + line));
            return result.ToArray();
        }

        private string Condition(LaneField spec)
        {
            if (spec.Keys.Length == 0 || conditionFormat == null) return "Always";
            var parts = new string[spec.Keys.Length];
            for (int i = 0; i < parts.Length; i++) parts[i] = conditionFormat.Replace("{}", spec.Keys[i]);
            return string.Join(" || ", parts);
        }

        private LaneField Find(string name)
        {
            for (int i = 0; i < fields.Length; i++)
                if (string.Equals(fields[i].Name, name, StringComparison.Ordinal)) return fields[i];
            return null;
        }

        private int IndexOf(string key)
        {
            for (int i = 0; i < keys.Length; i++)
                if (string.Equals(keys[i], key, StringComparison.Ordinal)) return i;
            return -1;
        }

        private static bool Contains(string[] values, string value)
        {
            for (int i = 0; i < values.Length; i++)
                if (string.Equals(values[i], value, StringComparison.Ordinal)) return true;
            return false;
        }

        private StateFieldDiagnostic Failure(string name, string message) => new StateFieldDiagnostic(
            StateFieldDiagnosticCode.WireVocabularyMismatch, payloadId, name ?? "", message);
    }

    /// <summary>
    /// Method-local source containment with whitespace ignored, so a pin
    /// survives re-indentation and line breaks but not a change of text. A
    /// method is the text from the first occurrence of its marker to the brace
    /// that closes the first block after it.
    /// </summary>
    internal static class LaneSourcePins
    {
        internal static string Strip(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var builder = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
                if (!char.IsWhiteSpace(text[i])) builder.Append(text[i]);
            return builder.ToString();
        }

        /// <summary>The method text, or null when the marker or its block is missing.</summary>
        internal static string MethodText(string source, string marker)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(marker)) return null;
            int start = source.IndexOf(marker, StringComparison.Ordinal);
            int open = start < 0 ? -1 : source.IndexOf('{', start);
            if (open < 0) return null;
            int depth = 0;
            for (int i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0) return source.Substring(start, i - start + 1);
            }
            return null;
        }

        internal static bool ContainsInMethod(string source, string marker, string token)
        {
            string body = MethodText(source, marker);
            return body != null && Strip(body).IndexOf(Strip(token), StringComparison.Ordinal) >= 0;
        }

        /// <summary>The number of occurrences of the token in the method, or -1 when the method is missing.</summary>
        internal static int CountInMethod(string source, string marker, string token)
        {
            string body = MethodText(source, marker);
            if (body == null) return -1;
            string haystack = Strip(body), needle = Strip(token);
            if (needle.Length == 0) return -1;
            int count = 0;
            for (int at = haystack.IndexOf(needle, StringComparison.Ordinal); at >= 0;
                at = haystack.IndexOf(needle, at + needle.Length, StringComparison.Ordinal)) count++;
            return count;
        }

        /// <summary>True when the method exists and does not hold the token.</summary>
        internal static bool AbsentFromMethod(string source, string marker, string token)
        {
            string body = MethodText(source, marker);
            return body != null && Strip(body).IndexOf(Strip(token), StringComparison.Ordinal) < 0;
        }

        internal static bool ContainsInFile(string source, string token) =>
            !string.IsNullOrEmpty(source) && Strip(source).IndexOf(Strip(token), StringComparison.Ordinal) >= 0;
    }
}
