using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Performs a bounded, iterative walk of Item's quoted child encoding before
    /// decoding child-free native Items and assembling the validated tree. The required
    /// ownership context also rejects duplicate, unknown, or unclassified Item
    /// root fields.
    /// Callers still own semantic authorization for contextual children such as
    /// Item GameRes atoms, worker links, and SmartExpression producer state.
    /// </summary>
    internal static class BoundedItemJson
    {
        internal const int MaxEncodedItemUtf8Bytes = 1024 * 1024;
        private const int MaxEncodedItemNodes = 8192;
        private const int MaxChildrenPerItem = 1024;
        private const int MaxSerializedItemDepth = 4;
        private const int MaxJsonTokens = 1000000;

        private sealed class EncodedItemEntry
        {
            public EncodedItemEntry(string json, int depth)
            {
                Json = json;
                Depth = depth;
            }

            public string Json;
            public int Depth;
            public string NativeJson;
            public List<int> Children = new List<int>();
            public Item Decoded;
            public ItemProducerClaim Claim;
        }

        private struct DecodedItemEntry
        {
            public DecodedItemEntry(Item item, int depth)
            {
                Item = item;
                Depth = depth;
            }

            public Item Item;
            public int Depth;
        }

        internal static bool TryDeserialize(
            string json,
            bool emptyCreatesDefaultItem,
            ItemOwnershipContext ownershipContext,
            out Item item,
            out string error)
            => TryDeserialize(json, emptyCreatesDefaultItem, ownershipContext, out item,
                out _, out error);

        /// <summary>
        /// Decodes one item tree and reports the producer claim the document
        /// carries across every node. The claim is evidence about the bytes, not
        /// authority to install them. A live caller must authenticate the
        /// producer separately before consulting the attribution policy in
        /// <see cref="ItemProducerCustodyPolicy.Decide"/>.
        /// </summary>
        internal static bool TryDeserialize(
            string json,
            bool emptyCreatesDefaultItem,
            ItemOwnershipContext ownershipContext,
            out Item item,
            out ItemProducerClaim claim,
            out string error)
        {
            int encodedNodes = 0;
            int jsonTokens = 0;
            return TryDeserializeCore(
                json,
                emptyCreatesDefaultItem,
                ownershipContext,
                ref encodedNodes,
                ref jsonTokens,
                null,
                null,
                null,
                out item,
                out claim,
                out _,
                out error);
        }

        /// <summary>
        /// Candidate admission for an exact target. Check the encoded claim
        /// before native decoding, then independently check the materialized
        /// tree. This helper does not authenticate the supplied producer or
        /// install anything; live callers must resolve and retain that authority.
        /// </summary>
        internal static bool TryDeserializeForInstall(
            string json,
            bool emptyCreatesDefaultItem,
            in ItemInstallTarget target,
            ItemProducerEvidence producer,
            out Item item,
            out ItemProducerClaim claim,
            out ItemProducerFailure producerFailure,
            out string error)
        {
            int encodedNodes = 0;
            int jsonTokens = 0;
            return TryDeserializeCore(json, emptyCreatesDefaultItem, target.Context,
                ref encodedNodes, ref jsonTokens, target, producer, null,
                out item, out claim, out producerFailure, out error);
        }

        /// <summary>
        /// Decode a tree while checking a captured receive lifetime around each
        /// native Item materialization. The callback must be a cheap, fail-closed
        /// check; it is evaluated before and after the empty-item constructor or
        /// every JsonUtility decode. Existing callers retain the original overload.
        /// </summary>
        internal static bool TryDeserializeGuarded(
            string json,
            bool emptyCreatesDefaultItem,
            ItemOwnershipContext ownershipContext,
            Func<bool> isCurrent,
            out Item item,
            out string error)
        {
            int encodedNodes = 0;
            int jsonTokens = 0;
            return TryDeserializeCore(json, emptyCreatesDefaultItem, ownershipContext,
                ref encodedNodes, ref jsonTokens, null, null, isCurrent,
                out item, out _, out _, out error);
        }

        // One profile owns a cumulative budget across inventory, toolbelt and
        // overhead roots. Do not reset admission at every nested Item or slot.
        internal static bool TryDeserializeWithBudget(
            string json, bool emptyCreatesDefaultItem, ItemOwnershipContext ownershipContext,
            ref int encodedNodes, ref int jsonTokens, out Item item, out string error)
            => TryDeserializeWithBudget(json, emptyCreatesDefaultItem, ownershipContext,
                ref encodedNodes, ref jsonTokens, out item, out _, out error);

        internal static bool TryDeserializeWithBudget(
            string json, bool emptyCreatesDefaultItem, ItemOwnershipContext ownershipContext,
            ref int encodedNodes, ref int jsonTokens, out Item item,
            out ItemProducerClaim claim, out string error)
        {
            return TryDeserializeCore(json, emptyCreatesDefaultItem, ownershipContext,
                ref encodedNodes, ref jsonTokens, null, null, null, out item, out claim,
                out _, out error);
        }

        // Pure encoded-tree admission for containers embedding several Items.
        // Reuses the exact decoder preparation walk; no native constructors,
        // JsonUtility calls or Item callbacks occur during this preflight.
        internal static bool TryValidate(
            string json, ItemOwnershipContext ownershipContext, out string error)
            => TryValidate(json, ownershipContext, out _, out error);

        // Same pure walk, additionally reporting the aggregate producer claim
        // (including every distinct worker identity) of the encoded tree.
        internal static bool TryValidate(
            string json, ItemOwnershipContext ownershipContext,
            out ItemProducerClaim claim, out string error)
        {
            claim = default(ItemProducerClaim);
            try
            {
                int tokens = 0;
                return TryPrepareNodes(json, ownershipContext, ref tokens, out var nodes, out error) &&
                    TryAggregateClaims(nodes, out claim, out error);
            }
            catch (Exception)
            {
                claim = default(ItemProducerClaim);
                error = "item JSON could not be validated safely";
                return false;
            }
        }

        /// <summary>
        /// Pure admission of one native Item document against a caller-owned
        /// cumulative profile budget. The counters advance only after the full
        /// document tree and its producer claims have passed.
        /// </summary>
        internal static bool TryValidateWithBudget(
            string json, ItemOwnershipContext ownershipContext,
            ref int encodedNodes, ref int jsonTokens, out int documentNodes,
            out ItemProducerClaim claim, out string error)
        {
            documentNodes = 0;
            claim = default(ItemProducerClaim);
            error = string.Empty;
            if (encodedNodes < 0 || encodedNodes > MaxEncodedItemNodes ||
                jsonTokens < 0 || jsonTokens > MaxJsonTokens)
            {
                error = "item collection exceeds its cumulative node or token budget";
                return false;
            }
            if (string.IsNullOrEmpty(json))
                return true;
            try
            {
                int nextTokens = jsonTokens;
                if (!TryPrepareNodes(json, ownershipContext, ref nextTokens,
                        out List<EncodedItemEntry> nodes, out error) ||
                    nodes.Count > MaxEncodedItemNodes - encodedNodes ||
                    !TryAggregateClaims(nodes, out ItemProducerClaim preparedClaim,
                        out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "item collection exceeds its cumulative node budget";
                    return false;
                }
                encodedNodes += nodes.Count;
                jsonTokens = nextTokens;
                documentNodes = nodes.Count;
                claim = preparedClaim;
                return true;
            }
            catch (Exception)
            {
                documentNodes = 0;
                claim = default(ItemProducerClaim);
                error = "item JSON could not be validated safely";
                return false;
            }
        }

        /// <summary>
        /// Returns the already-bounded document nodes and their ordered child
        /// indexes without invoking native Item constructors or callbacks. This
        /// supports passive comparisons of native serialization against accepted
        /// input spellings while treating raw JSONObject wrappers and canonical
        /// escaped wrappers as the same tree.
        /// </summary>
        internal static bool TryGetSerializedTreeNodes(
            string json,
            ItemOwnershipContext ownershipContext,
            out string[] documents,
            out int[][] childIndexes,
            out string error)
        {
            documents = null;
            childIndexes = null;
            try
            {
                int tokens = 0;
                if (!TryPrepareNodes(json, ownershipContext, ref tokens,
                        out List<EncodedItemEntry> nodes, out error))
                    return false;
                var capturedDocuments = new string[nodes.Count];
                var capturedChildren = new int[nodes.Count][];
                for (int i = 0; i < nodes.Count; i++)
                {
                    capturedDocuments[i] = nodes[i].Json;
                    capturedChildren[i] = nodes[i].Children.ToArray();
                }
                documents = capturedDocuments;
                childIndexes = capturedChildren;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                documents = null;
                childIndexes = null;
                error = "serialized Item tree could not be captured safely";
                return false;
            }
        }

        /// <summary>
        /// Pure admission for the native Unity Item.OnAfterDeserialize child
        /// array. The children are validated and budgeted as one tree without
        /// inventing a synthetic Item envelope or materializing native objects.
        /// </summary>
        internal static bool TryValidateSerializedChildren(
            string serializedChildren, ItemOwnershipContext ownershipContext,
            out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(serializedChildren)) return true;
            if (ownershipContext == ItemOwnershipContext.Unspecified ||
                !IsWithinUtf8Limit(serializedChildren))
            {
                error = "serialized Item children are absent from a supported context or exceed their bound";
                return false;
            }

            try
            {
                int jsonTokens = 0;
                var nodes = new List<EncodedItemEntry>();
                var pending = new Stack<int>();
                var roots = new List<int>();
                if (!TryQueueSerializedChildren(serializedChildren, 1, roots,
                        nodes, pending, ref jsonTokens, out error))
                    return false;
                while (pending.Count > 0)
                {
                    EncodedItemEntry entry = nodes[pending.Pop()];
                    if (entry.Depth > MaxSerializedItemDepth ||
                        !TryReadSerializedChildren(entry.Json, ref jsonTokens,
                            ownershipContext, out string children,
                            out ItemProducerClaim claim, out error) ||
                        !TryQueueSerializedChildren(children, entry.Depth + 1,
                            entry.Children, nodes, pending, ref jsonTokens, out error))
                        return false;
                    entry.Claim = claim;
                }
                return TryAggregateClaims(nodes, out _, out error);
            }
            catch (Exception)
            {
                error = "serialized Item children could not be validated safely";
                return false;
            }
        }

        private static bool TryPrepareNodes(
            string json, ItemOwnershipContext ownershipContext,
            ref int jsonTokenCount,
            out List<EncodedItemEntry> nodes, out string error)
        {
            nodes = null;
            error = string.Empty;
            if (ownershipContext == ItemOwnershipContext.Unspecified ||
                string.IsNullOrEmpty(json) || !IsWithinUtf8Limit(json))
            {
                error = "item JSON is empty, exceeds its byte limit or has no ownership context";
                return false;
            }
            nodes = new List<EncodedItemEntry> { new EncodedItemEntry(json, 0) };
            var pending = new Stack<int>();
            pending.Push(0);
            while (pending.Count > 0)
            {
                EncodedItemEntry entry = nodes[pending.Pop()];
                if (entry.Depth > MaxSerializedItemDepth)
                {
                    error = "item JSON exceeds its vanilla tree depth";
                    return false;
                }
                if (!TryReadSerializedChildren(entry.Json, ref jsonTokenCount,
                        ownershipContext, out string serializedChildren,
                        out ItemProducerClaim claim, out error) ||
                    !TryQueueSerializedChildren(serializedChildren, entry.Depth + 1,
                        entry.Children, nodes, pending, ref jsonTokenCount, out error))
                    return false;
                entry.Claim = claim;
                entry.NativeJson = string.IsNullOrEmpty(serializedChildren)
                    ? entry.Json : WithoutSerializedChildren(entry.Json);
            }
            return true;
        }

        private static bool TryDeserializeCore(
            string json,
            bool emptyCreatesDefaultItem,
            ItemOwnershipContext ownershipContext,
            ref int encodedNodes,
            ref int jsonTokens,
            ItemInstallTarget? installTarget,
            ItemProducerEvidence producer,
            Func<bool> isCurrent,
            out Item item,
            out ItemProducerClaim claim,
            out ItemProducerFailure producerFailure,
            out string error)
        {
            item = null;
            claim = default(ItemProducerClaim);
            producerFailure = ItemProducerFailure.None;
            error = string.Empty;

            // A default/mutated target must not use the claim-free fast path to
            // reach a constructor. The factory is not the only way to get a struct.
            if (installTarget.HasValue &&
                !DecideCandidate(in claim, installTarget.Value, producer,
                    out producerFailure, out error))
                return false;

            if (encodedNodes < 0 || encodedNodes >= MaxEncodedItemNodes ||
                jsonTokens < 0 || jsonTokens > MaxJsonTokens)
            {
                error = "item collection exceeds its cumulative node or token budget";
                return false;
            }

            if (ownershipContext == ItemOwnershipContext.Unspecified)
            {
                error = "item ownership context is unspecified";
                return false;
            }

            // JsonUtility materializes the installed native type, not the JSON
            // member list. Refuse drift in Item or nested GameRes before even a
            // default Item constructor or a native serialization callback runs.
            if (!NativeItemStateBoundary.EnsureCoverage(
                    ownershipContext, typeof(Item), typeof(GameRes), out error))
                return false;

            try
            {
                if (string.IsNullOrEmpty(json))
                {
                    if (!emptyCreatesDefaultItem)
                    {
                        error = "item JSON is empty";
                        return false;
                    }

                    encodedNodes++;
                    if (!ReceiveIsCurrent(isCurrent))
                    {
                        error = "captured receive lifetime changed before empty Item construction";
                        return false;
                    }
                    Item candidate = new Item();
                    if (!ReceiveIsCurrent(isCurrent))
                    {
                        error = "captured receive lifetime changed during empty Item construction";
                        return false;
                    }
                    if (!TryNormalizeDecodedTree(candidate, 1, out error))
                        return false;
                    if (installTarget.HasValue &&
                        !NativeItemStateBoundary.TryValidateForInstall(candidate,
                            installTarget.Value, producer, out claim,
                            out producerFailure, out error))
                    {
                        claim = default(ItemProducerClaim);
                        return false;
                    }
                    item = candidate;
                    return true;
                }

                if (!TryPrepareNodes(json, ownershipContext, ref jsonTokens, out var nodes, out error))
                    return false;
                if (nodes.Count > MaxEncodedItemNodes - encodedNodes)
                {
                    error = "item collection exceeds its cumulative node budget";
                    return false;
                }
                encodedNodes += nodes.Count;

                // Aggregate pure encoded evidence before invoking JsonUtility
                // or its native callbacks. Multi-worker containers remain valid
                // structural data; the optional multi-worker custody policy
                // decides separately whether it can admit that candidate.
                if (!TryAggregateClaims(nodes, out var aggregate, out error))
                    return false;
                if (installTarget.HasValue &&
                    !DecideCandidate(in aggregate, installTarget.Value, producer,
                        out producerFailure, out error))
                    return false;

                // No received _serialized_data reaches native JSONObject. Its
                // raw-quote parser can interpret delimiters inside item strings
                // differently from strict JSON. Decode each validated envelope
                // independently with recursion disabled, then attach exact children.
                var decodedItems = new HashSet<Item>();
                for (int i = 0; i < nodes.Count; i++)
                {
                    if (!ReceiveIsCurrent(isCurrent))
                    {
                        error = "captured receive lifetime changed before native Item decoding";
                        return false;
                    }
                    Item decoded = JsonUtility.FromJson<Item>(nodes[i].NativeJson);
                    if (!ReceiveIsCurrent(isCurrent))
                    {
                        error = "captured receive lifetime changed during native Item decoding";
                        return false;
                    }
                    if (!NativeItemStateBoundary.TryValidateForInstall(decoded, ownershipContext, out error))
                        return false;
                    if (!TryNormalizeDecodedTree(decoded, 1, out error))
                        return false;
                    if (!decodedItems.Add(decoded))
                    {
                        error = "native item decoder reused an item instance";
                        return false;
                    }
                    nodes[i].Decoded = decoded;
                }

                for (int i = 0; i < nodes.Count; i++)
                {
                    EncodedItemEntry entry = nodes[i];
                    for (int child = 0; child < entry.Children.Count; child++)
                        entry.Decoded.inventory.Add(nodes[entry.Children[child]].Decoded);
                }
                if (!TryNormalizeDecodedTree(nodes[0].Decoded, nodes.Count, out error))
                {
                    return false;
                }

                // Native callbacks are not an authority boundary. A supplied
                // claim cannot hide a worker/expression introduced while decoding.
                if (installTarget.HasValue &&
                    !NativeItemStateBoundary.TryValidateForInstall(nodes[0].Decoded,
                        installTarget.Value, in aggregate, producer,
                        out producerFailure, out error))
                    return false;
                claim = aggregate;

                item = nodes[0].Decoded;
                return true;
            }
            catch (Exception)
            {
                item = null;
                claim = default(ItemProducerClaim);
                error = "item JSON could not be decoded safely";
                return false;
            }
        }

        private static bool ReceiveIsCurrent(Func<bool> isCurrent)
        {
            if (isCurrent == null)
                return true;
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }

        private static bool TryAggregateClaims(List<EncodedItemEntry> nodes,
            out ItemProducerClaim claim, out string error)
        {
            claim = default(ItemProducerClaim);
            error = string.Empty;
            var aggregate = new ItemProducerClaimBuilder();
            for (int i = 0; i < nodes.Count; i++)
            {
                if (!aggregate.TryAdd(in nodes[i].Claim, out ItemProducerFailure failure))
                {
                    error = "item tree producer claim refused: " +
                        ItemProducerCustodyPolicy.Describe(failure);
                    return false;
                }
            }
            if (aggregate.TryBuild(out claim, out ItemProducerFailure finalFailure))
                return true;
            error = "item tree producer claim refused: " +
                ItemProducerCustodyPolicy.Describe(finalFailure);
            return false;
        }

        private static bool DecideCandidate(in ItemProducerClaim claim,
            ItemInstallTarget target, ItemProducerEvidence producer,
            out ItemProducerFailure failure, out string error)
        {
            error = string.Empty;
            if (ItemProducerCustodyPolicy.Decide(in claim, in target, producer, out failure))
                return true;
            error = "item producer custody refused: " + ItemProducerCustodyPolicy.Describe(failure);
            return false;
        }

        private static bool TryReadSerializedChildren(
            string json,
            ref int jsonTokenCount,
            ItemOwnershipContext ownershipContext,
            out string serializedChildren,
            out ItemProducerClaim claim,
            out string error)
        {
            serializedChildren = string.Empty;
            claim = default(ItemProducerClaim);
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(json) || !IsWithinUtf8Limit(json))
            {
                error = "encoded item is empty or exceeds its byte limit";
                return false;
            }

            return ItemJsonStateValidation.TryReadEnvelope(
                json, ownershipContext, ref jsonTokenCount, MaxJsonTokens,
                out serializedChildren, out claim, out error);
        }

        private static bool TryQueueSerializedChildren(
            string serializedChildren,
            int childDepth,
            List<int> childIndexes,
            List<EncodedItemEntry> nodes,
            Stack<int> pending,
            ref int jsonTokenCount,
            out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(serializedChildren))
                return true;
            if (childDepth > MaxSerializedItemDepth ||
                !IsWithinUtf8Limit(serializedChildren))
            {
                error = "serialized item children exceed their bounds";
                return false;
            }

            if (!ItemJsonSyntaxValidation.IsValid(serializedChildren, 2, out error))
            {
                bool valid = TryQueueNativeChildren(serializedChildren, childDepth,
                    childIndexes, nodes, pending, ref jsonTokenCount, out error);
                if (!valid && string.IsNullOrEmpty(error))
                    error = "serialized item children have invalid native wrappers";
                return valid;
            }

            using (var textReader = new StringReader(serializedChildren))
            using (var reader = new JsonTextReader(textReader))
            {
                reader.MaxDepth = 2;
                bool sawArray = false;
                bool arrayClosed = false;

                while (reader.Read())
                {
                    if (!TryCountJsonToken(ref jsonTokenCount, out error))
                        return false;
                    if (reader.TokenType == JsonToken.Comment)
                    {
                        error = "comments are not valid in item children";
                        return false;
                    }

                    if (!sawArray)
                    {
                        if (reader.TokenType != JsonToken.StartArray ||
                            reader.Depth != 0)
                        {
                            error = "item _serialized_data is not an array";
                            return false;
                        }

                        sawArray = true;
                        continue;
                    }

                    if (arrayClosed)
                    {
                        error = "serialized item children contain trailing data";
                        return false;
                    }

                    if (reader.TokenType == JsonToken.EndArray &&
                        reader.Depth == 0)
                    {
                        arrayClosed = true;
                        continue;
                    }

                    if (reader.TokenType != JsonToken.String ||
                        reader.Depth != 1 ||
                        string.IsNullOrWhiteSpace((string)reader.Value))
                    {
                        error = "serialized item child is not item JSON";
                        return false;
                    }

                    string childJson = (string)reader.Value;
                    if (!TryQueueChild(childJson, childDepth, childIndexes,
                            nodes, pending, out error))
                        return false;
                }

                if (!sawArray || !arrayClosed)
                {
                    error = "serialized item children are incomplete";
                    return false;
                }
            }

            return true;
        }

        private static bool TryQueueNativeChildren(
            string text, int childDepth, List<int> childIndexes,
            List<EncodedItemEntry> nodes, Stack<int> pending,
            ref int jsonTokenCount, out string error)
        {
            error = "item children are neither strict JSON nor native Item wrappers";
            int position = 0;
            SkipWhitespace(text, ref position);
            if (!Take(text, ref position, '[') ||
                !TryCountJsonToken(ref jsonTokenCount, out error))
                return false;
            SkipWhitespace(text, ref position);
            // Empty arrays already take the strict path. A native child is
            // exactly a raw, strict object between literal quotes. Never mix
            // this dialect with backslash-escaped JSON string wrappers.
            while (position < text.Length)
            {
                if (!Take(text, ref position, '"'))
                    return false;
                int start = position;
                if (!ItemJsonSyntaxValidation.TryReadObjectPrefix(
                        text, start, 32, out int end, out error))
                    return false;
                position = end;
                if (!Take(text, ref position, '"') ||
                    !TryCountJsonToken(ref jsonTokenCount, out error) ||
                    !TryQueueChild(text.Substring(start, end - start), childDepth,
                        childIndexes, nodes, pending, out error))
                    return false;
                SkipWhitespace(text, ref position);
                if (Take(text, ref position, ']'))
                {
                    SkipWhitespace(text, ref position);
                    if (position != text.Length)
                    {
                        error = "serialized item children contain trailing data";
                        return false;
                    }
                    return TryCountJsonToken(ref jsonTokenCount, out error);
                }
                if (!Take(text, ref position, ','))
                    return false;
                SkipWhitespace(text, ref position);
            }
            error = "serialized item children are incomplete";
            return false;
        }

        private static bool TryQueueChild(
            string json, int depth, List<int> childIndexes,
            List<EncodedItemEntry> nodes, Stack<int> pending, out string error)
        {
            error = string.Empty;
            if (childIndexes.Count >= MaxChildrenPerItem)
                error = "serialized item has too many children";
            else if (nodes.Count >= MaxEncodedItemNodes)
                error = "serialized item tree has too many nodes";
            else if (!IsWithinUtf8Limit(json))
                error = "serialized child item exceeds its byte limit";
            if (!string.IsNullOrEmpty(error))
                return false;
            int index = nodes.Count;
            nodes.Add(new EncodedItemEntry(json, depth));
            childIndexes.Add(index);
            pending.Push(index);
            return true;
        }

        private static string WithoutSerializedChildren(string json)
        {
            using (var input = new StringReader(json))
            using (var reader = new JsonTextReader(input))
            using (var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture))
            using (var writer = new JsonTextWriter(output))
            {
                reader.MaxDepth = 32;
                reader.DateParseHandling = DateParseHandling.None;
                while (reader.Read())
                {
                    bool children = reader.TokenType == JsonToken.PropertyName &&
                        reader.Depth == 1 && (string)reader.Value == "_serialized_data";
                    writer.WriteToken(reader, false);
                    if (children)
                    {
                        // This entire envelope has already passed strict grammar,
                        // field ownership and value validation. Skip only this
                        // root field's string; nested expressions remain untouched.
                        reader.Read();
                        writer.WriteValue(string.Empty);
                    }
                }
                writer.Flush();
                return output.ToString();
            }
        }

        private static bool Take(string text, ref int position, char expected)
        {
            if (position >= text.Length || text[position] != expected)
                return false;
            position++;
            return true;
        }

        private static void SkipWhitespace(string text, ref int position)
        {
            while (position < text.Length && (text[position] == ' ' ||
                text[position] == '\t' || text[position] == '\r' || text[position] == '\n'))
                position++;
        }

        private static bool TryNormalizeDecodedTree(
            Item root,
            int expectedNodeCount,
            out string error)
        {
            error = string.Empty;
            int decodedNodeCount = 0;
            var pending = new Stack<DecodedItemEntry>();
            pending.Push(new DecodedItemEntry(root, 0));

            while (pending.Count > 0)
            {
                DecodedItemEntry entry = pending.Pop();
                if (entry.Item == null)
                {
                    error = "decoded item tree contains a null item";
                    return false;
                }
                if (entry.Depth > MaxSerializedItemDepth)
                {
                    error = "decoded item tree exceeds its vanilla depth";
                    return false;
                }

                // Sparse/legacy JSON may not initialize native inline objects.
                // Do not publish an Item that ordinary game operations cannot
                // safely read, even if its present serialized fields were valid.
                if (entry.Item.GetParams() == null ||
                    entry.Item.GetParams().Types == null ||
                    entry.Item.self_chance == null ||
                    entry.Item.common_chance == null ||
                    entry.Item.multiquality_items == null)
                {
                    error = "decoded item has missing required state";
                    return false;
                }

                decodedNodeCount++;
                if (decodedNodeCount > MaxEncodedItemNodes)
                {
                    error = "decoded item tree has too many nodes";
                    return false;
                }

                if (entry.Item.inventory == null)
                    entry.Item.inventory = new List<Item>();
                if (entry.Item.secondary_inventory == null)
                    entry.Item.secondary_inventory = new List<Item>();
                if (entry.Item.inventory.Count > MaxChildrenPerItem ||
                    entry.Item.secondary_inventory.Count > MaxChildrenPerItem)
                {
                    error = "decoded item has too many children";
                    return false;
                }

                if (!TryPushDecodedChildren(
                        pending,
                        entry.Item.secondary_inventory,
                        entry.Depth + 1,
                        out error) ||
                    !TryPushDecodedChildren(
                        pending,
                        entry.Item.inventory,
                        entry.Depth + 1,
                        out error))
                {
                    return false;
                }
            }

            if (decodedNodeCount != expectedNodeCount)
            {
                error = "decoded item tree does not match its encoding";
                return false;
            }

            return true;
        }

        private static bool TryPushDecodedChildren(
            Stack<DecodedItemEntry> pending,
            List<Item> children,
            int depth,
            out string error)
        {
            error = string.Empty;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                if (children[i] == null)
                {
                    error = "decoded item tree contains a null child";
                    return false;
                }

                pending.Push(new DecodedItemEntry(children[i], depth));
            }

            return true;
        }

        private static bool TryCountJsonToken(
            ref int jsonTokenCount,
            out string error)
        {
            jsonTokenCount++;
            if (jsonTokenCount > MaxJsonTokens)
            {
                error = "item JSON has too many tokens";
                return false;
            }

            error = string.Empty;
            return true;
        }

        private static bool IsWithinUtf8Limit(string value)
        {
            return value != null &&
                   Encoding.UTF8.GetByteCount(value) <= MaxEncodedItemUtf8Bytes;
        }

    }
}
