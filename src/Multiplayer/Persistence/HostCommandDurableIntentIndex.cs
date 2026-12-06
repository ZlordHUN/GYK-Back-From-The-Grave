using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Where a durable host command intent stands. Running is the marker the
    /// index writes before a handler runs. Applied holds the terminal receipt.
    /// Unknown is an attempt that may or may not have changed the host.
    /// </summary>
    public enum HostCommandDurableIntentState : byte
    {
        Running = 1,
        Applied = 2,
        Unknown = 3
    }

    /// <summary>
    /// Why the durable intent index refused a call. The set is closed and
    /// carries no peer-written text, so it is safe to log.
    /// </summary>
    public enum HostCommandDurableIntentFailure : byte
    {
        None = 0,

        /// <summary>A field is missing or malformed: campaign, intent, route, fingerprint or operation.</summary>
        InvalidRequest = 1,

        /// <summary>The authenticated sender is not the claimed actor, or is zero.</summary>
        SenderMismatch = 2,

        /// <summary>The index did not load from its store, or a store write failed. Nothing runs.</summary>
        StoreUnavailable = 3,

        /// <summary>No room for a new intent, for the campaign or for the actor. Nothing is evicted.</summary>
        Capacity = 4,

        /// <summary>The intent is remembered for another route or another payload.</summary>
        Conflict = 5,

        /// <summary>The intent is remembered and its first attempt has not ended.</summary>
        Running = 6,

        /// <summary>The intent is remembered and its first attempt ended, or crashed, with an unknown outcome.</summary>
        Indeterminate = 7,

        /// <summary>The intent is remembered and applied; its stored terminal receipt is the answer.</summary>
        Replay = 8,

        /// <summary>No running marker exists for this intent, so no result can be recorded for it.</summary>
        NoRunningMarker = 9,

        /// <summary>The receipt has a shape the durable record cannot express yet (rejected, no-mutation or parented).</summary>
        UnsupportedReceipt = 10,

        /// <summary>The receipt names a different campaign, sender, actor, route, payload or operation than the marker.</summary>
        ReceiptMismatch = 11,

        /// <summary>The receipt passed the binding checks but the persistence record refused it.</summary>
        InvalidTerminal = 12
    }

    /// <summary>
    /// One durable intent record. Its key is the persistence layer's
    /// ActorOperationKey: campaign GUID, actor and intent (decision Q3, option
    /// a). The sender is the authenticated transport sender that started the
    /// command, and the route is the handler token the command was sent under.
    /// A record in the Applied state holds the terminal receipt; a Running or
    /// Unknown record holds none.
    /// </summary>
    public sealed class HostCommandDurableIntentRecord
    {
        public const int MaximumRouteCharacters = 128;
        public const int FingerprintBytes = 32;

        private readonly byte[] payloadFingerprint;

        private HostCommandDurableIntentRecord(
            ActorOperationKey key,
            ulong senderSteamId,
            string route,
            byte[] payloadFingerprint,
            ulong firstOperationId,
            HostCommandDurableIntentState state,
            ActorOperationTerminalReceipt terminal)
        {
            Key = key;
            SenderSteamId = senderSteamId;
            Route = route;
            this.payloadFingerprint = (byte[])payloadFingerprint.Clone();
            FirstOperationId = firstOperationId;
            State = state;
            Terminal = terminal;
        }

        public ActorOperationKey Key { get; }
        public ulong SenderSteamId { get; }
        public string Route { get; }
        public ulong FirstOperationId { get; }
        public HostCommandDurableIntentState State { get; }

        /// <summary>The terminal receipt of an Applied record; null otherwise.</summary>
        public ActorOperationTerminalReceipt Terminal { get; }

        public byte[] GetPayloadFingerprint()
        {
            return (byte[])payloadFingerprint.Clone();
        }

        /// <summary>
        /// Validate one record. The sender must be the actor, the route and the
        /// fingerprint must be present, the first operation must be non-zero,
        /// and only an Applied record may carry a terminal receipt, which must
        /// belong to the same key.
        /// </summary>
        public static bool TryCreate(
            ActorOperationKey key,
            ulong senderSteamId,
            string route,
            byte[] payloadFingerprint,
            ulong firstOperationId,
            HostCommandDurableIntentState state,
            ActorOperationTerminalReceipt terminal,
            out HostCommandDurableIntentRecord record)
        {
            record = null;
            if (key == null ||
                senderSteamId == 0UL ||
                senderSteamId != key.ActorSteamId ||
                string.IsNullOrEmpty(route) ||
                route.Length > MaximumRouteCharacters ||
                payloadFingerprint == null ||
                payloadFingerprint.Length != FingerprintBytes ||
                firstOperationId == 0UL)
            {
                return false;
            }

            switch (state)
            {
                case HostCommandDurableIntentState.Running:
                case HostCommandDurableIntentState.Unknown:
                    if (terminal != null)
                        return false;
                    break;
                case HostCommandDurableIntentState.Applied:
                    if (terminal == null || !key.Equals(terminal.Key))
                        return false;
                    break;
                default:
                    return false;
            }

            record = new HostCommandDurableIntentRecord(
                key,
                senderSteamId,
                route,
                payloadFingerprint,
                firstOperationId,
                state,
                terminal);
            return true;
        }

        internal HostCommandDurableIntentRecord AsUnknown()
        {
            return new HostCommandDurableIntentRecord(
                Key,
                SenderSteamId,
                Route,
                payloadFingerprint,
                FirstOperationId,
                HostCommandDurableIntentState.Unknown,
                null);
        }
    }

    /// <summary>
    /// The persistence seam for the durable intent index. An implementation
    /// stores whole records keyed by their ActorOperationKey. Nothing in play
    /// implements it yet: the first durable route supplies the real store, and
    /// tests use a fake.
    /// </summary>
    public interface IHostCommandDurableIntentStore
    {
        /// <summary>Read every stored record. False means the store could not read them all.</summary>
        bool TryReadAll(out HostCommandDurableIntentRecord[] records);

        /// <summary>
        /// Insert or replace the record with the same key. False means the
        /// write may or may not have reached the store. The index then refuses
        /// the step, so the handler does not run; a marker that did reach the
        /// store reads back as Unknown on the next load.
        /// </summary>
        bool TryWrite(HostCommandDurableIntentRecord record);
    }

    /// <summary>
    /// Durable memory of host command intents, written before a handler runs.
    /// Its rules:
    /// <list type="bullet">
    /// <item>A new intent is written as Running before the handler starts. If
    /// that write fails, the handler does not run.</item>
    /// <item>A terminal receipt is written as Applied only after it binds to the
    /// marker's route, sender, actor, campaign, payload and first operation.
    /// Any mismatch is refused and the marker stays Running.</item>
    /// <item>A marker found on load with no terminal is an attempt that may have
    /// crashed. It reads as Unknown, so the intent is refused as Indeterminate
    /// and never as New.</item>
    /// <item>A full index refuses a new intent as Capacity. It never evicts.</item>
    /// <item>A store that fails to load leaves the index unusable. Every call
    /// is refused, so nothing runs without its memory.</item>
    /// </list>
    /// Nothing in play calls this type. The dispatcher still uses the memory
    /// intent ledger, and the route catalog declares no route Durable.
    /// Not synchronized: one thread owns it, as the ledger does.
    /// </summary>
    public sealed class HostCommandDurableIntentIndex
    {
        private readonly IHostCommandDurableIntentStore store;
        private readonly Dictionary<ActorOperationKey, HostCommandDurableIntentRecord> records =
            new Dictionary<ActorOperationKey, HostCommandDurableIntentRecord>();
        private readonly int capacity;
        private readonly int perActorCapacity;
        private readonly bool loaded;

        public HostCommandDurableIntentIndex(IHostCommandDurableIntentStore store)
            : this(
                store,
                ActorOperationReceiptGate.DefaultCapacity,
                ActorOperationReceiptGate.DefaultPerActorCapacity)
        {
        }

        public HostCommandDurableIntentIndex(
            IHostCommandDurableIntentStore store,
            int capacity,
            int perActorCapacity)
        {
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            if (capacity <= 0 || capacity > ActorOperationReceiptGate.MaximumCapacity)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            if (perActorCapacity <= 0 || perActorCapacity > capacity)
                throw new ArgumentOutOfRangeException(nameof(perActorCapacity));

            this.store = store;
            this.capacity = capacity;
            this.perActorCapacity = perActorCapacity;
            loaded = TryLoad();
        }

        /// <summary>How many intents the index may hold.</summary>
        public int Capacity => capacity;

        /// <summary>How many of them one actor may hold.</summary>
        public int PerActorCapacity => perActorCapacity;

        /// <summary>How many records are held now, in any state.</summary>
        public int Count => records.Count;

        /// <summary>False when the store failed to load; every call is then refused.</summary>
        public bool IsLoaded => loaded;

        /// <summary>The held record for one key, in its in-memory state.</summary>
        public bool TryGetRecord(ActorOperationKey key, out HostCommandDurableIntentRecord record)
        {
            record = null;
            return key != null && records.TryGetValue(key, out record);
        }

        /// <summary>
        /// Write the running marker for a new intent. The caller must run the
        /// handler only when this returns true. The authenticated sender must
        /// be the claimed actor, and the sender must be the one the command
        /// came from.
        /// </summary>
        public bool TryBegin(
            Guid campaignId,
            ulong authenticatedSenderSteamId,
            ulong actorSteamId,
            byte[] intentId,
            string route,
            byte[] payloadFingerprint,
            ulong operationId,
            out HostCommandDurableIntentFailure failure)
        {
            failure = HostCommandDurableIntentFailure.InvalidRequest;
            if (!IsWellFormed(intentId, route, payloadFingerprint) ||
                operationId == 0UL ||
                !ActorOperationKey.TryCreate(
                    campaignId,
                    actorSteamId,
                    new Guid(intentId),
                    out ActorOperationKey key))
            {
                return false;
            }

            if (authenticatedSenderSteamId == 0UL ||
                authenticatedSenderSteamId != actorSteamId)
            {
                failure = HostCommandDurableIntentFailure.SenderMismatch;
                return false;
            }

            if (!loaded)
            {
                failure = HostCommandDurableIntentFailure.StoreUnavailable;
                return false;
            }

            if (records.TryGetValue(key, out HostCommandDurableIntentRecord known))
            {
                failure = Classify(known, route, payloadFingerprint);
                return false;
            }

            if (records.Count >= capacity || CountFor(actorSteamId) >= perActorCapacity)
            {
                failure = HostCommandDurableIntentFailure.Capacity;
                return false;
            }

            if (!HostCommandDurableIntentRecord.TryCreate(
                    key,
                    authenticatedSenderSteamId,
                    route,
                    payloadFingerprint,
                    operationId,
                    HostCommandDurableIntentState.Running,
                    null,
                    out HostCommandDurableIntentRecord marker))
            {
                failure = HostCommandDurableIntentFailure.InvalidRequest;
                return false;
            }

            if (!store.TryWrite(marker))
            {
                failure = HostCommandDurableIntentFailure.StoreUnavailable;
                return false;
            }

            records.Add(key, marker);
            failure = HostCommandDurableIntentFailure.None;
            return true;
        }

        /// <summary>
        /// Bind the first attempt's receipt to its running marker and write it
        /// as Applied. Only a Committed receipt that the record can express is
        /// kept. On any refusal the marker is left Running, and nothing is
        /// written.
        /// </summary>
        public bool TryRecordTerminal(
            Guid campaignId,
            ulong authenticatedSenderSteamId,
            ulong actorSteamId,
            byte[] intentId,
            ActorOperationReceipt receipt,
            out ActorOperationTerminalReceipt terminal,
            out HostCommandDurableIntentFailure failure)
        {
            terminal = null;
            failure = HostCommandDurableIntentFailure.InvalidRequest;
            if (intentId == null || intentId.Length != 16 ||
                !ActorOperationKey.TryCreate(
                    campaignId,
                    actorSteamId,
                    new Guid(intentId),
                    out ActorOperationKey key))
            {
                return false;
            }

            if (authenticatedSenderSteamId == 0UL ||
                authenticatedSenderSteamId != actorSteamId)
            {
                failure = HostCommandDurableIntentFailure.SenderMismatch;
                return false;
            }

            if (!loaded)
            {
                failure = HostCommandDurableIntentFailure.StoreUnavailable;
                return false;
            }

            if (!records.TryGetValue(key, out HostCommandDurableIntentRecord marker))
            {
                failure = HostCommandDurableIntentFailure.NoRunningMarker;
                return false;
            }

            if (marker.State != HostCommandDurableIntentState.Running)
            {
                failure = marker.State == HostCommandDurableIntentState.Applied
                    ? HostCommandDurableIntentFailure.Replay
                    : HostCommandDurableIntentFailure.Indeterminate;
                return false;
            }

            if (!HostCommandDurableReceiptBinding.TryBind(
                    marker,
                    campaignId,
                    receipt,
                    out terminal,
                    out failure))
            {
                return false;
            }

            if (!HostCommandDurableIntentRecord.TryCreate(
                    key,
                    marker.SenderSteamId,
                    marker.Route,
                    marker.GetPayloadFingerprint(),
                    marker.FirstOperationId,
                    HostCommandDurableIntentState.Applied,
                    terminal,
                    out HostCommandDurableIntentRecord applied))
            {
                terminal = null;
                failure = HostCommandDurableIntentFailure.InvalidTerminal;
                return false;
            }

            if (!store.TryWrite(applied))
            {
                terminal = null;
                failure = HostCommandDurableIntentFailure.StoreUnavailable;
                return false;
            }

            records[key] = applied;
            failure = HostCommandDurableIntentFailure.None;
            return true;
        }

        private bool TryLoad()
        {
            if (!store.TryReadAll(out HostCommandDurableIntentRecord[] stored) ||
                stored == null ||
                stored.Length > capacity)
            {
                return false;
            }

            foreach (HostCommandDurableIntentRecord record in stored)
            {
                if (record == null ||
                    records.ContainsKey(record.Key) ||
                    CountFor(record.Key.ActorSteamId) >= perActorCapacity)
                {
                    records.Clear();
                    return false;
                }

                // A marker with no terminal is an attempt that may have run
                // before a crash. It stays on the store, but in memory it is
                // unknown for good.
                records.Add(
                    record.Key,
                    record.State == HostCommandDurableIntentState.Running
                        ? record.AsUnknown()
                        : record);
            }

            return true;
        }

        private static HostCommandDurableIntentFailure Classify(
            HostCommandDurableIntentRecord known,
            string route,
            byte[] payloadFingerprint)
        {
            if (!string.Equals(known.Route, route, StringComparison.Ordinal) ||
                !BytesEqual(known.GetPayloadFingerprint(), payloadFingerprint))
            {
                return HostCommandDurableIntentFailure.Conflict;
            }

            switch (known.State)
            {
                case HostCommandDurableIntentState.Running:
                    return HostCommandDurableIntentFailure.Running;
                case HostCommandDurableIntentState.Applied:
                    return HostCommandDurableIntentFailure.Replay;
                default:
                    return HostCommandDurableIntentFailure.Indeterminate;
            }
        }

        private int CountFor(ulong actorSteamId)
        {
            int count = 0;
            foreach (ActorOperationKey key in records.Keys)
            {
                if (key.ActorSteamId == actorSteamId)
                    count++;
            }

            return count;
        }

        private static bool IsWellFormed(byte[] intentId, string route, byte[] payloadFingerprint)
        {
            return intentId != null &&
                   intentId.Length == 16 &&
                   !string.IsNullOrEmpty(route) &&
                   route.Length <= HostCommandDurableIntentRecord.MaximumRouteCharacters &&
                   payloadFingerprint != null &&
                   payloadFingerprint.Length == HostCommandDurableIntentRecord.FingerprintBytes;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }
    }

    /// <summary>
    /// Maps the receipt gate's receipt for a durable route to the persistence
    /// layer's terminal receipt. A binding refuses any difference between the
    /// receipt and the marker that began the attempt, so a result for one
    /// route, sender, actor, campaign, payload or operation can never be
    /// written under another.
    /// </summary>
    public static class HostCommandDurableReceiptBinding
    {
        /// <summary>
        /// Bind one receipt to its running marker. Only a Committed receipt
        /// with the character scope, the campaign scope or the mixed scope is
        /// mapped. The character revision pair is taken from the metadata and
        /// the receipt; the checkpoint is the campaign and the resulting
        /// campaign revision. A receipt with a parent, a rejection or a
        /// no-mutation commit is refused as unsupported, because the durable
        /// record cannot express it yet.
        /// </summary>
        public static bool TryBind(
            HostCommandDurableIntentRecord marker,
            Guid campaignId,
            ActorOperationReceipt receipt,
            out ActorOperationTerminalReceipt terminal,
            out HostCommandDurableIntentFailure failure)
        {
            terminal = null;
            failure = HostCommandDurableIntentFailure.InvalidTerminal;
            if (marker == null || receipt == null || receipt.Metadata == null)
                return false;
            if (marker.State != HostCommandDurableIntentState.Running)
            {
                failure = HostCommandDurableIntentFailure.NoRunningMarker;
                return false;
            }

            ActorOperationMetadata metadata = receipt.Metadata;
            if (marker.Key.OriginCampaignId != campaignId ||
                metadata.ActorSteamId != marker.Key.ActorSteamId ||
                marker.SenderSteamId != metadata.ActorSteamId ||
                metadata.TriggerIdentity == null ||
                !string.Equals(
                    metadata.TriggerIdentity.HandlerToken,
                    marker.Route,
                    StringComparison.Ordinal) ||
                metadata.OperationId != marker.FirstOperationId ||
                !BytesEqual(receipt.GetPayloadFingerprint(), marker.GetPayloadFingerprint()))
            {
                failure = HostCommandDurableIntentFailure.ReceiptMismatch;
                return false;
            }

            if (metadata.ParentOperationId.HasValue ||
                receipt.State != ActorOperationReceiptState.Committed)
            {
                failure = HostCommandDurableIntentFailure.UnsupportedReceipt;
                return false;
            }

            DurableOperationScope scope;
            switch (receipt.MutationScope)
            {
                case ActorOperationMutationScope.Character:
                    scope = DurableOperationScope.Character;
                    break;
                case ActorOperationMutationScope.CampaignAndCharacter:
                    scope = DurableOperationScope.CampaignAndCharacter;
                    break;
                case ActorOperationMutationScope.Campaign:
                    scope = DurableOperationScope.Campaign;
                    break;
                default:
                    failure = HostCommandDurableIntentFailure.UnsupportedReceipt;
                    return false;
            }

            bool hasPair = scope != DurableOperationScope.Campaign;
            if (!ActorOperationTerminalReceipt.TryCreate(
                    scope,
                    marker.Key,
                    null,
                    marker.GetPayloadFingerprint(),
                    ActorOperationProgressState.AppliedProvisional,
                    hasPair ? metadata.ExpectedCharacterRevision : 0UL,
                    hasPair ? receipt.ResultingCharacterRevision : 0UL,
                    marker.Key.OriginCampaignId,
                    receipt.ResultingCampaignRevision,
                    out terminal,
                    out DurableOperationFailure _))
            {
                terminal = null;
                return false;
            }

            failure = HostCommandDurableIntentFailure.None;
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }
    }
}
