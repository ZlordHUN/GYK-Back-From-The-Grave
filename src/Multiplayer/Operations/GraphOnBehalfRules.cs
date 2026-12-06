using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The reviewed object graphs that a member's start hands to the host (note GB; decisions 106, 111, 113). Each graph
    /// was classified from its asset: grave_exhume and on_craft_finished_steep_yellow_bl_R have no personal node, and
    /// soul_extractor has no personal node either. body_spawn is not here: its personal part depends on its own dialogue
    /// (note GA), so it takes the guest-scene pattern instead.
    /// </summary>
    internal static class GraphOnBehalfGraphs
    {
        public const string GraveExhume = "grave_exhume";
        public const string SteepYellowBlockageR = "on_craft_finished_steep_yellow_bl_R";
        public const string SoulExtractor = "soul_extractor";

        /// <summary>The default event name that an attached script receives on an interaction.</summary>
        public const string InteractionEvent = "interaction";

        /// <summary>True for a graph started by an object's script_after_hp_0 (zero-health terminal, decision 106).</summary>
        public static bool IsZeroHpGraph(string scriptName)
        {
            return scriptName == GraveExhume || scriptName == SteepYellowBlockageR;
        }

        /// <summary>True for the graph that an object's attached script runs on its default interaction event.</summary>
        public static bool IsInteractionGraph(string scriptName)
        {
            return scriptName == SoulExtractor;
        }
    }

    /// <summary>
    /// The one parameter that the soul_extractor graph reads to tell a Global Craft Control extraction from a hand-started one
    /// (P2EH-S3). Its only writer in the game's code is <c>SoulExtractorGUI.StartExtractionCraft</c>, which sets it to 1 after
    /// starting the craft when the object's gratitude flag is set; the graph reads it at the craft's end event and sets it back
    /// to 0. A guest's Global Control start sets it on the guest's copy only, and the host's copy runs the graph, so the host
    /// sets it where it finishes the craft.
    /// </summary>
    internal static class SoulExtractorGlobalControl
    {
        public const string Parameter = "craft_started_from_gc";

        /// <summary>The end event of the soul extraction crafts, and the only event the soul_extractor graph handles.</summary>
        public const string EndEvent = "extract_soul";

        /// <summary>
        /// True when the host marks the flag before the craft's end event: an online host, outside an observer replay, whose
        /// finishing craft is a gratitude (Global Control) extraction ending in <see cref="EndEvent"/> on an object that
        /// carries the soul extractor's script, and whose flag is not already set. A hand-started extraction and every other
        /// craft end stay native.
        /// </summary>
        public static bool ShouldMark(bool isOnlineHost, bool replayCaused, string endEvent, string attachedScript,
            bool isGratitude, bool flagAlreadySet)
        {
            return isOnlineHost && !replayCaused && isGratitude && !flagAlreadySet && endEvent == EndEvent &&
                   attachedScript == GraphOnBehalfGraphs.SoulExtractor;
        }
    }

    /// <summary>What the host reads of one object on its own copy, for the checks of a request.</summary>
    internal sealed class GraphOnBehalfObjectFacts
    {
        public GraphOnBehalfObjectFacts(string attachedScript, string afterHp0)
        {
            AttachedScript = attachedScript ?? string.Empty;
            AfterHp0 = afterHp0 ?? string.Empty;
        }

        /// <summary>The object's attached_script name, or the empty string.</summary>
        public string AttachedScript { get; }

        /// <summary>The object's script_after_hp_0 value, or the empty string.</summary>
        public string AfterHp0 { get; }
    }

    /// <summary>
    /// The host's live reads and its one on-behalf run for graph.onbehalf:v1. The host's copy runs the graph once. A
    /// composition without installed seams refuses every request.
    /// </summary>
    internal interface IGraphOnBehalfHostStations
    {
        /// <summary>Reads the object with this unique ID on the host's copy. False when it does not resolve or its ID differs.</summary>
        bool TryReadObject(long objectUniqueId, string objectId, out GraphOnBehalfObjectFacts facts);

        /// <summary>The member the host granted this object's zero-health death to (decision 106). False when no grant stands.</summary>
        bool TryReadDeathWinner(long objectUniqueId, string objectId, out ulong winner);

        /// <summary>Starts the object's script_after_hp_0 graph on the host's copy, once, in the on-behalf scope.</summary>
        bool TryRunZeroHp(long objectUniqueId, string scriptName);

        /// <summary>Fires the default interaction event into the object's attached script on the host's copy, once.</summary>
        bool TryRunInteraction(long objectUniqueId);
    }

    /// <summary>
    /// The host's installed seams for graph.onbehalf:v1 (note GB). A composition without installed seams refuses every request.
    /// </summary>
    internal static class GraphOnBehalfHostSeams
    {
        private static IGraphOnBehalfHostStations installed = new RefusingStations();

        public static IGraphOnBehalfHostStations Current => installed;

        public static void Install(IGraphOnBehalfHostStations stations)
        {
            installed = stations ?? new RefusingStations();
        }

        private sealed class RefusingStations : IGraphOnBehalfHostStations
        {
            public bool TryReadObject(long objectUniqueId, string objectId, out GraphOnBehalfObjectFacts facts)
            {
                facts = null;
                return false;
            }

            public bool TryReadDeathWinner(long objectUniqueId, string objectId, out ulong winner)
            {
                winner = 0UL;
                return false;
            }

            public bool TryRunZeroHp(long objectUniqueId, string scriptName) => false;

            public bool TryRunInteraction(long objectUniqueId) => false;
        }
    }

    /// <summary>The host's session book for graph.onbehalf:v1: one record per granted request and one per zero-health death.</summary>
    internal sealed class GraphOnBehalfBook
    {
        private readonly Dictionary<RequestKey, byte> records = new Dictionary<RequestKey, byte>();
        private readonly HashSet<string> consumedDeaths = new HashSet<string>(StringComparer.Ordinal);

        internal GraphOnBehalfBook(ulong sessionEpoch)
        {
            SessionEpoch = sessionEpoch;
        }

        internal ulong SessionEpoch { get; }

        internal int RecordCount => records.Count;

        internal int DeathCount => consumedDeaths.Count;

        internal bool TryGetRecord(ulong senderSteamId, ulong nonce, out byte code)
        {
            return records.TryGetValue(new RequestKey(senderSteamId, nonce), out code);
        }

        internal void Record(ulong senderSteamId, ulong nonce, byte code)
        {
            records[new RequestKey(senderSteamId, nonce)] = code;
        }

        /// <summary>True when this death had no granted run yet; the death is then consumed.</summary>
        internal bool TryConsumeDeath(long objectUniqueId, string objectId)
        {
            return consumedDeaths.Add(DeathKey(objectUniqueId, objectId));
        }

        internal bool IsDeathConsumed(long objectUniqueId, string objectId)
        {
            return consumedDeaths.Contains(DeathKey(objectUniqueId, objectId));
        }

        /// <summary>Drops the records of a departed peer, so a later session of that peer starts afresh.</summary>
        internal int ReleasePeer(ulong senderSteamId)
        {
            var gone = new List<RequestKey>();
            foreach (RequestKey key in records.Keys)
            {
                if (key.SenderSteamId == senderSteamId)
                    gone.Add(key);
            }

            foreach (RequestKey key in gone)
                records.Remove(key);
            return gone.Count;
        }

        private static string DeathKey(long objectUniqueId, string objectId)
        {
            return objectUniqueId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + objectId;
        }

        private struct RequestKey : IEquatable<RequestKey>
        {
            internal RequestKey(ulong senderSteamId, ulong nonce)
            {
                SenderSteamId = senderSteamId;
                Nonce = nonce;
            }

            internal ulong SenderSteamId { get; }

            internal ulong Nonce { get; }

            public bool Equals(RequestKey other) => SenderSteamId == other.SenderSteamId && Nonce == other.Nonce;

            public override bool Equals(object obj) => obj is RequestKey other && Equals(other);

            public override int GetHashCode() => unchecked((int)(SenderSteamId * 31UL + Nonce));
        }
    }

    /// <summary>
    /// The member's hold and the host's decision for graph.onbehalf:v1 (note GB; decisions 106 and 111).
    /// </summary>
    internal static class GraphOnBehalfAuthority
    {
        /// <summary>
        /// The member holds a zero-health start only on a member's game, outside an observer replay, when the started graph
        /// is reviewed and the object's script_after_hp_0 names that graph.
        /// </summary>
        public static bool ShouldHoldZeroHp(bool memberSession, bool replayCaused, string scriptName, string objectAfterHp0)
        {
            return memberSession && !replayCaused && GraphOnBehalfGraphs.IsZeroHpGraph(scriptName) &&
                   objectAfterHp0 == scriptName;
        }

        /// <summary>
        /// The member holds only the default "interaction" event of its own soul extractor, with no queued event waiting,
        /// outside an observer replay. Other events, delayed events and other objects run natively.
        /// </summary>
        public static bool ShouldHoldInteraction(bool memberSession, bool replayCaused, string eventId, float delay,
            string attachedScript, int queuedEvents)
        {
            return memberSession && !replayCaused && eventId == GraphOnBehalfGraphs.InteractionEvent && delay == 0f &&
                   GraphOnBehalfGraphs.IsInteractionGraph(attachedScript) && queuedEvents == 0;
        }

        /// <summary>
        /// Decides one request on the host. A resend of a granted request is answered from its record. A zero-health start
        /// needs the object to carry that script, the sender to be the death's granted winner, and the death not to have run
        /// before. An interaction needs the object to carry the soul extractor's script. A granted run happens once, on the
        /// host's copy, and is recorded. A refusal changes nothing.
        /// </summary>
        public static bool TryDecide(GraphOnBehalfBook book, IGraphOnBehalfHostStations stations, ulong senderSteamId,
            byte kind, long objectUniqueId, string objectId, string scriptName, ulong nonce)
        {
            if (book == null || stations == null || !GraphOnBehalfWire.IsKind(kind))
                return false;
            if (book.TryGetRecord(senderSteamId, nonce, out byte recorded))
                return recorded == GraphOnBehalfWire.GrantedCode;
            if (!stations.TryReadObject(objectUniqueId, objectId, out GraphOnBehalfObjectFacts facts) || facts == null)
                return false;

            if (kind == GraphOnBehalfWire.KindZeroHpStart)
            {
                if (!GraphOnBehalfGraphs.IsZeroHpGraph(scriptName) || facts.AfterHp0 != scriptName)
                    return false;
                if (!stations.TryReadDeathWinner(objectUniqueId, objectId, out ulong winner) || winner != senderSteamId)
                    return false;
                if (book.IsDeathConsumed(objectUniqueId, objectId))
                    return false;
                if (!stations.TryRunZeroHp(objectUniqueId, scriptName))
                    return false;
                book.TryConsumeDeath(objectUniqueId, objectId);
                book.Record(senderSteamId, nonce, GraphOnBehalfWire.GrantedCode);
                return true;
            }

            if (!GraphOnBehalfGraphs.IsInteractionGraph(scriptName) || facts.AttachedScript != scriptName)
                return false;
            if (!stations.TryRunInteraction(objectUniqueId))
                return false;
            book.Record(senderSteamId, nonce, GraphOnBehalfWire.GrantedCode);
            return true;
        }
    }
}
