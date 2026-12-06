using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>Closed reasons a candidate binding could not be sealed or matched.</summary>
    internal enum ItemCandidateBindingFailure : byte
    {
        None,

        /// <summary>The candidate or target is absent or malformed.</summary>
        UnspecifiedCandidate,

        /// <summary>The tree is cyclic, null or beyond the audited bounds.</summary>
        CandidateBoundExceeded,

        /// <summary>A field the audited native shape does not provide.</summary>
        UnsupportedNativeShape,

        /// <summary>An expression in the tree is not admissible.</summary>
        ExpressionNotAdmissible,

        /// <summary>The candidate no longer matches what was prepared.</summary>
        CandidateChanged,

        /// <summary>The candidate is offered to a different owner identity.</summary>
        TargetChanged,

        /// <summary>The campaign head moved since the candidate was prepared.</summary>
        CampaignHeadChanged,

        /// <summary>The second-decoded tree does not match the sealed content.</summary>
        DocumentMismatch,

        /// <summary>
        /// The offered input strings do not match the raw fingerprint captured
        /// for this operation. This does not prove that the sealed native tree
        /// faithfully represents those input strings.
        /// </summary>
        DocumentFingerprintMismatch,

        /// <summary>
        /// The admitted native tree serializes to a document that is not the
        /// exact source document. The input fingerprint matched, but the native
        /// materialization is not equivalent to that input.
        /// </summary>
        NativeDecodeMismatch
    }

    /// <summary>
    /// A content binding for one prepared item candidate: the exact tree, the
    /// exact install target and the campaign head the preparation acknowledged.
    /// <para>
    /// The claim counters describe a tree; they are not a content hash. This is:
    /// every admitted stored value and child slot contributes to the digest.
    /// The binding separately pins the owner's target tuple, the caller's opaque
    /// destination identity (by reference), and the campaign head. Equal native
    /// content from another Item instance may match; this is not a hash of the
    /// original JSON spelling. The caller resolves the actual destination and
    /// checks the binding after its last callback-capable read, before mutation.
    /// </para>
    /// <para>
    /// The binding is a comparison, not a receipt and not an authority. Matching
    /// proves the admitted native content is unchanged; it proves nothing about
    /// who may write it or whether the destination is still authorized.
    /// </para>
    /// </summary>
    internal sealed class ItemCandidateBinding
    {
        private readonly byte[] digest;
        private readonly ItemInstallTarget target;
        private readonly object targetIdentity;
        private readonly Guid headCampaignId;
        private readonly ulong headRevision;
        private readonly byte[] headManifestHash;

        private ItemCandidateBinding(byte[] digest, in ItemInstallTarget target,
            object targetIdentity, CampaignRevisionReference head)
        {
            this.digest = digest;
            this.target = target;
            this.targetIdentity = targetIdentity;
            headCampaignId = head.CampaignId;
            headRevision = head.Revision;
            headManifestHash = head.GetManifestHash();
        }

        /// <summary>The digest of the prepared candidate, for diagnostics and comparison.</summary>
        internal byte[] GetDigest() => (byte[])digest.Clone();

        internal ItemInstallTarget Target => target;

        internal CampaignRevisionReference RebuildHead()
        {
            CampaignRevisionReference.TryCreate(headCampaignId, headRevision,
                headManifestHash, out CampaignRevisionReference head, out _);
            return head;
        }

        /// <summary>
        /// Seal the exact candidate, target and campaign head. The caller must
        /// have already decided custody; sealing records what was decided about,
        /// it does not decide.
        /// </summary>
        internal static bool TrySeal(Item item, in ItemInstallTarget target,
            object targetIdentity, CampaignRevisionReference head, out ItemCandidateBinding binding,
            out ItemCandidateBindingFailure failure)
        {
            binding = null;
            if (!ItemInstallTarget.TryCreate(target.Context, target.CampaignId,
                    target.CharacterSteamId, out ItemInstallTarget validTarget, out _) ||
                targetIdentity == null || head == null || head.CampaignId != target.CampaignId)
            {
                failure = ItemCandidateBindingFailure.UnspecifiedCandidate;
                return false;
            }
            if (!ItemContentDigest.TryCompute(item, out byte[] digest, out failure))
                return false;
            binding = new ItemCandidateBinding(digest, in validTarget, targetIdentity, head);
            failure = ItemCandidateBindingFailure.None;
            return true;
        }

        /// <summary>
        /// True only when the offered candidate, target and campaign head are the
        /// ones this binding was prepared from. The owner and the head are checked
        /// separately so a caller can tell "different item" from "different owner"
        /// from "the campaign moved".
        /// </summary>
        internal bool Matches(Item item, in ItemInstallTarget target,
            object targetIdentity, CampaignRevisionReference head, out ItemCandidateBindingFailure failure)
        {
            failure = ItemCandidateBindingFailure.TargetChanged;
            if (!ReferenceEquals(targetIdentity, this.targetIdentity) ||
                !ItemInstallTarget.TryCreate(target.Context, target.CampaignId,
                    target.CharacterSteamId, out ItemInstallTarget validTarget, out _) ||
                validTarget.Context != this.target.Context ||
                validTarget.CampaignId != this.target.CampaignId ||
                validTarget.CharacterSteamId != this.target.CharacterSteamId)
                return false;

            failure = ItemCandidateBindingFailure.CampaignHeadChanged;
            if (head == null || head.CampaignId != headCampaignId ||
                head.Revision != headRevision ||
                !SameBytes(head.GetManifestHash(), headManifestHash))
                return false;

            failure = ItemCandidateBindingFailure.CandidateChanged;
            if (!ItemContentDigest.TryCompute(item, out byte[] current,
                    out ItemCandidateBindingFailure digestFailure))
            {
                failure = digestFailure == ItemCandidateBindingFailure.None
                    ? ItemCandidateBindingFailure.CandidateChanged : digestFailure;
                return false;
            }
            if (!SameBytes(current, digest)) return false;

            failure = ItemCandidateBindingFailure.None;
            return true;
        }

        /// <summary>
        /// Compares another admitted tree to the sealed content only. In a lane
        /// that decodes input strings a second time, a match shows that the two
        /// decoded trees have the same admitted content. It does not prove that
        /// either tree faithfully represents its input. Destination identity and
        /// campaign head are not re-argued here because the sealed binding holds
        /// them and the caller rechecks its continuing authority.
        /// </summary>
        internal bool MatchesContent(Item item, out ItemCandidateBindingFailure failure)
        {
            failure = ItemCandidateBindingFailure.DocumentMismatch;
            if (item == null) return false;
            if (!ItemContentDigest.TryCompute(item, out byte[] current,
                    out ItemCandidateBindingFailure digestFailure))
            {
                failure = digestFailure;
                return false;
            }
            if (!SameBytes(current, digest))
            {
                failure = ItemCandidateBindingFailure.DocumentMismatch;
                return false;
            }
            failure = ItemCandidateBindingFailure.None;
            return true;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        /// <summary>Short token for logs and error strings. Never includes user text.</summary>
        internal static string Describe(ItemCandidateBindingFailure failure)
        {
            switch (failure)
            {
                case ItemCandidateBindingFailure.None: return "none";
                case ItemCandidateBindingFailure.UnspecifiedCandidate:
                    return "unspecified_candidate";
                case ItemCandidateBindingFailure.CandidateBoundExceeded:
                    return "candidate_bound_exceeded";
                case ItemCandidateBindingFailure.UnsupportedNativeShape:
                    return "unsupported_native_shape";
                case ItemCandidateBindingFailure.ExpressionNotAdmissible:
                    return "expression_not_admissible";
                case ItemCandidateBindingFailure.CandidateChanged: return "candidate_changed";
                case ItemCandidateBindingFailure.TargetChanged: return "target_changed";
                case ItemCandidateBindingFailure.CampaignHeadChanged:
                    return "campaign_head_changed";
                case ItemCandidateBindingFailure.DocumentMismatch:
                    return "document_mismatch";
                case ItemCandidateBindingFailure.DocumentFingerprintMismatch:
                    return "document_fingerprint_mismatch";
                case ItemCandidateBindingFailure.NativeDecodeMismatch:
                    return "native_decode_mismatch";
                default: return "unknown";
            }
        }
    }

    /// <summary>
    /// The canonical digest of an item tree's admitted semantic content. It walks
    /// the tree in a fixed order and hashes length-prefixed fields, so two trees
    /// that differ in any admitted value, order, count or spelling hash
    /// differently, and a tree that differs only in an unaudited runtime field
    /// hashes the same. Never evaluates an expression.
    /// </summary>
    internal static class ItemContentDigest
    {
        internal const int MaxNodes = 8192;
        internal const int MaxDepth = 4;
        internal const int MaxChildren = 1024;
        // Allows the native defaults of a compact 8192-node document, while
        // bounding strings and hashing work without buffering the full tree.
        internal const int MaxDigestBytes = 4 * 1024 * 1024;
        internal const int DigestBytes = 32;

        private const BindingFlags InstanceFields =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>
        /// The parameter-bag fields the digest covers. They are private in the
        /// installed game, so they are resolved once and the digest fails closed
        /// if a build stops providing one.
        /// </summary>
        private static readonly FieldInfo ParameterTypesField =
            typeof(GameRes).GetField("_res_type", InstanceFields);
        private static readonly FieldInfo ParameterValuesField =
            typeof(GameRes).GetField("_res_v", InstanceFields);
        private static readonly FieldInfo HealthField =
            typeof(GameRes).GetField("_hp", InstanceFields);
        private static readonly FieldInfo ProgressField =
            typeof(GameRes).GetField("_progress", InstanceFields);
        private static readonly FieldInfo MoneyField =
            typeof(GameRes).GetField("_money", InstanceFields);
        private static readonly FieldInfo DurabilityField =
            typeof(GameRes).GetField("_durability", InstanceFields);

        internal static bool TryCompute(Item item, out byte[] digest,
            out ItemCandidateBindingFailure failure)
        {
            digest = null;
            failure = ItemCandidateBindingFailure.UnspecifiedCandidate;
            if (item == null) return false;

            try
            {
                using (var writer = new DigestWriter())
                {
                    writer.AppendInt(1); // Canonical native-content format version.
                    var pending = new Stack<KeyValuePair<Item, int>>();
                    var active = new HashSet<Item>(ItemIdentityComparer.Instance);
                    int nodes = 0;
                    int queued = 1;
                    pending.Push(new KeyValuePair<Item, int>(item, 0));
                    while (pending.Count > 0)
                    {
                        KeyValuePair<Item, int> entry = pending.Pop();
                        Item current = entry.Key;
                        if (entry.Value < 0)
                        {
                            active.Remove(current);
                            continue;
                        }
                        if (current == null || entry.Value > MaxDepth ||
                            ++nodes > MaxNodes || !active.Add(current))
                        {
                            failure = ItemCandidateBindingFailure.CandidateBoundExceeded;
                            return false;
                        }
                        if (!AppendNode(current, writer, out failure)) return false;
                        if (!AppendChildSlots(current.inventory, false, writer, ref queued,
                                out failure) ||
                            !AppendChildSlots(current.secondary_inventory, true, writer,
                                ref queued, out failure)) return false;
                        pending.Push(new KeyValuePair<Item, int>(current, -1));
                        // Slot counts and presence bits above frame the two child
                        // lists. The stack then emits primary before secondary.
                        PushChildren(current.secondary_inventory, entry.Value + 1, pending);
                        PushChildren(current.inventory, entry.Value + 1, pending);
                    }
                    writer.AppendInt(nodes);
                    digest = writer.Finish();
                }
                failure = ItemCandidateBindingFailure.None;
                return true;
            }
            catch (DigestLimitException)
            {
                failure = ItemCandidateBindingFailure.CandidateBoundExceeded;
                return false;
            }
            catch (Exception)
            {
                digest = null;
                failure = ItemCandidateBindingFailure.UnsupportedNativeShape;
                return false;
            }
        }

        private static bool AppendChildSlots(List<Item> children, bool allowNullSlots,
            DigestWriter writer, ref int queued, out ItemCandidateBindingFailure failure)
        {
            failure = ItemCandidateBindingFailure.CandidateBoundExceeded;
            int count = children == null ? -1 : children.Count;
            if (count > MaxChildren) return false;
            writer.AppendInt(count);
            if (children != null)
            {
                for (int i = 0; i < count; i++)
                {
                    bool present = children[i] != null;
                    if (!present && !allowNullSlots) return false;
                    writer.AppendByte(present ? (byte)1 : (byte)0);
                    if (present && ++queued > MaxNodes) return false;
                }
            }
            failure = ItemCandidateBindingFailure.None;
            return true;
        }

        private static void PushChildren(List<Item> children, int depth,
            Stack<KeyValuePair<Item, int>> pending)
        {
            if (children == null) return;
            for (int i = children.Count - 1; i >= 0; i--)
                if (children[i] != null)
                    pending.Push(new KeyValuePair<Item, int>(children[i], depth));
        }

        private static bool AppendNode(Item item, DigestWriter writer,
            out ItemCandidateBindingFailure failure)
        {
            failure = ItemCandidateBindingFailure.UnsupportedNativeShape;
            GameRes parameters = item.GetParams();
            if (parameters == null ||
                !NativeItemStateBoundary.EnsureCoverage(ItemOwnershipContext.CampaignWorldState,
                    item.GetType(), parameters.GetType(), out _)) return false;
            failure = ItemCandidateBindingFailure.ExpressionNotAdmissible;
            if (item.self_chance == null || item.common_chance == null) return false;
            var generation = new ItemGenerationTuple
            {
                LinkedId = item.linked_id, ChanceGroup = item.chance_group,
                WorkerUniqueId = item.worker_unique_id, IsUnique = item.is_unique,
                MultiqualityCount = item.multiquality_items == null ? -1 : item.multiquality_items.Count
            };
            if (!AppendExpression(item.min_value, writer, out generation.MinValue,
                    out generation.MinValueConstant, out failure) ||
                !AppendExpression(item.max_value, writer, out generation.MaxValue,
                    out generation.MaxValueConstant, out failure) ||
                !AppendExpression(item.self_chance, writer, out generation.SelfChance,
                    out generation.SelfChanceConstant, out failure) ||
                !AppendExpression(item.common_chance, writer, out generation.CommonChance,
                    out generation.CommonChanceConstant, out failure))
                return false;

            failure = ItemCandidateBindingFailure.UnsupportedNativeShape;
            if (!ItemGenerationMetadataPolicy.TryValidateTuple(
                    ItemOwnershipContext.CampaignWorldState, in generation, out _)) return false;
            int equipment = (int)item.equipped_as;
            if (equipment < 0 || equipment > 13 || (equipment > 6 && equipment < 12)) return false;
            writer.AppendString(item.id);
            writer.AppendInt(item.value);
            writer.AppendInt(item.linked_id);
            writer.AppendInt(item.chance_group);
            writer.AppendLong(item.worker_unique_id);
            writer.AppendByte(item.is_unique ? (byte)1 : (byte)0);
            writer.AppendInt(equipment);
            // durability is a property over _params.durability, so the parameter
            // bag below is the one place it is hashed.
            writer.AppendString(item.drop_zone_id);
            writer.AppendString(item.sub_name);
            List<string> family = item.multiquality_items;
            writer.AppendInt(family.Count);
            for (int i = 0; i < family.Count; i++)
            {
                if (family[i] == null) return false;
                writer.AppendString(family[i]);
            }
            return AppendParameters(parameters, writer, out failure);
        }

        private static bool AppendParameters(GameRes parameters, DigestWriter writer,
            out ItemCandidateBindingFailure failure)
        {
            failure = ItemCandidateBindingFailure.UnsupportedNativeShape;
            if (ParameterTypesField == null || ParameterValuesField == null ||
                HealthField == null || ProgressField == null || MoneyField == null ||
                DurabilityField == null || ParameterTypesField.FieldType != typeof(List<string>) ||
                ParameterValuesField.FieldType != typeof(List<float>) ||
                HealthField.FieldType != typeof(float) || ProgressField.FieldType != typeof(float) ||
                MoneyField.FieldType != typeof(float) || DurabilityField.FieldType != typeof(float))
                return false;
            var types = ParameterTypesField.GetValue(parameters) as List<string>;
            var values = ParameterValuesField.GetValue(parameters) as List<float>;
            if (types == null || values == null || types.Count != values.Count) return false;
            int count = types.Count;
            if (count > ItemParameterAtomPolicy.MaxParameterAtoms)
            {
                failure = ItemCandidateBindingFailure.CandidateBoundExceeded;
                return false;
            }
            writer.AppendInt(count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                string key = types[i];
                if (string.IsNullOrEmpty(key) || !seen.Add(key) || key == "hp" ||
                    key == "progress" || key == "money" || key == "durability" ||
                    !IsFinite(values[i])) return false;
                writer.AppendString(key);
                writer.AppendFloat(values[i]);
            }
            foreach (FieldInfo scalar in new[] { HealthField, ProgressField, MoneyField, DurabilityField })
            {
                float value = (float)scalar.GetValue(parameters);
                if (!IsFinite(value)) return false;
                writer.AppendFloat(value);
            }
            failure = ItemCandidateBindingFailure.None;
            return true;
        }

        /// <summary>
        /// The admitted shape and text of one expression, never its evaluation.
        /// A chance expression is required to be present; a range expression may
        /// be absent, exactly as the decoder admits it.
        /// </summary>
        private static bool AppendExpression(SmartExpression expression, DigestWriter writer,
            out ItemExpressionShape shape, out float constant,
            out ItemCandidateBindingFailure failure)
        {
            failure = ItemCandidateBindingFailure.ExpressionNotAdmissible;
            if (!ItemExpressionAdmission.TryRead(expression, out ItemExpressionSnapshot snapshot,
                    out shape, out constant, out _))
                return false;
            writer.AppendByte(snapshot.Present ? (byte)1 : (byte)0);
            if (snapshot.Present)
            {
                writer.AppendString(snapshot.Text);
                writer.AppendByte(snapshot.Simplified ? (byte)1 : (byte)0);
                writer.AppendFloat(snapshot.Cached);
                writer.AppendFloat(snapshot.DefaultValue);
            }
            failure = ItemCandidateBindingFailure.None;
            return true;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private sealed class ItemIdentityComparer : IEqualityComparer<Item>
        {
            internal static readonly ItemIdentityComparer Instance = new ItemIdentityComparer();
            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);
            public int GetHashCode(Item value) => RuntimeHelpers.GetHashCode(value);
        }

        private sealed class DigestLimitException : Exception { }

        private sealed class DigestWriter : IDisposable
        {
            private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
            private readonly SHA256 sha = SHA256.Create();
            private readonly byte[] block = new byte[4096];
            private readonly byte[] encoded = new byte[4096];
            private int used;
            private int total;

            internal void AppendString(string value)
            {
                if (value == null) { AppendInt(-1); return; }
                if (value.Length > MaxDigestBytes - total) throw new DigestLimitException();
                int bytes = Utf8.GetByteCount(value);
                AppendInt(bytes);
                if (bytes > MaxDigestBytes - total) throw new DigestLimitException();
                for (int offset = 0; offset < value.Length;)
                {
                    int count = Math.Min(1024, value.Length - offset);
                    if (offset + count < value.Length && char.IsHighSurrogate(value[offset + count - 1]))
                        count--;
                    int length = Utf8.GetBytes(value, offset, count, encoded, 0);
                    AppendBytes(encoded, length);
                    offset += count;
                }
            }

            internal void AppendByte(byte value)
            {
                if (total >= MaxDigestBytes) throw new DigestLimitException();
                block[used++] = value;
                total++;
                if (used == block.Length) Flush();
            }

            internal void AppendInt(int value)
            {
                AppendByte((byte)value);
                AppendByte((byte)(value >> 8));
                AppendByte((byte)(value >> 16));
                AppendByte((byte)(value >> 24));
            }

            internal void AppendLong(long value)
            {
                AppendInt((int)value);
                AppendInt((int)(value >> 32));
            }

            internal void AppendFloat(float value)
            {
                byte[] bytes = BitConverter.GetBytes(value);
                if (!BitConverter.IsLittleEndian) Array.Reverse(bytes);
                AppendBytes(bytes, bytes.Length);
            }

            private void AppendBytes(byte[] bytes, int count)
            {
                if (count > MaxDigestBytes - total) throw new DigestLimitException();
                for (int offset = 0; offset < count;)
                {
                    int length = Math.Min(block.Length - used, count - offset);
                    Buffer.BlockCopy(bytes, offset, block, used, length);
                    used += length;
                    total += length;
                    offset += length;
                    if (used == block.Length) Flush();
                }
            }

            private void Flush()
            {
                if (used == 0) return;
                sha.TransformBlock(block, 0, used, block, 0);
                used = 0;
            }

            internal byte[] Finish()
            {
                Flush();
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return sha.Hash;
            }

            public void Dispose() => sha.Dispose();
        }
    }
}
