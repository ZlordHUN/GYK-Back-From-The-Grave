using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Field/shape gate for world-object snapshots, not network authority.
    /// Callers retain sender, identity, placement and lifecycle authorization.
    /// Items are decoded separately so native outer JSON never recursively
    /// processes an unchecked Item or its legacy quoted child representation.
    /// </summary>
    internal static partial class NativeSerializableWgoBoundary
    {
        internal static long NativeWgoCaptureStageCompletedCalls;
        internal static long NativeWgoCaptureStageElapsedStopwatchTicks;

        internal static bool TryCapture(
            WorldGameObject wgo, out SerializableWGO serialized, out string json, out string error)
        {
            return TryCapture(wgo, out serialized, out json, out error, out _);
        }

        /// <summary>
        /// True when <paramref name="wgo"/> captured here is exactly
        /// <paramref name="sentJson"/>. A capture this game refuses counts as
        /// different. Reads only; the live object is never changed.
        /// </summary>
        internal static bool CapturesAs(WorldGameObject wgo, string sentJson)
        {
            if (wgo == null || string.IsNullOrEmpty(sentJson)) return false;
            return TryCapture(wgo, out _, out string json, out _) &&
                string.Equals(json, sentJson, StringComparison.Ordinal);
        }

        /// <summary>
        /// <paramref name="cleanedParameters"/> is empty unless the sent copy
        /// dropped parameter entries the game never reads (see
        /// CleanUnreadParameterKeys); then it says which.
        /// </summary>
        internal static bool TryCapture(
            WorldGameObject wgo, out SerializableWGO serialized, out string json, out string error,
            out string cleanedParameters)
        {
            serialized = default(SerializableWGO);
            json = null;
            error = string.Empty;
            cleanedParameters = string.Empty;
            try
            {
                if (!TryValidateCaptureSource(wgo, out error)) return false;
                serialized = SerializableWGO.FromWGO(wgo);
                if (TryEncode(serialized, JsonUtility.ToJson, out json, out error)) return true;
                if (error == null ||
                    error.IndexOf(UnreadParameterKeysError, StringComparison.Ordinal) < 0)
                    return false;
                // The game's own world data can repeat a parameter key, hold an
                // empty one, or list a key it keeps in a dedicated field. Only the
                // sent copy drops those entries; the result passes the same
                // strict validation, and the live object is never changed.
                string firstError = error;
                string cleaned = string.Empty;
                if (TryEncode(serialized, value =>
                        {
                            string text = null;
                            string dropped = string.Empty;
                            CleanUnreadParameterKeys(JsonUtility.ToJson(value), ref text, ref dropped);
                            cleaned = dropped;
                            return text;
                        },
                        out json, out error) && !string.IsNullOrEmpty(cleaned))
                {
                    cleanedParameters = cleaned;
                    return true;
                }
                json = null;
                error = firstError;
                return false;
            }
            catch (Exception) { error = "native WGO capture failed"; json = null; return false; }
        }

        private const string UnreadParameterKeysError = "item parameters have duplicate or shadowed keys";

        /// <summary>
        /// Sets <paramref name="cleanedJson"/> to the document without the
        /// parameter entries the game never reads, and <paramref name="dropped"/>
        /// to what was dropped. Leaves both unchanged when nothing was dropped.
        /// Implemented in NativeSerializableWgoBoundary.ParameterCleanup.cs.
        /// </summary>
        static partial void CleanUnreadParameterKeys(string json, ref string cleanedJson,
            ref string dropped);

        internal static bool TryValidateCaptureSource(WorldGameObject wgo, out string error)
        {
            return TryValidateCaptureSource(wgo, null, out error);
        }

        internal static bool TryValidateCaptureSource(WorldGameObject wgo,
            Func<bool> continuation, out string error)
        {
            return TryValidateCaptureSource(wgo, continuation, null, out error);
        }

        /// <summary>
        /// Admission of one capture source under a capture continuation.
        /// <paramref name="continuation"/> is the full fence. It runs at the
        /// entry of this object, after the native null/player read, and after
        /// every stage that executes game code. <paramref name="continuationEnvelope"/>
        /// is the callback-free envelope of the same capture: only the checks
        /// that follow managed validation of data already read run it. It may
        /// be null, and then every check runs the full fence.
        /// </summary>
        internal static bool TryValidateCaptureSource(WorldGameObject wgo,
            Func<bool> continuation, Func<bool> continuationEnvelope,
            out string error)
        {
            error = string.Empty;
            try
            {
                if (!CaptureMayContinue(continuation, null, out error)) return false;
                if (wgo == null || wgo.is_player) return false;
                string stageError = string.Empty;
                // The schema check is managed validation, but it follows the
                // native null/player read: its entry check is the full fence.
                if (!RunCaptureStage(continuation, continuationEnvelope, true, false,
                        () => WgoStateSchema.EnsureCoverage(out stageError), ref stageError,
                        out error)) return false;
                // The item tree walk calls the game's Item.GetParams accessor.
                if (!RunCaptureStage(continuation, continuationEnvelope, false, true,
                        () => NativeItemStateBoundary.TryValidateForInstall(wgo.data,
                            ItemOwnershipContext.CampaignWorldState, out stageError), ref stageError,
                        out error)) return false;
                // FromWGO may serialize the NPC animator and add a chunk
                // component. Admit referenced records before either callback.
                SerializableWGO.SerializableCraft craft = default(SerializableWGO.SerializableCraft);
                if (!RunCaptureStage(continuation, continuationEnvelope, false, true, () =>
                    {
                        craft = wgo.components.craft.GetSerializedCraftComponent();
                        return true;
                    }, ref stageError, out error)) return false;
                // Its used-item list is a list of Item, validated like the tree.
                if (!RunCaptureStage(continuation, continuationEnvelope, false, true,
                        () => WgoStateSchema.ValidateNativeValue(craft,
                            typeof(SerializableWGO.SerializableCraft), out stageError), ref stageError,
                        out error)) return false;
                SerializableWGO references = default(SerializableWGO);
                if (!RunCaptureStage(continuation, continuationEnvelope, false, true, () =>
                    {
                        wgo.AdditionalSerialize(ref references);
                        return true;
                    }, ref stageError, out error)) return false;
                // Event ids and delays are managed lists of string and float.
                if (!RunCaptureStage(continuation, continuationEnvelope, false, false,
                        () => WgoStateSchema.ValidateNativeValue(references.events_as_class,
                            typeof(WorldGameObject.SerializableEvents), out stageError), ref stageError,
                        out error)) return false;
                // Static props need no animator. Match the native NPC-only
                // capture branch instead of requiring an animation component.
                bool isNpc = false;
                if (wgo.obj_def != null && !RunCaptureStage(continuation,
                        continuationEnvelope, false, true, () =>
                    {
                        isNpc = wgo.obj_def.IsNPC();
                        return true;
                    }, ref stageError, out error)) return false;
                // The stored animator parameters are managed scalar lists.
                if (isNpc && !RunCaptureStage(continuation, continuationEnvelope,
                        false, false,
                        () => WgoStateSchema.ValidateNativeValue(wgo.components.animator.stored_state,
                            typeof(SerializableAnimatorParameters), out stageError), ref stageError,
                        out error)) return false;
                if (!CaptureMayContinue(continuation, continuationEnvelope, out error)) return false;
                return true;
            }
            catch (Exception)
            {
                // Observe retirement even when a callback throws. The caller
                // also retires its capture scope on this refusal path.
                CaptureMayContinue(continuation, out _);
                error = "native WGO capture source failed admission";
                return false;
            }
        }

        /// <summary>
        /// One stage of a capture source. <paramref name="fullBefore"/> and
        /// <paramref name="fullAfter"/> say whether the full fence runs at
        /// that check. The other checks of a stage use the callback-free
        /// envelope: nothing callback-capable runs between a check and the one
        /// before it, or after a stage that is only managed validation.
        /// </summary>
        private static bool RunCaptureStage(Func<bool> continuation,
            Func<bool> continuationEnvelope, bool fullBefore, bool fullAfter,
            Func<bool> stage, ref string stageError, out string error)
        {
            if (!CaptureMayContinue(continuation, fullBefore ? null : continuationEnvelope,
                    out error)) return false;
            stageError = string.Empty;
            bool admitted;
            try
            {
                long started = Stopwatch.GetTimestamp();
                try { admitted = stage(); }
                finally
                {
                    long elapsed = Stopwatch.GetTimestamp() - started;
                    Interlocked.Increment(ref NativeWgoCaptureStageCompletedCalls);
                    Interlocked.Add(ref NativeWgoCaptureStageElapsedStopwatchTicks,
                        elapsed);
                }
            }
            catch (Exception)
            {
                CaptureMayContinue(continuation, out _);
                throw;
            }
            if (!CaptureMayContinue(continuation, fullAfter ? null : continuationEnvelope,
                    out error)) return false;
            error = stageError;
            return admitted;
        }

        private static bool CaptureMayContinue(Func<bool> continuation, out string error) =>
            CaptureMayContinue(continuation, null, out error);

        /// <summary>
        /// Runs the full fence, or the callback-free envelope of the same
        /// capture when <paramref name="continuationEnvelope"/> is supplied.
        /// A refused envelope also runs the full fence once, so the refusal
        /// retires the capture exactly as the full fence's own refusal does.
        /// </summary>
        private static bool CaptureMayContinue(Func<bool> continuation,
            Func<bool> continuationEnvelope, out string error)
        {
            error = string.Empty;
            if (continuation == null) return true;
            try
            {
                if (continuationEnvelope == null)
                {
                    if (continuation()) return true;
                }
                else
                {
                    bool current;
                    try { current = continuationEnvelope(); }
                    catch (Exception) { current = false; }
                    if (current) return true;
                    continuation();
                }
            }
            catch (Exception) { }
            error = "WGO capture continuation is obsolete";
            return false;
        }

        internal static bool TryEncode(SerializableWGO serialized, Func<object, string> encode,
            out string json, out string error)
        {
            json = null;
            if (!TryValidateForInstall(serialized, out error) || encode == null) return false;
            try
            {
                string candidate = encode(serialized);
                if (!WgoStateSchema.TryRead(candidate, out _, out error)) return false;
                json = candidate;
                return true;
            }
            catch (Exception) { error = "native WGO codec failed"; return false; }
        }

        internal static bool TryDeserialize(string json, long expectedUid, string expectedObjId,
            out SerializableWGO serialized, out string error)
        {
            return TryDeserialize(json, expectedUid, expectedObjId,
                text => JsonUtility.FromJson<SerializableWGO>(text), out serialized, out error);
        }

        internal static bool TryDeserialize(string json, long expectedUid, string expectedObjId,
            Func<string, SerializableWGO> decode, out SerializableWGO serialized, out string error)
        {
            serialized = default(SerializableWGO);
            error = string.Empty;
            try
            {
                if (!WgoStateSchema.EnsureCoverage(out error) ||
                    !WgoStateSchema.TryRead(json, out JObject root, out error)) return false;
                if ((long)root["unique_id"] != expectedUid ||
                    !string.Equals((string)root["obj_id"], expectedObjId, StringComparison.Ordinal))
                { error = "WGO packet and serialized identity differ"; return false; }

                // Preserve vanilla legacy precedence, but never send either
                // encoded Item representation through the outer native decoder.
                string itemJson = (string)root["item_data"];
                if (string.IsNullOrEmpty(itemJson) && root["item"] is JObject)
                    itemJson = root["item"].ToString(Formatting.None);
                root.Remove("item");
                root.Remove("item_data");
                var craft = root["craft"] as JObject;
                var used = craft?["cur_craft_items_used"] as JArray;
                craft?.Remove("cur_craft_items_used");

                Item item = null;
                if (!string.IsNullOrEmpty(itemJson) && !BoundedItemJson.TryDeserialize(itemJson, false,
                        ItemOwnershipContext.CampaignWorldState, out item, out error)) return false;
                List<Item> craftItems = null;
                if (used != null)
                {
                    craftItems = new List<Item>(used.Count);
                    foreach (JToken token in used)
                    {
                        if (!BoundedItemJson.TryDeserialize(token.ToString(Formatting.None), false,
                                ItemOwnershipContext.CampaignWorldState, out Item child, out error)) return false;
                        craftItems.Add(child);
                    }
                }
                if (decode == null) { error = "WGO native decoder is unavailable"; return false; }
                SerializableWGO candidate = decode(root.ToString(Formatting.None));
                candidate.item = item;
                candidate.item_data = null;
                candidate.craft.cur_craft_items_used = craftItems;
                if (candidate.unique_id != expectedUid ||
                    !string.Equals(candidate.obj_id, expectedObjId, StringComparison.Ordinal) ||
                    !TryValidateForInstall(candidate, out error))
                { if (string.IsNullOrEmpty(error)) error = "native WGO decoder changed identity"; return false; }
                serialized = candidate;
                return true;
            }
            catch (Exception) { error = "WGO JSON could not be decoded safely"; return false; }
        }

        internal static bool TryValidateForInstall(SerializableWGO serialized, out string error)
        {
            return TryValidateForInstallCore(serialized, requireIdentity: true, out error);
        }

        /// <summary>
        /// Shape and nested-ownership admission for a discarded cold native
        /// template placeholder. Only its empty identity is ignored; callers
        /// must still account for the record in whole-map bounds and budgets.
        /// </summary>
        internal static bool TryValidateColdTemplatePlaceholder(
            SerializableWGO serialized, out string error)
        {
            return TryValidateForInstallCore(serialized, requireIdentity: false, out error);
        }

        private static bool TryValidateForInstallCore(SerializableWGO serialized,
            bool requireIdentity, out string error)
        {
            if (!WgoStateSchema.EnsureCoverage(out error) ||
                !WgoStateSchema.ValidateNativeValue(serialized, typeof(SerializableWGO), out error)) return false;
            if (!string.IsNullOrEmpty(serialized.item_data))
            { error = "legacy WGO item must pass the bounded decoder before installation"; return false; }
            if (!WgoStateSchema.ValidateAnimatorJson(serialized.anim_state_json, out error)) return false;
            if (serialized.idle_serialized && serialized.idle == null)
            { error = "native WGO serialized idle state is missing"; return false; }
            if (serialized.events_as_class != null &&
                (serialized.events_as_class.event_ids == null || serialized.events_as_class.event_delays == null ||
                 serialized.events_as_class.event_ids.Count != serialized.events_as_class.event_delays.Count))
            { error = "native WGO event ids and delays are missing or differ in length"; return false; }
            if (requireIdentity && (string.IsNullOrEmpty(serialized.obj_id) || serialized.obj_id == "0"))
            { error = "WGO identity is empty or destructive"; return false; }
            return true;
        }

        internal static bool TryValidateTarget(WorldGameObject target, out string error)
        {
            error = string.Empty;
            if (target == null) return true;
            if (target.is_player || target.GetComponent<PlayerComponent>() != null)
            { error = "campaign WGO state cannot replace a player"; return false; }
            return NativeItemStateBoundary.TryValidateForInstall(target.data,
                ItemOwnershipContext.CampaignWorldState, out error);
        }
    }
}
