using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    // A closed, allocation-bounded walk of the original SmartSerializer stream.
    // The caller supplies schemas and a header/string profile that were checked
    // against code-owned native round-trip probes. This parser never creates a
    // game object and never calls the native decoder.
    internal static class NativeSaveBinaryPreflight
    {
        internal const int HeaderBytes = 80;
        // SmartSerializer's installed writer places its signed Int32 header
        // version at byte 16. This is framing metadata; it does not identify
        // the age or provenance of a GameSave.
        internal const int SerializerHeaderVersionOffset = 16;
        internal const int MaxBytes = 128 * 1024 * 1024;
        internal const int MaxDepth = 64;
        internal const int MaxNodes = 2 * 1024 * 1024;
        internal const int MaxFields = 1024 * 1024;
        internal const int MaxCollectionItems = 262144;
        internal const int MaxTotalCollectionItems = 1024 * 1024;
        internal const int MaxStringEntries = 1024 * 1024;
        internal const int MaxStringUnits = 4 * 1024 * 1024;
        internal const long MaxTotalStringUnits = 64L * 1024 * 1024;
        internal const int MaxEmbeddedValidationCalls = 524288;
        // The 4,096-call cap refused a genuine fresh-host H2 map before its
        // existing-save native tail: 3,595 admitted `_wgos` rows each carried
        // exactly the two validator-bearing strings `anim_state_json` and
        // `cur_astar_path`, which needs 7,190 calls. The admitted map row bound
        // is 131,072, so twice that bound covers the measured per-row pattern and
        // twice again leaves one `item_data` and one nested item
        // `_serialized_data` call per admitted row: 4 * 131,072 = 524,288.
        // `MaxEmbeddedValidationCharacters` remains the parse-work bound; this
        // call bound only limits per-reference overhead and stays finite.
        internal const long MaxEmbeddedValidationCharacters = 16L * 1024 * 1024;
        // Refusal diagnostics are code-owned names, offsets and tag numbers.
        // They never include input text, so one bounded suffix can identify the
        // exact refusal branch without leaking personal payload bytes.
        internal const int MaxDiagnosticPathSegments = 96;
        internal const int MaxDiagnosticPathCharacters = 200;
        internal const int MaxDiagnosticSegmentCharacters = 48;
        // The most root members `TryReadRootMemberDigests` reports. A root with
        // more is refused by that reader only; the plain walk is unchanged.
        internal const int MaxRootMemberDigests = 64;
        // The hash-domain tag that opens the SHA-256 preimage of every digest
        // `TryReadRootMemberDigests` returns. Nothing parses it; a change to what
        // the preimage holds has to change the tag.
        private const string RootMemberDigestTag =
            "GraveyardKeeperCoop.NativeSaveRootMember.v1\0";

        internal enum Kind : byte
        {
            Boolean,
            Int32,
            Int64,
            Single,
            Double,
            Byte,
            Character,
            String,
            Enum32,
            Enum64,
            Vector2,
            Vector3,
            Quaternion,
            NullOnlyReference,
            UnityObjectNull,
            // Present only in a Unity JSON shape: the field is classified as
            // absent from Unity's JSON writer, so omission is admitted and any
            // present value is refused. It never appears in a binary shape.
            JsonOmitted,
            Record,
            List,
            Array,
            ByteArray,
            Json
        }

        internal enum TextLayout : byte
        {
            Utf8ByteLength,
            Utf8Utf16UnitLength,
            Utf16LittleEndianUnits
        }

        internal enum CharacterLayout : byte
        {
            SingleByte,
            Utf8SingleBmp,
            Utf16LittleEndianUnit
        }

        internal enum EnumEncoding : byte
        {
            Scalar,
            NativeValueRecord
        }

        internal sealed class StringProfile
        {
            internal StringProfile()
            {
                TableXorLowCharacters = false;
                RawXorLowCharacters = false;
                CharacterLayout = CharacterLayout.SingleByte;
                XorCharacter = false;
            }

            internal TextLayout TableLayout;
            internal TextLayout RawLayout;
            internal bool TableXorLowCharacters;
            internal bool RawXorLowCharacters;
            internal CharacterLayout CharacterLayout;
            internal bool XorCharacter;
        }

        internal sealed class TypeShape
        {
            internal string Name;
            internal readonly Dictionary<int, FieldShape> Fields =
                new Dictionary<int, FieldShape>();
            internal readonly HashSet<int> OptionalHashes = new HashSet<int>();

            internal bool TryAddField(FieldShape field)
            {
                if (field == null || string.IsNullOrEmpty(field.Name) ||
                    field.Hash != StableHash(field.Name) || Fields.ContainsKey(field.Hash))
                    return false;
                Fields.Add(field.Hash, field);
                return true;
            }
        }

        internal sealed class FieldShape
        {
            internal FieldShape()
            {
                EnumType = null;
                ValidateText = null;
            }

            internal string Name;
            internal int Hash;
            internal Kind Kind;
            internal Type EnumType;
            internal TypeShape Record;
            internal FieldShape Element;
            internal Func<string, bool> ValidateText;
            internal int MaximumItems = MaxCollectionItems;
            internal bool AllowNull = true;
            internal bool AllowJson;
            internal TypeShape JsonObject;

            // Admits a NaN payload for a Single field and nothing else: every
            // other non-finite value stays refused. Only the profile builder
            // sets this, and only for the one exact native field whose vanilla
            // writer stores NaN (LogicData._next_execution_time); element and
            // look-alike fields keep the finite-only grammar.
            internal bool AllowNaN = false;
        }

        internal sealed class Profile
        {
            internal Profile() { Enums = EnumEncoding.Scalar; }

            internal byte[] HeaderToken;
            internal StringProfile Strings;
            internal TypeShape Root;
            internal EnumEncoding Enums;
        }

        internal sealed class ProbeObservation
        {
            internal string[] TableStrings;
            internal readonly List<string> RawStrings = new List<string>();
            internal readonly List<char> Characters = new List<char>();
        }

        private sealed class Budget
        {
            internal struct PathSegment
            {
                internal string Name;
                internal int Index;
                internal bool IsIndex;
            }

            internal int Nodes;
            internal int Fields;
            internal int Collections;
            internal int StringEntries;
            internal long StringUnits;
            internal int EmbeddedValidationCalls;
            internal long EmbeddedValidationCharacters;

            internal readonly List<PathSegment> PathSegments = new List<PathSegment>();
            internal string FailureBound;
            internal long FailureOffset;
            internal string FailureExpected;
            internal Kind FailureExpectedKind;
            internal bool HasFailureExpectedKind;
            internal int FailureTag = -1;
            internal string FailureStage;
            internal string CurrentStage;
            internal long CurrentStageOffset;
            private Kind valueExpectedKind;
            private string valueExpectedText;
            private bool hasValueExpectedKind;
            private long valueOffset = -1;
            private int valueTag = -1;

            internal void BeginStage(string stage, long position)
            {
                CurrentStage = stage;
                CurrentStageOffset = position;
            }

            internal bool EnterField(string segment)
            {
                if (PathSegments.Count >= MaxDiagnosticPathSegments) return false;
                PathSegments.Add(new PathSegment
                {
                    Name = string.IsNullOrEmpty(segment) ? "?" : segment
                });
                return true;
            }

            internal bool EnterIndex(int index)
            {
                if (PathSegments.Count >= MaxDiagnosticPathSegments) return false;
                PathSegments.Add(new PathSegment { Index = index, IsIndex = true });
                return true;
            }

            internal void Leave(bool entered)
            {
                if (entered && PathSegments.Count > 0)
                    PathSegments.RemoveAt(PathSegments.Count - 1);
            }

            internal void NoteExpected(Kind kind, long position)
            {
                hasValueExpectedKind = true;
                valueExpectedKind = kind;
                valueExpectedText = null;
                valueOffset = position;
                valueTag = -1;
            }

            internal void NoteExpected(string expected, long position)
            {
                hasValueExpectedKind = false;
                valueExpectedText = expected;
                valueOffset = position;
                valueTag = -1;
            }

            internal void NoteTag(long offset, byte tag)
            {
                valueOffset = offset;
                valueTag = tag;
            }

            internal void FailValue(long position, string bound)
            {
                if (FailureBound != null) return;
                FailureBound = bound;
                FailureOffset = valueOffset >= 0 ? valueOffset : position;
                FailureExpectedKind = valueExpectedKind;
                HasFailureExpectedKind = hasValueExpectedKind;
                FailureExpected = valueExpectedText;
                FailureTag = valueTag;
            }

            internal void FailRecord(long position, string bound, string expected)
            {
                if (FailureBound != null) return;
                FailureBound = bound;
                FailureOffset = position;
                FailureExpected = expected;
                HasFailureExpectedKind = false;
                FailureTag = -1;
            }

            internal void FailStage(long position, string stage, string bound)
            {
                if (FailureBound != null) return;
                FailureBound = bound;
                FailureOffset = position;
                FailureExpected = "framing";
                FailureTag = -1;
                FailureStage = stage;
            }
        }

        // The optional observer of the root record of one walk. It only records
        // and never changes what the walk reads or refuses: for each root member
        // in file order it keeps the profile's field name, the member's byte span
        // (its four-byte field hash through the end of its value) and the distinct
        // string-table indices referenced anywhere inside that span; for the
        // table it keeps where each entry starts. Members past
        // `MaxRootMemberDigests` are counted but not recorded.
        private sealed class RootMemberObserver
        {
            internal struct Member
            {
                internal string Name;
                internal int Start;
                internal int End;
                internal int[] TableIndices;
            }

            internal readonly List<Member> Members = new List<Member>();
            // The offset of every table entry's unit count, then the table end.
            internal int[] TableEntryOffsets;
            internal bool TooManyMembers;

            private readonly List<int> openIndices = new List<int>();
            private bool[] referenced;
            private string openName;
            private int openStart;
            private bool open;

            internal void BeginTable(int count)
            {
                TableEntryOffsets = new int[count + 1];
                referenced = new bool[count];
            }

            internal void BeginMember(string name, long start)
            {
                open = Members.Count < MaxRootMemberDigests;
                if (!open)
                {
                    TooManyMembers = true;
                    return;
                }
                openName = name ?? string.Empty;
                openStart = (int)start;
            }

            // The caller has already checked the index against the table.
            internal void NoteTableReference(int index)
            {
                if (!open || referenced[index]) return;
                referenced[index] = true;
                openIndices.Add(index);
            }

            internal void EndMember(long end)
            {
                if (!open) return;
                open = false;
                int[] indices = openIndices.ToArray();
                openIndices.Clear();
                Array.Sort(indices);
                for (int i = 0; i < indices.Length; i++) referenced[indices[i]] = false;
                Members.Add(new Member
                {
                    Name = openName,
                    Start = openStart,
                    End = (int)end,
                    TableIndices = indices
                });
            }
        }

        internal static bool TryValidate(byte[] data, Profile profile, out string error)
            => TryValidateCore(data, profile, null, null, null, out error);

        internal static bool TryValidateProbe(byte[] data, Profile profile,
            out ProbeObservation observation, out string error)
        {
            observation = new ProbeObservation();
            if (TryValidateCore(data, profile, observation, null, null, out error))
                return true;
            observation = null;
            return false;
        }

        internal static bool TryReadRootInt32Field(byte[] data, Profile profile,
            string fieldName, out int value, out string error)
        {
            value = 0;
            error = "native save root integer field is absent or unsupported";
            if (string.IsNullOrEmpty(fieldName)) return false;
            var values = new Dictionary<string, int>(StringComparer.Ordinal);
            if (!TryValidateCore(data, profile, null, values, null, out error)) return false;
            if (!values.TryGetValue(fieldName, out value))
            {
                error = "native save root integer field is missing or has the wrong type";
                return false;
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Walks the whole frame exactly as <see cref="TryValidate"/> does and, only
        /// when that walk admits it, returns one SHA-256 per root member in the
        /// order the members stand in the file, keyed by the profile's field name.
        /// It refuses, with the same message, every frame the plain walk refuses,
        /// and it also refuses an admitted root with more than
        /// <see cref="MaxRootMemberDigests"/> members. It creates no game object,
        /// calls no serializer and never writes to <paramref name="data"/>.
        /// <para>
        /// The preimage of a member's digest is, in this order: the hash-domain
        /// tag; the length and UTF-8 bytes of the field name; the length and the
        /// exact bytes of the member (its four-byte field hash through the end of
        /// its value); the number of distinct string-table entries referenced
        /// anywhere inside the member; and for each of them, in ascending index
        /// order, the index and the SHA-256 of the entry's exact bytes (its unit
        /// count and encoded text). Lengths, counts and indices are four-byte
        /// little-endian. No file offset is hashed, so a member's digest does not
        /// depend on where the member stands. Each referenced entry is hashed once
        /// per call, so the hashing work is linear in the input.
        /// </para>
        /// <para>
        /// The digests describe the admitted bytes and nothing else: they carry no
        /// owner, session or load lifetime and grant no authority.
        /// </para>
        /// </summary>
        internal static bool TryReadRootMemberDigests(byte[] data, Profile profile,
            out IReadOnlyList<KeyValuePair<string, byte[]>> members, out string error)
        {
            members = null;
            var observer = new RootMemberObserver();
            if (!TryValidateCore(data, profile, null, null, observer, out error))
                return false;
            try
            {
                members = ComputeRootMemberDigests(data, observer).AsReadOnly();
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                members = null;
                error = "native save root-member digests could not be computed";
                return false;
            }
        }

        /// <summary>
        /// Walks one complete frame under the closed serializer profile and, on
        /// that same admitted input, returns its physical root-member digests and
        /// the signed little-endian serializer header version. The header value
        /// is not a save-age or legacy-provenance signal. This intentionally
        /// exposes no parser for arbitrary, unvalidated byte arrays.
        /// </summary>
        internal static bool TryReadVerifiedHeaderVersionAndRootMemberDigests(
            byte[] data, Profile profile,
            out int serializerHeaderVersion,
            out IReadOnlyList<KeyValuePair<string, byte[]>> members,
            out string error)
        {
            serializerHeaderVersion = 0;
            members = null;
            var observer = new RootMemberObserver();
            if (!TryValidateCore(data, profile, null, null, observer, out error))
                return false;
            try
            {
                int offset = SerializerHeaderVersionOffset;
                serializerHeaderVersion = unchecked(
                    data[offset] |
                    (data[offset + 1] << 8) |
                    (data[offset + 2] << 16) |
                    (data[offset + 3] << 24));
                members = ComputeRootMemberDigests(data, observer).AsReadOnly();
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                serializerHeaderVersion = 0;
                members = null;
                error = "native save verified frame metadata could not be read";
                return false;
            }
        }

        /// <summary>
        /// Performs one strict frame walk while returning both the root-member
        /// digests and one root Int32 field. This is used by exact local
        /// checkpoint admission so the world seed and v4 digest evidence come
        /// from the same validated bytes without a second scanner pass.
        /// </summary>
        internal static bool TryReadRootMemberDigestsAndRootInt32Field(byte[] data,
            Profile profile, string fieldName,
            out IReadOnlyList<KeyValuePair<string, byte[]>> members,
            out int value, out string error)
        {
            members = null;
            value = 0;
            error = "native save root integer field is absent or unsupported";
            if (string.IsNullOrEmpty(fieldName)) return false;

            var values = new Dictionary<string, int>(StringComparer.Ordinal);
            var observer = new RootMemberObserver();
            if (!TryValidateCore(data, profile, null, values, observer, out error))
                return false;
            if (!values.TryGetValue(fieldName, out value))
            {
                error = "native save root integer field is missing or has the wrong type";
                return false;
            }

            try
            {
                members = ComputeRootMemberDigests(data, observer).AsReadOnly();
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                members = null;
                error = "native save root-member digests could not be computed";
                return false;
            }
        }

        private static List<KeyValuePair<string, byte[]>> ComputeRootMemberDigests(
            byte[] data, RootMemberObserver observer)
        {
            byte[] tag = Encoding.ASCII.GetBytes(RootMemberDigestTag);
            int[] entryOffsets = observer.TableEntryOffsets;
            var entryDigests = new byte[entryOffsets.Length - 1][];
            var word = new byte[sizeof(int)];
            var digests = new List<KeyValuePair<string, byte[]>>(observer.Members.Count);
            using (SHA256 entryHash = SHA256.Create())
            {
                foreach (RootMemberObserver.Member member in observer.Members)
                {
                    byte[] name = new UTF8Encoding(false, true).GetBytes(member.Name);
                    using (SHA256 sha = SHA256.Create())
                    {
                        sha.TransformBlock(tag, 0, tag.Length, null, 0);
                        HashInt32(sha, word, name.Length);
                        sha.TransformBlock(name, 0, name.Length, null, 0);
                        HashInt32(sha, word, member.End - member.Start);
                        sha.TransformBlock(data, member.Start, member.End - member.Start,
                            null, 0);
                        HashInt32(sha, word, member.TableIndices.Length);
                        foreach (int index in member.TableIndices)
                        {
                            if (entryDigests[index] == null)
                                entryDigests[index] = entryHash.ComputeHash(data,
                                    entryOffsets[index],
                                    entryOffsets[index + 1] - entryOffsets[index]);
                            HashInt32(sha, word, index);
                            sha.TransformBlock(entryDigests[index], 0,
                                entryDigests[index].Length, null, 0);
                        }
                        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                        digests.Add(new KeyValuePair<string, byte[]>(member.Name,
                            (byte[])sha.Hash.Clone()));
                    }
                }
            }
            return digests;
        }

        private static void HashInt32(SHA256 sha, byte[] word, int value)
        {
            word[0] = (byte)value;
            word[1] = (byte)(value >> 8);
            word[2] = (byte)(value >> 16);
            word[3] = (byte)(value >> 24);
            sha.TransformBlock(word, 0, word.Length, null, 0);
        }

        private static bool TryValidateCore(byte[] data, Profile profile,
            ProbeObservation observation, Dictionary<string, int> rootInt32Values,
            RootMemberObserver members, out string error)
        {
            error = "native save binary has no admitted closed profile";
            if (data == null || profile == null || profile.Root == null ||
                profile.HeaderToken == null || profile.HeaderToken.Length != HeaderBytes - 8 ||
                profile.Strings == null || data.Length < HeaderBytes + sizeof(int) ||
                data.Length > MaxBytes ||
                !Enum.IsDefined(typeof(EnumEncoding), profile.Enums) ||
                !Enum.IsDefined(typeof(TextLayout), profile.Strings.TableLayout) ||
                !Enum.IsDefined(typeof(TextLayout), profile.Strings.RawLayout) ||
                !Enum.IsDefined(typeof(CharacterLayout), profile.Strings.CharacterLayout))
            {
                error = "native save binary is absent or outside its bounded profile";
                return false;
            }

            var budget = new Budget();
            budget.BeginStage("header", 0);
            try
            {
                using (var stream = new MemoryStream(data, writable: false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
                {
                    long tableOffset = reader.ReadInt64();
                    if (tableOffset < HeaderBytes || tableOffset > data.Length - sizeof(int))
                    {
                        error = "native save string-table offset is outside the input";
                        budget.FailStage(0, "header", "table-offset");
                        AppendDiagnostic(budget, profile.Root, ref error);
                        return false;
                    }
                    for (int i = 0; i < profile.HeaderToken.Length; i++)
                    {
                        if (data[8 + i] != profile.HeaderToken[i])
                        {
                            error = "native save header token differs from the admitted probe profile";
                            budget.FailStage(8 + i, "header", "header-token");
                            AppendDiagnostic(budget, profile.Root, ref error);
                            return false;
                        }
                    }

                    budget.BeginStage("string-table", tableOffset);
                    string[] table;
                    if (!TryReadStringTable(reader, tableOffset, profile.Strings, budget,
                            members, out table, out error))
                    {
                        budget.FailStage(stream.Position, "string-table", "string-table");
                        AppendDiagnostic(budget, profile.Root, ref error);
                        return false;
                    }
                    if (observation != null) observation.TableStrings = table;

                    budget.BeginStage("root", HeaderBytes);
                    stream.Position = HeaderBytes;
                    if (!TryReadRecord(reader, tableOffset, profile.Root, table,
                            profile.Strings, profile.Enums, budget, 0, observation,
                            rootInt32Values, members, out error))
                    {
                        AppendDiagnostic(budget, profile.Root, ref error);
                        return false;
                    }
                    if (stream.Position != tableOffset)
                    {
                        error = "native save root has trailing or unclassified bytes";
                        budget.FailStage(stream.Position, "root", "trailing-root");
                        AppendDiagnostic(budget, profile.Root, ref error);
                        return false;
                    }
                    // Checked last, so a frame the plain walk refuses keeps the
                    // plain walk's refusal when the observer is attached.
                    if (members != null && members.TooManyMembers)
                    {
                        error = "native save root has more members than the root-member digest bound";
                        budget.FailRecord(HeaderBytes, "root-member-count",
                            "record:" + profile.Root.Name);
                        AppendDiagnostic(budget, profile.Root, ref error);
                        return false;
                    }

                    stream.Position = data.Length;
                    return true;
                }
            }
            catch (Exception)
            {
                error = "native save binary framing is truncated or malformed";
                if (budget.FailureBound == null)
                    budget.FailStage(budget.CurrentStageOffset,
                        string.IsNullOrEmpty(budget.CurrentStage) ? "profile" : budget.CurrentStage,
                        "framing");
                AppendDiagnostic(budget, profile.Root, ref error);
                return false;
            }
        }

        private static bool TryReadStringTable(BinaryReader reader, long tableOffset,
            StringProfile profile, Budget budget, RootMemberObserver members,
            out string[] strings, out string error)
        {
            strings = null;
            error = "native save string table is malformed or exceeds its bounds";
            Stream stream = reader.BaseStream;
            stream.Position = tableOffset;
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxStringEntries)
                return false;

            var values = new string[count];
            if (members != null) members.BeginTable(count);
            long aggregate = 0;
            for (int i = 0; i < count; i++)
            {
                if (++budget.StringEntries > MaxStringEntries)
                    return false;
                if (members != null) members.TableEntryOffsets[i] = (int)stream.Position;
                int units = reader.ReadInt32();
                if (units == -1)
                {
                    values[i] = null;
                    continue;
                }
                if (units < 0 || units > MaxStringUnits ||
                    (aggregate += units) > MaxTotalStringUnits ||
                    stream.Position > stream.Length)
                    return false;

                if (!TryReadText(reader, units, profile.TableLayout,
                        profile.TableXorLowCharacters, out values[i]))
                    return false;
                if (values[i] == null ||
                    (profile.TableLayout != TextLayout.Utf8ByteLength && values[i].Length != units))
                    return false;
            }

            if (stream.Position != stream.Length)
                return false;
            if (members != null) members.TableEntryOffsets[count] = (int)stream.Position;
            budget.StringUnits += aggregate;
            if (budget.StringUnits > MaxTotalStringUnits)
                return false;
            strings = values;
            error = string.Empty;
            return true;
        }

        private static bool TryReadRecord(BinaryReader reader, long limit,
            TypeShape shape, string[] strings, StringProfile textProfile,
            EnumEncoding enumEncoding, Budget budget, int depth,
            ProbeObservation observation,
            Dictionary<string, int> rootInt32Values, RootMemberObserver members,
            out string error)
        {
            error = "native save record exceeds its closed schema or bounds";
            long recordOffset = reader.BaseStream.Position;
            if (shape == null) return FailRecord(budget, recordOffset, "shape", "record");
            if (depth > MaxDepth)
                return FailRecord(budget, recordOffset, "depth", "record:" + shape.Name);
            if (++budget.Nodes > MaxNodes)
                return FailRecord(budget, recordOffset, "nodes", "record:" + shape.Name);
            if (reader.BaseStream.Position > limit - sizeof(int))
                return FailRecord(budget, reader.BaseStream.Position, "record-limit",
                    "record:" + shape.Name);

            int count = reader.ReadInt32();
            if (count < 0 || count > shape.Fields.Count ||
                (budget.Fields += count) > MaxFields)
                return FailRecord(budget, recordOffset, "record-count",
                    "record:" + shape.Name);

            var seen = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                if (reader.BaseStream.Position > limit - sizeof(int))
                    return FailRecord(budget, reader.BaseStream.Position, "record-limit",
                        "record:" + shape.Name);
                long hashOffset = reader.BaseStream.Position;
                int hash = reader.ReadInt32();
                if (!seen.Add(hash))
                {
                    budget.FailRecord(hashOffset, "duplicate-field",
                        "record:" + shape.Name);
                    if (string.IsNullOrEmpty(error))
                        error = "native save record contains a duplicate or unknown field";
                    return false;
                }
                if (!shape.Fields.TryGetValue(hash, out FieldShape field))
                {
                    budget.FailRecord(hashOffset, "unknown-field",
                        "record:" + shape.Name);
                    if (string.IsNullOrEmpty(error))
                        error = "native save record contains a duplicate or unknown field";
                    return false;
                }
                bool entered = budget.EnterField(field.Name);
                if (depth == 0 && members != null)
                    members.BeginMember(field.Name, hashOffset);
                if (!TryReadValue(reader, limit, field, strings, textProfile,
                        enumEncoding, budget, depth + 1, observation, rootInt32Values,
                        members,
                        depth == 0 && rootInt32Values != null && field.Kind == Kind.Int32,
                        out int int32Value, out error))
                {
                    budget.FailValue(reader.BaseStream.Position, "value");
                    if (string.IsNullOrEmpty(error))
                        error = "native save record contains a duplicate or unknown field";
                    return false;
                }
                budget.Leave(entered);
                if (depth == 0 && members != null)
                    members.EndMember(reader.BaseStream.Position);
                if (depth == 0 && rootInt32Values != null && field.Kind == Kind.Int32)
                    rootInt32Values[field.Name] = int32Value;
            }

            foreach (int hash in shape.Fields.Keys)
            {
                if (!seen.Contains(hash) && !shape.OptionalHashes.Contains(hash))
                {
                    budget.FailRecord(reader.BaseStream.Position, "missing-field",
                        "record:" + shape.Name);
                    error = "native save record omits a required field";
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }

        private static bool TryReadValue(BinaryReader reader, long limit,
            FieldShape field, string[] strings, StringProfile textProfile,
            EnumEncoding enumEncoding, Budget budget, int depth,
            ProbeObservation observation,
            Dictionary<string, int> rootInt32Values, RootMemberObserver members,
            bool captureInt32, out int int32Value, out string error)
        {
            int32Value = 0;
            error = "native save value has the wrong tagged type or exceeds its bounds";
            long position = reader.BaseStream.Position;
            if (field == null)
            {
                budget.NoteExpected("value", position);
                return FailValue(budget, position, "field");
            }
            // Refresh the diagnostic context before any bounds check so an
            // early refusal cannot inherit a previous sibling's kind/tag.
            budget.NoteExpected(field.Kind, position);
            if (depth > MaxDepth) return FailValue(budget, position, "depth");
            if (++budget.Nodes > MaxNodes) return FailValue(budget, position, "nodes");
            if (position >= limit) return FailValue(budget, position, "value-limit");

            byte tag = reader.ReadByte();
            budget.NoteTag(position, tag);
            if (tag == 0)
            {
                if (field.AllowNull && IsReferenceKind(field.Kind, field.Element))
                    return true;
                return FailValue(budget, position, "null-token");
            }

            switch (field.Kind)
            {
                case Kind.Boolean:
                    if (tag == 1 || tag == 2) return true;
                    return FailValue(budget, position, "value");
                case Kind.Int32:
                    if (tag == 16 || tag == 17)
                    {
                        int32Value = tag == 16 ? 0 : 1;
                        return true;
                    }
                    if (tag != 3) return FailValue(budget, position, "value");
                    if (reader.BaseStream.Position > limit - sizeof(int))
                        return FailValue(budget, position, "value-limit");
                    int32Value = reader.ReadInt32();
                    return reader.BaseStream.Position <= limit ||
                        FailValue(budget, position, "value-limit");
                case Kind.Enum32:
                    if (enumEncoding == EnumEncoding.NativeValueRecord)
                        return TryReadEnumValueRecord(reader, limit, field,
                            tag, budget, depth + 1) ||
                            FailValue(budget, position, "enum-value");
                    if (tag == 16 || tag == 17)
                        return (field.EnumType == null ||
                            Enum.IsDefined(field.EnumType, tag == 16 ? 0 : 1)) ||
                            FailValue(budget, position, "enum-value");
                    if (tag != 3) return FailValue(budget, position, "value");
                    if (reader.BaseStream.Position > limit - sizeof(int))
                        return FailValue(budget, position, "value-limit");
                    int enum32 = reader.ReadInt32();
                    return (reader.BaseStream.Position <= limit &&
                        (field.EnumType == null || Enum.IsDefined(field.EnumType, enum32))) ||
                        FailValue(budget, position, "enum-value");
                case Kind.Int64:
                    if (tag == 16 || tag == 17) return FailValue(budget, position, "value");
                    if (tag != 4) return FailValue(budget, position, "value");
                    if (reader.BaseStream.Position > limit - sizeof(long))
                        return FailValue(budget, position, "value-limit");
                    reader.ReadInt64();
                    return reader.BaseStream.Position <= limit ||
                        FailValue(budget, position, "value-limit");
                case Kind.Enum64:
                    if (enumEncoding == EnumEncoding.NativeValueRecord)
                        return TryReadEnumValueRecord(reader, limit, field,
                            tag, budget, depth + 1) ||
                            FailValue(budget, position, "enum-value");
                    if (tag == 16 || tag == 17)
                        return (field.EnumType == null ||
                            Enum.IsDefined(field.EnumType, tag == 16 ? (object)0L : 1L)) ||
                            FailValue(budget, position, "enum-value");
                    if (tag != 4) return FailValue(budget, position, "value");
                    if (reader.BaseStream.Position > limit - sizeof(long))
                        return FailValue(budget, position, "value-limit");
                    long enum64 = reader.ReadInt64();
                    return (reader.BaseStream.Position <= limit &&
                        (field.EnumType == null || Enum.IsDefined(field.EnumType, enum64))) ||
                        FailValue(budget, position, "enum-value");
                case Kind.Single:
                    if (tag == 18 || tag == 19) return true;
                    if (tag != 5) return FailValue(budget, position, "value");
                    if (reader.BaseStream.Position > limit - sizeof(float))
                        return FailValue(budget, position, "value-limit");
                    float single = reader.ReadSingle();
                    if (reader.BaseStream.Position > limit)
                        return FailValue(budget, position, "value-limit");
                    if (float.IsNaN(single))
                        return field.AllowNaN ||
                            FailValue(budget, position, "non-finite-float");
                    return !float.IsInfinity(single) ||
                        FailValue(budget, position, "non-finite-float");
                case Kind.Double:
                    if (tag != 6) return FailValue(budget, position, "value");
                    if (reader.BaseStream.Position > limit - sizeof(double))
                        return FailValue(budget, position, "value-limit");
                    double number = reader.ReadDouble();
                    if (reader.BaseStream.Position > limit)
                        return FailValue(budget, position, "value-limit");
                    return (!double.IsNaN(number) && !double.IsInfinity(number)) ||
                        FailValue(budget, position, "non-finite-float");
                case Kind.Byte:
                    if (tag != 7) return FailValue(budget, position, "value");
                    if (reader.BaseStream.Position >= limit)
                        return FailValue(budget, position, "value-limit");
                    reader.ReadByte();
                    return reader.BaseStream.Position <= limit ||
                        FailValue(budget, position, "value-limit");
                case Kind.Vector2:
                    return TryReadVector(reader, limit, tag, 2, false) ||
                        FailValue(budget, position, "vector");
                case Kind.Vector3:
                    return TryReadVector(reader, limit, tag, 3, false) ||
                        FailValue(budget, position, "vector");
                case Kind.Quaternion:
                    return TryReadVector(reader, limit, tag, 4, true) ||
                        FailValue(budget, position, "vector");
                case Kind.Character:
                    if (tag != 8) return FailValue(budget, position, "value");
                    if (!TryReadCharacter(reader, limit, textProfile,
                            out char character))
                        return FailValue(budget, position, "character");
                    if (textProfile.XorCharacter && character <= 255 &&
                        character != '\0' && character != 'm')
                        character = (char)(character ^ 0x6d);
                    if (observation != null) observation.Characters.Add(character);
                    return reader.BaseStream.Position <= limit ||
                        FailValue(budget, position, "value-limit");
                case Kind.String:
                    if (tag == 11)
                        return TryValidateEmbeddedText(field, string.Empty, budget,
                                out string emptyTextBound) ||
                            FailValue(budget, position, emptyTextBound);
                    if (tag == 10)
                    {
                        if (reader.BaseStream.Position > limit - sizeof(int))
                            return FailValue(budget, position, "value-limit");
                        int index = reader.ReadInt32();
                        if (reader.BaseStream.Position > limit)
                            return FailValue(budget, position, "value-limit");
                        if (index < 0 || index >= strings.Length)
                            return FailValue(budget, position, "string-index");
                        if (members != null) members.NoteTableReference(index);
                        return TryValidateEmbeddedText(field, strings[index], budget,
                                out string tableTextBound) ||
                            FailValue(budget, position, tableTextBound);
                    }
                    if (tag == 9)
                    {
                        if (reader.BaseStream.Position > limit - sizeof(int))
                            return FailValue(budget, position, "value-limit");
                        int units = reader.ReadInt32();
                        if (units < 0 || units > MaxStringUnits ||
                            (budget.StringUnits += units) > MaxTotalStringUnits)
                            return FailValue(budget, position, "string-length");
                        if (!TryReadText(reader, units, textProfile.RawLayout,
                                textProfile.RawXorLowCharacters, out string raw))
                            return FailValue(budget, position, "string-text");
                        if (!TryValidateEmbeddedText(field, raw, budget,
                                out string rawTextBound))
                            return FailValue(budget, position, rawTextBound);
                        if (observation != null) observation.RawStrings.Add(raw);
                        return true;
                    }
                    return FailValue(budget, position, "string-tag");
                case Kind.Record:
                    if (tag != 250) return FailValue(budget, position, "value");
                    return TryReadRecord(reader, limit, field.Record, strings,
                        textProfile, enumEncoding, budget, depth + 1, observation,
                        rootInt32Values, members, out error);
                case Kind.NullOnlyReference:
                    // The exact native LUTAtom texture field permits its null
                    // token above. Every non-null tag remains refused until a
                    // safe typed projection and decode receipt exist.
                    return FailValue(budget, position, "null-only-reference");
                case Kind.List:
                case Kind.Array:
                    if (tag != (field.Kind == Kind.List ? 100 : 101) || field.Element == null)
                        return FailValue(budget, position, "collection-tag");
                    if (reader.BaseStream.Position > limit - sizeof(int))
                        return FailValue(budget, position, "value-limit");
                    int length = reader.ReadInt32();
                    if (length < 0 || length > field.MaximumItems ||
                        length > MaxCollectionItems ||
                        (budget.Collections += length) > MaxTotalCollectionItems)
                        return FailValue(budget, position, "collection-length");
                    for (int i = 0; i < length; i++)
                    {
                        bool entered = budget.EnterIndex(i);
                        if (!TryReadValue(reader, limit, field.Element, strings,
                                textProfile, enumEncoding, budget, depth + 1, observation,
                                rootInt32Values, members, false, out _, out error))
                            return false;
                        budget.Leave(entered);
                    }
                    return true;
                case Kind.ByteArray:
                    if (tag != 102) return FailValue(budget, position, "value");
                    if (reader.BaseStream.Position > limit - sizeof(int))
                        return FailValue(budget, position, "value-limit");
                    int bytes = reader.ReadInt32();
                    if (bytes < 0 || bytes > field.MaximumItems ||
                        bytes > limit - reader.BaseStream.Position)
                        return FailValue(budget, position, "byte-array-length");
                    reader.BaseStream.Position += bytes;
                    return true;
                case Kind.Json:
                    // JSON framing remains refused until a field-specific strict
                    // parser is explicitly attached by the admitted profile.
                    return FailValue(budget, position, "json-framing");
                default:
                    return FailValue(budget, position, "value");
            }
        }

        private static bool FailValue(Budget budget, long position, string bound)
        {
            budget.FailValue(position, bound);
            return false;
        }

        private static bool FailRecord(Budget budget, long position, string bound,
            string expected = null)
        {
            budget.FailRecord(position, bound, expected);
            return false;
        }

        // The suffix is bounded, ASCII-only operator output: schema and field
        // names come from the code-owned profile, offsets and tags are numbers,
        // and no input string, JSON or personal payload is included.
        private static void AppendDiagnostic(Budget budget, TypeShape root, ref string error)
        {
            if (budget == null || budget.FailureBound == null) return;
            string schema = Truncate(root == null ? "unknown" : root.Name,
                MaxDiagnosticSegmentCharacters);
            string expected = budget.HasFailureExpectedKind
                ? budget.FailureExpectedKind.ToString()
                : string.IsNullOrEmpty(budget.FailureExpected) ? "value" : budget.FailureExpected;
            expected = Truncate(expected, MaxDiagnosticSegmentCharacters);
            string tag = budget.FailureTag >= 0
                ? budget.FailureTag.ToString(CultureInfo.InvariantCulture) : "-";
            string stage = budget.PathSegments.Count == 0
                ? "; stage=" + Truncate(budget.FailureStage ?? "root",
                    MaxDiagnosticSegmentCharacters)
                : string.Empty;
            error = (error ?? string.Empty) + " [schema=" + schema + stage + "; field=" +
                DescribePath(budget.PathSegments) + "; offset=" +
                budget.FailureOffset.ToString(CultureInfo.InvariantCulture) +
                "; expected=" + expected + "; tag=" + tag + "; bound=" +
                Truncate(budget.FailureBound, MaxDiagnosticSegmentCharacters) + "]";
        }

        private static string DescribePath(List<Budget.PathSegment> segments)
        {
            if (segments == null || segments.Count == 0) return "<root>";
            var text = new StringBuilder();
            for (int i = 0; i < segments.Count; i++)
            {
                Budget.PathSegment segment = segments[i];
                int separatorLength = segment.IsIndex || text.Length == 0 ? 0 : 1;
                int segmentLength = segment.IsIndex
                    ? 2 + segment.Index.ToString(CultureInfo.InvariantCulture).Length
                    : segment.Name.Length;
                if (text.Length + separatorLength + segmentLength > MaxDiagnosticPathCharacters)
                {
                    text.Append("...");
                    break;
                }
                if (separatorLength != 0) text.Append('/');
                if (segment.IsIndex)
                    text.Append('[').Append(segment.Index.ToString(CultureInfo.InvariantCulture)).Append(']');
                else
                    text.Append(segment.Name);
            }
            return text.Length == 0 ? "<root>" : text.ToString();
        }

        private static string Truncate(string value, int maximum)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maximum ? value : value.Substring(0, maximum);
        }

        private static bool TryReadEnumValueRecord(BinaryReader reader, long limit,
            FieldShape field, byte tag, Budget budget, int depth)
        {
            if (tag != 250 || field == null || field.EnumType == null ||
                depth > MaxDepth || ++budget.Nodes > MaxNodes ||
                reader.BaseStream.Position > limit - sizeof(int))
                return false;

            int count = reader.ReadInt32();
            if (count != 1 || (budget.Fields += count) > MaxFields ||
                reader.BaseStream.Position > limit - sizeof(int))
                return false;
            if (reader.ReadInt32() != StableHash("value__") ||
                depth + 1 > MaxDepth || ++budget.Nodes > MaxNodes ||
                reader.BaseStream.Position >= limit)
                return false;

            Type underlying = Enum.GetUnderlyingType(field.EnumType);
            byte valueTag = reader.ReadByte();
            if (field.Kind == Kind.Enum32 && underlying == typeof(int))
            {
                int value;
                if (valueTag == 16) value = 0;
                else if (valueTag == 17) value = 1;
                else if (valueTag == 3 && reader.BaseStream.Position <= limit - sizeof(int))
                    value = reader.ReadInt32();
                else return false;
                return reader.BaseStream.Position <= limit &&
                    Enum.IsDefined(field.EnumType, Enum.ToObject(field.EnumType, value));
            }

            if (field.Kind == Kind.Enum64 && underlying == typeof(long))
            {
                long value;
                if (valueTag == 4 && reader.BaseStream.Position <= limit - sizeof(long))
                    value = reader.ReadInt64();
                else return false;
                return reader.BaseStream.Position <= limit &&
                    Enum.IsDefined(field.EnumType, Enum.ToObject(field.EnumType, value));
            }

            return false;
        }

        private static bool TryValidateEmbeddedText(FieldShape field, string value,
            Budget budget, out string refusalBound)
        {
            refusalBound = "embedded-grammar";
            if (field.ValidateText == null)
                return true;
            if (value == null) return false;
            if (++budget.EmbeddedValidationCalls > MaxEmbeddedValidationCalls)
            {
                refusalBound = "embedded-call-budget";
                return false;
            }
            if ((budget.EmbeddedValidationCharacters += value.Length) > MaxEmbeddedValidationCharacters)
            {
                refusalBound = "embedded-text-budget";
                return false;
            }
            return field.ValidateText(value);
        }

        private static bool IsReferenceKind(Kind kind, FieldShape element)
        {
            return kind == Kind.String || kind == Kind.Record || kind == Kind.List ||
                kind == Kind.Array || kind == Kind.ByteArray || kind == Kind.Json ||
                kind == Kind.NullOnlyReference ||
                (element != null && (kind == Kind.List || kind == Kind.Array));
        }

        private static bool TryReadVector(BinaryReader reader, long limit,
            byte tag, int components, bool quaternion)
        {
            if (quaternion)
            {
                if (tag == 24) return true;
                if (tag != 15 || reader.BaseStream.Position > limit - components * sizeof(float))
                    return false;
                for (int i = 0; i < components; i++)
                {
                    float component = reader.ReadSingle();
                    if (float.IsNaN(component) || float.IsInfinity(component)) return false;
                }
                return reader.BaseStream.Position <= limit;
            }
            byte standardTag = components == 2 ? (byte)13 : components == 3 ? (byte)14 : (byte)15;
            byte zeroTag = components == 2 ? (byte)20 : (byte)22;
            byte oneTag = components == 2 ? (byte)21 : (byte)23;
            if (tag == zeroTag || tag == oneTag) return true;
            if (tag != standardTag || reader.BaseStream.Position > limit - components * sizeof(float))
                return false;
            for (int i = 0; i < components; i++)
            {
                float component = reader.ReadSingle();
                if (float.IsNaN(component) || float.IsInfinity(component)) return false;
            }
            return reader.BaseStream.Position <= limit;
        }

        private static bool TryReadCharacter(BinaryReader reader, long limit,
            StringProfile profile, out char character)
        {
            character = '\0';
            if (profile.CharacterLayout == CharacterLayout.SingleByte)
            {
                if (reader.BaseStream.Position >= limit) return false;
                character = (char)reader.ReadByte();
                return true;
            }
            if (profile.CharacterLayout == CharacterLayout.Utf16LittleEndianUnit)
            {
                if (reader.BaseStream.Position > limit - sizeof(ushort)) return false;
                character = (char)reader.ReadUInt16();
                return true;
            }
            if (profile.CharacterLayout != CharacterLayout.Utf8SingleBmp ||
                reader.BaseStream.Position >= limit)
                return false;

            byte first = reader.ReadByte();
            int byteCount = first < 0x80 ? 1 : (first & 0xe0) == 0xc0 ? 2 :
                (first & 0xf0) == 0xe0 ? 3 : 0;
            if (byteCount == 0 || reader.BaseStream.Position > limit - (byteCount - 1))
                return false;
            var bytes = new byte[byteCount];
            bytes[0] = first;
            for (int i = 1; i < byteCount; i++) bytes[i] = reader.ReadByte();
            try
            {
                string decoded = new UTF8Encoding(false, true).GetString(bytes);
                if (decoded.Length != 1 || char.IsSurrogate(decoded[0])) return false;
                character = decoded[0];
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryReadText(BinaryReader reader, int units,
            TextLayout layout, bool xorLowCharacters, out string text)
        {
            text = null;
            try
            {
                if (layout == TextLayout.Utf8ByteLength)
                {
                    byte[] bytes = reader.ReadBytes(units);
                    if (bytes.Length != units) return false;
                    text = new UTF8Encoding(false, true).GetString(bytes);
                    if (xorLowCharacters) XorLowChars(text, out text);
                    return HasValidSurrogates(text);
                }
                if (layout == TextLayout.Utf16LittleEndianUnits)
                {
                    var chars = new char[units];
                    for (int i = 0; i < units; i++)
                    {
                        char value = (char)reader.ReadUInt16();
                        if (xorLowCharacters && value <= 255 && value != '\0' && value != 'm')
                            value = (char)(value ^ 0x6d);
                        chars[i] = value;
                    }
                    text = new string(chars);
                    return HasValidSurrogates(text);
                }

                if (layout != TextLayout.Utf8Utf16UnitLength) return false;

                // The length is UTF-16 units while the bytes are strict UTF-8.
                // Read complete scalar encodings until their UTF-16 width matches.
                var encoded = new MemoryStream();
                int consumedUnits = 0;
                while (consumedUnits < units)
                {
                    byte first = reader.ReadByte();
                    int width = first < 0x80 ? 1 : (first & 0xe0) == 0xc0 ? 2 :
                        (first & 0xf0) == 0xe0 ? 3 : (first & 0xf8) == 0xf0 ? 4 : 0;
                    if (width == 0) return false;
                    var scalarBytes = new byte[width];
                    scalarBytes[0] = first;
                    for (int i = 1; i < width; i++) scalarBytes[i] = reader.ReadByte();
                    string scalar = new UTF8Encoding(false, true).GetString(scalarBytes);
                    if (scalar.Length == 0 || scalar.Length > 2 ||
                        (scalar.Length == 2 && !char.IsSurrogatePair(scalar, 0)))
                        return false;
                    encoded.Write(scalarBytes, 0, scalarBytes.Length);
                    consumedUnits += scalar.Length;
                    if (consumedUnits > units) return false;
                }
                text = new UTF8Encoding(false, true).GetString(encoded.ToArray());
                if (text.Length != units || !HasValidSurrogates(text)) return false;
                if (xorLowCharacters)
                {
                    char[] chars = text.ToCharArray();
                    for (int i = 0; i < chars.Length; i++)
                        if (!char.IsSurrogate(chars[i]) && chars[i] <= 255 && chars[i] != '\0' && chars[i] != 'm')
                            chars[i] = (char)(chars[i] ^ 0x6d);
                    text = new string(chars);
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void XorLowChars(string value, out string result)
        {
            char[] characters = value.ToCharArray();
            for (int i = 0; i < characters.Length; i++)
                if (!char.IsSurrogate(characters[i]) && characters[i] <= 255 &&
                    characters[i] != '\0' && characters[i] != 'm')
                    characters[i] = (char)(characters[i] ^ 0x6d);
            result = new string(characters);
        }

        private static bool HasValidSurrogates(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsHighSurrogate(value[i]))
                {
                    if (i + 1 >= value.Length || !char.IsLowSurrogate(value[++i]))
                        return false;
                }
                else if (char.IsLowSurrogate(value[i])) return false;
            }
            return true;
        }

        internal static int StableHash(string text)
        {
            unchecked
            {
                int first = 5381, second = first;
                for (int i = 0; i < text.Length && text[i] != '\0'; i += 2)
                {
                    first = ((first << 5) + first) ^ text[i];
                    if (i == text.Length - 1 || text[i + 1] == '\0') break;
                    second = ((second << 5) + second) ^ text[i + 1];
                }
                return first + second * 1566083941;
            }
        }
    }

    /// <summary>
    /// Reads only the root world-seed scalar after the complete closed binary
    /// frame has passed the native grammar. It grants no GameSave materialization
    /// or actor/session authority.
    /// </summary>
    internal static class NativeSaveWorldSeedMetadata
    {
        internal const int MaxMetadataBytes = 32 * 1024 * 1024;

        internal static bool TryRead(byte[] data, NativeSaveBinaryPreflight.Profile profile,
            out int worldSeed, out string error)
        {
            worldSeed = -1;
            error = "native save world-seed metadata is outside its bounded input profile";
            if (data == null || data.Length < NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) ||
                data.Length > MaxMetadataBytes || profile == null)
                return false;
            if (!NativeSaveBinaryPreflight.TryReadRootInt32Field(
                    data, profile, "dungeon_seed", out int candidate, out error))
                return false;
            if (candidate < 0)
            {
                error = "native save world-seed metadata is negative";
                return false;
            }
            worldSeed = candidate;
            error = string.Empty;
            return true;
        }
    }
}
