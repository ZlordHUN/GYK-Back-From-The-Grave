using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// How one script segment hangs off the segment before it. The first two
    /// values open a child script synchronously; the other six name work that
    /// leaves the call stack and comes back later, which is exactly where the
    /// acting player is lost today. Zero is the refused value: a root script is
    /// not a continuation of anything and reports None.
    /// </summary>
    public enum ScriptContinuationKind : byte
    {
        None = 0,
        NestedRun = 1,
        AttachedRun = 2,
        DelayedWgoEvent = 3,
        GlobalEvent = 4,
        NativeTimer = 5,
        LatentNode = 6,
        DialogueAnswer = 7,
        FinishedCallback = 8
    }

    /// <summary>
    /// Stable, bounded reasons for refusing a script-lineage request. They carry
    /// no script name and no peer text, so they are safe in diagnostics.
    /// InvalidKind and MetadataRefused extend the reviewed design: without them
    /// a wrong kind or a refused metadata value would have to be reported under
    /// a reason that describes something else.
    /// </summary>
    public enum ScriptLineageFailure : byte
    {
        None = 0,
        MissingRootContext = 1,
        UnknownScope = 2,
        UnknownToken = 3,
        AlreadyResumed = 4,
        ScriptClosed = 5,
        EpochChanged = 6,
        ActorReleased = 7,
        ActorAdmissionChanged = 8,
        WorldReplaced = 9,
        ParentClosed = 10,
        DepthExceeded = 11,
        CapacityExceeded = 12,
        WrongThread = 13,
        InvalidName = 14,
        InvalidKind = 15,
        MetadataRefused = 16
    }

    /// <summary>
    /// Which of the three script trigger routes a producer tuple belongs to.
    /// Zero is refused so a zero-filled tuple never hashes to a usable trigger.
    /// </summary>
    public enum ScriptTriggerForm : byte
    {
        None = 0,
        Run = 1,
        Event = 2,
        Continuation = 3
    }

    /// <summary>
    /// What the authority says is true now, read at the moment a delayed
    /// continuation wants to run. The admission generation is asked for by
    /// Steam ID so the ledger can only ever ask about the script's own
    /// initiator; zero means that player has no admission. A default value has
    /// epoch zero and no resolver and therefore resumes nothing.
    /// </summary>
    public readonly struct ScriptAuthoritySnapshot
    {
        private readonly Func<ulong, ulong> admissionGenerationOf;

        public ScriptAuthoritySnapshot(
            ulong sessionEpoch,
            ulong worldGeneration,
            Func<ulong, ulong> admissionGenerationOf)
        {
            SessionEpoch = sessionEpoch;
            WorldGeneration = worldGeneration;
            this.admissionGenerationOf = admissionGenerationOf;
        }

        public ulong SessionEpoch { get; }
        public ulong WorldGeneration { get; }

        /// <summary>
        /// Current admission generation of one player, or zero when the player
        /// has no admission, the ID is null or no resolver was supplied.
        /// </summary>
        public ulong GetAdmissionGeneration(ulong actorSteamId)
        {
            if (actorSteamId == 0UL || admissionGenerationOf == null)
                return 0UL;
            return admissionGenerationOf(actorSteamId);
        }
    }

    /// <summary>
    /// The object a running script carries: who started the chain, under which
    /// authorized operation, and for which session, admission and world. Every
    /// identity value is fixed at construction. A root copies them out of an
    /// authorized operation context and a child copies them from its parent, so
    /// no code path, public or internal, accepts an actor as a number. That is
    /// what keeps the host, or whichever peer happens to run the script, from
    /// being substituted for the player who caused it.
    /// </summary>
    public sealed class ScriptOperationScope
    {
        private readonly object owner;
        private readonly ScriptOperationScope parent;
        private ScriptLineageFailure closedBy;

        private ScriptOperationScope(
            object owner,
            ScriptOperationScope parent,
            ulong actorSteamId,
            ulong sessionEpoch,
            ulong rootOperationId,
            ulong actorAdmissionGeneration,
            ulong worldGeneration,
            ulong scriptInstanceId,
            int depth,
            byte entryKind,
            ScriptContinuationKind openedBy,
            string scriptName)
        {
            this.owner = owner;
            this.parent = parent;
            ActorSteamId = actorSteamId;
            SessionEpoch = sessionEpoch;
            RootOperationId = rootOperationId;
            ActorAdmissionGeneration = actorAdmissionGeneration;
            WorldGeneration = worldGeneration;
            ScriptInstanceId = scriptInstanceId;
            Depth = depth;
            EntryKind = entryKind;
            OpenedBy = openedBy;
            ScriptName = scriptName;
        }

        /// <summary>The player whose authorized operation started the chain.</summary>
        public ulong ActorSteamId { get; }
        public ulong SessionEpoch { get; }

        /// <summary>The authorized operation every child operation names as parent.</summary>
        public ulong RootOperationId { get; }
        public ulong ActorAdmissionGeneration { get; }
        public ulong WorldGeneration { get; }

        /// <summary>Ledger-issued, never reused, never zero.</summary>
        public ulong ScriptInstanceId { get; }

        /// <summary>One for a root; one more for each nested script.</summary>
        public int Depth { get; }

        /// <summary>
        /// Native entry kind of the root script, as numbered by the script
        /// entry inventory. Descendants keep the root's value so the chain
        /// always says how it entered.
        /// </summary>
        public byte EntryKind { get; }

        /// <summary>None for a root; NestedRun or AttachedRun for a child.</summary>
        public ScriptContinuationKind OpenedBy { get; }
        public string ScriptName { get; }
        public bool IsRoot => parent == null;

        /// <summary>Zero for a root.</summary>
        public ulong ParentScriptInstanceId =>
            parent == null ? 0UL : parent.ScriptInstanceId;

        /// <summary>
        /// False once the ledger closed this script. A stale true is possible
        /// only between a wrong-thread invalidation and the owner thread's next
        /// ledger call; every ledger entry point settles that first, so the
        /// value is never the reason something continues.
        /// </summary>
        public bool IsOpen => closedBy == ScriptLineageFailure.None;

        /// <summary>None while open; otherwise why the script was closed.</summary>
        public ScriptLineageFailure ClosedBy => closedBy;

        /// <summary>
        /// The only root factory. Actor, epoch and operation ID are read from
        /// the authorized context here, in one place, and from nowhere else.
        /// </summary>
        internal static ScriptOperationScope CreateRoot(
            object owner,
            ActorOperationContext authorizedRoot,
            ulong actorAdmissionGeneration,
            ulong worldGeneration,
            ulong scriptInstanceId,
            byte entryKind,
            string scriptName)
        {
            return new ScriptOperationScope(
                owner,
                null,
                authorizedRoot.AuthenticatedActorSteamId,
                authorizedRoot.SessionEpoch,
                authorizedRoot.OperationId,
                actorAdmissionGeneration,
                worldGeneration,
                scriptInstanceId,
                1,
                entryKind,
                ScriptContinuationKind.None,
                scriptName);
        }

        /// <summary>
        /// The only child factory. It takes nothing that could name another
        /// actor, epoch, root operation, admission or world.
        /// </summary>
        internal ScriptOperationScope CreateChild(
            ulong scriptInstanceId,
            ScriptContinuationKind openedBy,
            string scriptName)
        {
            return new ScriptOperationScope(
                owner,
                this,
                ActorSteamId,
                SessionEpoch,
                RootOperationId,
                ActorAdmissionGeneration,
                WorldGeneration,
                scriptInstanceId,
                Depth + 1,
                EntryKind,
                openedBy,
                scriptName);
        }

        internal bool IsOwnedBy(object ledger)
        {
            return object.ReferenceEquals(owner, ledger);
        }

        internal bool IsDescendantOf(ScriptOperationScope ancestor)
        {
            for (ScriptOperationScope walk = parent;
                 walk != null;
                 walk = walk.parent)
            {
                if (object.ReferenceEquals(walk, ancestor))
                    return true;
            }
            return false;
        }

        /// <summary>Closing is one-way; the first reason is kept.</summary>
        internal void MarkClosed(ScriptLineageFailure reason)
        {
            if (closedBy == ScriptLineageFailure.None &&
                reason != ScriptLineageFailure.None)
            {
                closedBy = reason;
            }
        }
    }

    /// <summary>
    /// A one-shot handle for work that left the call stack. It remembers its own
    /// outcome, so a spent or invalidated token keeps answering with the exact
    /// reason without the ledger keeping an unbounded history of dead tokens.
    /// It holds no actor of its own: the actor is the scope's.
    /// </summary>
    public sealed class ScriptContinuationToken
    {
        private readonly object owner;
        private readonly ScriptOperationScope scope;
        private ScriptLineageFailure retiredBy;

        private ScriptContinuationToken(
            object owner,
            ScriptOperationScope scope,
            ScriptContinuationKind kind,
            ulong tokenId)
        {
            this.owner = owner;
            this.scope = scope;
            Kind = kind;
            TokenId = tokenId;
        }

        public ScriptContinuationKind Kind { get; }

        /// <summary>Ledger-issued, never reused, never zero.</summary>
        public ulong TokenId { get; }
        public ulong ScriptInstanceId => scope.ScriptInstanceId;
        public ulong ActorSteamId => scope.ActorSteamId;
        public bool IsPending => retiredBy == ScriptLineageFailure.None;

        /// <summary>
        /// None while pending; AlreadyResumed after the one resume; otherwise
        /// the reason the continuation became obsolete.
        /// </summary>
        public ScriptLineageFailure RetiredBy => retiredBy;

        internal ScriptOperationScope Scope => scope;

        internal static ScriptContinuationToken Issue(
            object owner,
            ScriptOperationScope scope,
            ScriptContinuationKind kind,
            ulong tokenId)
        {
            return new ScriptContinuationToken(owner, scope, kind, tokenId);
        }

        internal bool IsOwnedBy(object ledger)
        {
            return object.ReferenceEquals(owner, ledger);
        }

        /// <summary>Retiring is one-way; the first reason is kept.</summary>
        internal void Retire(ScriptLineageFailure reason)
        {
            if (retiredBy == ScriptLineageFailure.None &&
                reason != ScriptLineageFailure.None)
            {
                retiredBy = reason;
            }
        }
    }

    /// <summary>
    /// Bounds, kind tables, name rules and diagnostic codes shared by the scope
    /// ledger and the trigger tuple.
    /// </summary>
    public static class ScriptOperationLineage
    {
        public const int MaxScriptNameBytes = 128;
        public const int MaxEventIdBytes = 64;
        public const int MaxTargetIdentityBytes = 64;
        public const int MaxNodeUidBytes = 64;

        /// <summary>
        /// Highest native entry kind the script entry inventory numbers. The
        /// inventory lives in another namespace and this file must not depend
        /// on it, so the bound is a constant here and the suite fails when the
        /// two drift apart.
        /// </summary>
        public const byte MaxEntryKind = 9;

        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(false, true);

        public static bool IsEntryKind(byte entryKind)
        {
            return entryKind >= 1 && entryKind <= MaxEntryKind;
        }

        /// <summary>Kinds that open a child script on the same call stack.</summary>
        public static bool IsNestedKind(ScriptContinuationKind kind)
        {
            return kind == ScriptContinuationKind.NestedRun ||
                   kind == ScriptContinuationKind.AttachedRun;
        }

        /// <summary>Kinds that leave the call stack and need a token.</summary>
        public static bool IsDeferredKind(ScriptContinuationKind kind)
        {
            switch (kind)
            {
                case ScriptContinuationKind.DelayedWgoEvent:
                case ScriptContinuationKind.GlobalEvent:
                case ScriptContinuationKind.NativeTimer:
                case ScriptContinuationKind.LatentNode:
                case ScriptContinuationKind.DialogueAnswer:
                case ScriptContinuationKind.FinishedCallback:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsValidScriptName(string scriptName)
        {
            return TryEncodeBounded(
                scriptName,
                MaxScriptNameBytes,
                false,
                out byte[] _);
        }

        /// <summary>
        /// Strict, bounded UTF-8. Refuses null, an unpaired surrogate, a
        /// control character and anything longer than the bound in bytes, so
        /// two different inputs can never be folded into the same bytes by a
        /// replacement character.
        /// </summary>
        internal static bool TryEncodeBounded(
            string value,
            int maximumBytes,
            bool allowEmpty,
            out byte[] encoded)
        {
            encoded = null;
            if (value == null)
                return false;
            if (value.Length == 0)
            {
                if (!allowEmpty)
                    return false;
                encoded = new byte[0];
                return true;
            }
            if (value.Length > maximumBytes)
                return false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c < ' ' || c == (char)0x7F)
                    return false;
            }

            byte[] bytes;
            try
            {
                bytes = StrictUtf8.GetBytes(value);
            }
            catch (EncoderFallbackException)
            {
                return false;
            }

            if (bytes.Length > maximumBytes)
                return false;
            encoded = bytes;
            return true;
        }

        public static string GetDiagnosticCode(ScriptLineageFailure failure)
        {
            switch (failure)
            {
                case ScriptLineageFailure.None:
                    return "script_lineage.ok";
                case ScriptLineageFailure.MissingRootContext:
                    return "script_lineage.missing_root_context";
                case ScriptLineageFailure.UnknownScope:
                    return "script_lineage.unknown_scope";
                case ScriptLineageFailure.UnknownToken:
                    return "script_lineage.unknown_token";
                case ScriptLineageFailure.AlreadyResumed:
                    return "script_lineage.already_resumed";
                case ScriptLineageFailure.ScriptClosed:
                    return "script_lineage.script_closed";
                case ScriptLineageFailure.EpochChanged:
                    return "script_lineage.epoch_changed";
                case ScriptLineageFailure.ActorReleased:
                    return "script_lineage.actor_released";
                case ScriptLineageFailure.ActorAdmissionChanged:
                    return "script_lineage.actor_admission_changed";
                case ScriptLineageFailure.WorldReplaced:
                    return "script_lineage.world_replaced";
                case ScriptLineageFailure.ParentClosed:
                    return "script_lineage.parent_closed";
                case ScriptLineageFailure.DepthExceeded:
                    return "script_lineage.depth_exceeded";
                case ScriptLineageFailure.CapacityExceeded:
                    return "script_lineage.capacity_exceeded";
                case ScriptLineageFailure.WrongThread:
                    return "script_lineage.wrong_thread";
                case ScriptLineageFailure.InvalidName:
                    return "script_lineage.invalid_name";
                case ScriptLineageFailure.InvalidKind:
                    return "script_lineage.invalid_kind";
                case ScriptLineageFailure.MetadataRefused:
                    return "script_lineage.metadata_refused";
                default:
                    return "script_lineage.unknown_failure";
            }
        }
    }

    /// <summary>
    /// Bounded, single-threaded table of open scripts and their pending
    /// continuations. It is the single place a script chain's actor comes from:
    /// a root is opened only from an authorized operation context, every child
    /// and every continuation inherits from it, and a continuation is honoured
    /// once and only while the session epoch, the initiator's admission and the
    /// world are the ones the chain was authorized for. The table never grows
    /// past its bounds, so no peer can enlarge it by launching scripts.
    /// The ledger records and refuses; it does not run scripts, send anything
    /// or mutate game state.
    /// </summary>
    public sealed class ScriptOperationLedger
    {
        public const int MaxOpenScripts = 64;

        /// <summary>
        /// A quarter of the table. With four players no single actor can use
        /// the capacity the other three need.
        /// </summary>
        public const int MaxOpenScriptsPerActor = 16;
        public const int MaxPendingContinuationsPerScript = 16;

        /// <summary>A root is depth one, so seven nested levels fit under it.</summary>
        public const int MaxDepth = 8;

        /// <summary>
        /// Returned by an invalidation or a count called from another thread.
        /// A count answers with this instead of zero because zero would say
        /// "nothing is open", which the caller cannot know from there.
        /// </summary>
        public const int WrongThreadResult = -1;

        private sealed class Slot
        {
            public ScriptOperationScope Scope;
            public List<ScriptContinuationToken> Pending;
        }

        private readonly Dictionary<ulong, Slot> slots =
            new Dictionary<ulong, Slot>();
        private readonly int ownerThreadId;
        private ulong lastScriptInstanceId;
        private ulong lastTokenId;
        private int poisoned;

        public ScriptOperationLedger()
        {
            ownerThreadId = Thread.CurrentThread.ManagedThreadId;
        }

        /// <summary>
        /// Number of open scripts, or WrongThreadResult from another thread.
        /// The counts are entry points like the rest: they walk the same
        /// unlocked table, so they refuse another thread, and they settle a
        /// pending wrong-thread invalidation first so they never report
        /// scripts the next call would close.
        /// </summary>
        public int OpenScriptCount
        {
            get
            {
                if (!Enter(out ScriptLineageFailure _))
                    return WrongThreadResult;
                return slots.Count;
            }
        }

        /// <summary>Pending continuations of every open script, or WrongThreadResult.</summary>
        public int PendingContinuationCount
        {
            get
            {
                if (!Enter(out ScriptLineageFailure _))
                    return WrongThreadResult;

                int count = 0;
                foreach (Slot slot in slots.Values)
                    count += slot.Pending.Count;
                return count;
            }
        }

        /// <summary>Open scripts one player initiated, or WrongThreadResult.</summary>
        public int GetOpenScriptCount(ulong actorSteamId)
        {
            if (!Enter(out ScriptLineageFailure _))
                return WrongThreadResult;
            return CountOpenFor(actorSteamId);
        }

        /// <summary>
        /// Open the root of a script chain. The context must be the authorized
        /// one a receipt gate handed out: its type cannot be built from decoded
        /// peer metadata, which is why this is the only root entry point.
        /// A zero admission or world generation means "not admitted" or "no
        /// world" and is refused instead of being stored as a wildcard.
        /// </summary>
        public bool TryOpenRoot(
            ActorOperationContext authorizedRoot,
            ulong actorAdmissionGeneration,
            ulong worldGeneration,
            byte entryKind,
            string scriptName,
            out ScriptOperationScope scope,
            out ScriptLineageFailure failure)
        {
            scope = null;
            if (!Enter(out failure))
                return false;
            if (authorizedRoot == null)
            {
                failure = ScriptLineageFailure.MissingRootContext;
                return false;
            }
            if (actorAdmissionGeneration == 0UL)
            {
                failure = ScriptLineageFailure.ActorReleased;
                return false;
            }
            if (worldGeneration == 0UL)
            {
                failure = ScriptLineageFailure.WorldReplaced;
                return false;
            }
            if (!ScriptOperationLineage.IsEntryKind(entryKind))
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }
            if (!ScriptOperationLineage.IsValidScriptName(scriptName))
            {
                failure = ScriptLineageFailure.InvalidName;
                return false;
            }
            if (!HasRoomFor(authorizedRoot.AuthenticatedActorSteamId))
            {
                failure = ScriptLineageFailure.CapacityExceeded;
                return false;
            }

            scope = ScriptOperationScope.CreateRoot(
                this,
                authorizedRoot,
                actorAdmissionGeneration,
                worldGeneration,
                ++lastScriptInstanceId,
                entryKind,
                scriptName);
            AddSlot(scope);
            failure = ScriptLineageFailure.None;
            return true;
        }

        /// <summary>
        /// Open a script started by a running one. The child takes its actor,
        /// epoch, root operation, admission and world from the parent; there is
        /// no parameter through which another could be named.
        /// </summary>
        public bool TryOpenChild(
            ScriptOperationScope parentScope,
            ScriptContinuationKind kind,
            string scriptName,
            out ScriptOperationScope child,
            out ScriptLineageFailure failure)
        {
            child = null;
            if (!Enter(out failure))
                return false;
            if (!TryRequireOpen(parentScope, out failure))
            {
                // The caller asked about a child, so a parent that ended
                // normally is reported as the parent having closed.
                if (failure == ScriptLineageFailure.ScriptClosed)
                    failure = ScriptLineageFailure.ParentClosed;
                return false;
            }
            if (!ScriptOperationLineage.IsNestedKind(kind))
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }
            if (!ScriptOperationLineage.IsValidScriptName(scriptName))
            {
                failure = ScriptLineageFailure.InvalidName;
                return false;
            }
            if (parentScope.Depth >= MaxDepth)
            {
                failure = ScriptLineageFailure.DepthExceeded;
                return false;
            }
            if (!HasRoomFor(parentScope.ActorSteamId))
            {
                failure = ScriptLineageFailure.CapacityExceeded;
                return false;
            }

            child = parentScope.CreateChild(
                ++lastScriptInstanceId,
                kind,
                scriptName);
            AddSlot(child);
            failure = ScriptLineageFailure.None;
            return true;
        }

        /// <summary>
        /// Issue a one-shot token for work that leaves the call stack. The
        /// thread-local operation context does not survive that gap; the token
        /// is what carries the chain across it.
        /// </summary>
        public bool TryDefer(
            ScriptOperationScope scope,
            ScriptContinuationKind kind,
            out ScriptContinuationToken token,
            out ScriptLineageFailure failure)
        {
            token = null;
            if (!Enter(out failure))
                return false;
            if (!TryRequireOpen(scope, out failure))
                return false;
            if (!ScriptOperationLineage.IsDeferredKind(kind))
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }

            Slot slot = slots[scope.ScriptInstanceId];
            if (slot.Pending.Count >= MaxPendingContinuationsPerScript ||
                lastTokenId == ulong.MaxValue)
            {
                failure = ScriptLineageFailure.CapacityExceeded;
                return false;
            }

            token = ScriptContinuationToken.Issue(
                this,
                scope,
                kind,
                ++lastTokenId);
            slot.Pending.Add(token);
            failure = ScriptLineageFailure.None;
            return true;
        }

        /// <summary>
        /// Honour a continuation once. The scope comes back only when the
        /// token is still pending and the supplied authority matches what the
        /// chain was authorized for. A mismatch is permanent: generations only
        /// move forward, so a later call with a friendlier snapshot is refused
        /// the same way. It is also never about one script alone. The parent
        /// and the root were authorized under the same epoch, admission and
        /// world, and so was any other chain the initiator started under them;
        /// leaving those open would let child metadata still be built for an
        /// authority the caller just showed to be gone. Every script of that
        /// initiator with the same three values is closed with the reason.
        /// Other players' scripts are not touched: only the initiator's
        /// admission is ever asked for, so nothing here speaks for them.
        /// </summary>
        public bool TryResume(
            ScriptContinuationToken token,
            ScriptAuthoritySnapshot current,
            out ScriptOperationScope scope,
            out ScriptLineageFailure failure)
        {
            scope = null;
            if (!Enter(out failure))
                return false;
            if (!TryRequirePending(token, out failure))
                return false;

            ScriptOperationScope candidate = token.Scope;
            ulong admission =
                current.GetAdmissionGeneration(candidate.ActorSteamId);

            // The resolver is caller code and may have closed scripts through
            // this ledger; decide from the state as it is now.
            if (!TryRequirePending(token, out failure))
                return false;

            ScriptLineageFailure obsolete = ScriptLineageFailure.None;
            if (current.SessionEpoch != candidate.SessionEpoch)
                obsolete = ScriptLineageFailure.EpochChanged;
            else if (admission == 0UL)
                obsolete = ScriptLineageFailure.ActorReleased;
            else if (admission != candidate.ActorAdmissionGeneration)
                obsolete = ScriptLineageFailure.ActorAdmissionChanged;
            else if (current.WorldGeneration != candidate.WorldGeneration)
                obsolete = ScriptLineageFailure.WorldReplaced;

            if (obsolete != ScriptLineageFailure.None)
            {
                CloseSameAuthority(candidate, obsolete);
                failure = obsolete;
                return false;
            }

            token.Retire(ScriptLineageFailure.AlreadyResumed);
            slots[candidate.ScriptInstanceId].Pending.Remove(token);
            scope = candidate;
            failure = ScriptLineageFailure.None;
            return true;
        }

        /// <summary>
        /// Build the metadata for one mutating segment of a script. The actor
        /// is the initiator and the parent is the root operation, both taken
        /// from the scope, through the existing metadata factory. That is the
        /// shape the receipt gate admits as a child: same actor and epoch, with
        /// the parent either committed or the operation currently executing.
        /// </summary>
        public bool TryBuildChildMetadata(
            ScriptOperationScope scope,
            ulong operationId,
            ulong expectedCampaignRevision,
            ulong expectedCharacterRevision,
            ActorOperationTriggerIdentity trigger,
            out ActorOperationMetadata metadata,
            out ScriptLineageFailure failure,
            out ActorOperationFailure metadataFailure)
        {
            metadata = null;
            metadataFailure = ActorOperationFailure.None;
            if (!Enter(out failure))
                return false;
            if (!TryRequireOpen(scope, out failure))
                return false;

            if (!ActorOperationMetadata.TryCreate(
                    scope.ActorSteamId,
                    scope.SessionEpoch,
                    operationId,
                    scope.RootOperationId,
                    expectedCampaignRevision,
                    expectedCharacterRevision,
                    trigger,
                    out metadata,
                    out metadataFailure))
            {
                metadata = null;
                failure = ScriptLineageFailure.MetadataRefused;
                return false;
            }

            failure = ScriptLineageFailure.None;
            return true;
        }

        public bool TryBuildChildMetadata(
            ScriptOperationScope scope,
            ulong operationId,
            ulong expectedCampaignRevision,
            ulong expectedCharacterRevision,
            ActorOperationTriggerIdentity trigger,
            out ActorOperationMetadata metadata)
        {
            return TryBuildChildMetadata(
                scope,
                operationId,
                expectedCampaignRevision,
                expectedCharacterRevision,
                trigger,
                out metadata,
                out ScriptLineageFailure _,
                out ActorOperationFailure _);
        }

        /// <summary>
        /// End a script. Its pending continuations are refused as ScriptClosed
        /// and every script it started, with their continuations, as
        /// ParentClosed. A close that arrives on another thread cannot be
        /// applied safely and must not be lost, so it closes everything on the
        /// owner thread's next call instead.
        /// </summary>
        public bool Close(ScriptOperationScope scope)
        {
            if (!Enter(out ScriptLineageFailure failure))
            {
                Interlocked.Exchange(ref poisoned, 1);
                return false;
            }
            if (!TryRequireOpen(scope, out failure))
                return false;

            CloseWithDescendants(
                scope,
                ScriptLineageFailure.ScriptClosed,
                ScriptLineageFailure.ParentClosed);
            return true;
        }

        /// <summary>
        /// Close every script that was authorized under another session epoch.
        /// Zero means there is no current epoch and closes everything. Returns
        /// the number of scripts closed, or WrongThreadResult.
        /// </summary>
        public int InvalidateEpoch(ulong currentSessionEpoch)
        {
            if (!EnterForInvalidation())
                return WrongThreadResult;

            int closed = 0;
            foreach (ScriptOperationScope scope in SnapshotScopes())
            {
                if (currentSessionEpoch == 0UL ||
                    scope.SessionEpoch != currentSessionEpoch)
                {
                    closed += CloseOne(scope, ScriptLineageFailure.EpochChanged);
                }
            }
            return closed;
        }

        /// <summary>
        /// Close every script one player initiated, because that player left
        /// or was released. Other players' scripts are not touched.
        /// </summary>
        public int InvalidateActor(ulong actorSteamId)
        {
            if (!EnterForInvalidation())
                return WrongThreadResult;

            int closed = 0;
            foreach (ScriptOperationScope scope in SnapshotScopes())
            {
                if (scope.ActorSteamId == actorSteamId)
                {
                    closed += CloseOne(
                        scope,
                        ScriptLineageFailure.ActorReleased);
                }
            }
            return closed;
        }

        /// <summary>
        /// Close every script that was authorized for another world. Zero
        /// means there is no current world and closes everything.
        /// </summary>
        public int InvalidateWorld(ulong currentWorldGeneration)
        {
            if (!EnterForInvalidation())
                return WrongThreadResult;

            int closed = 0;
            foreach (ScriptOperationScope scope in SnapshotScopes())
            {
                if (currentWorldGeneration == 0UL ||
                    scope.WorldGeneration != currentWorldGeneration)
                {
                    closed += CloseOne(
                        scope,
                        ScriptLineageFailure.WorldReplaced);
                }
            }
            return closed;
        }

        /// <summary>
        /// Every entry point starts here, the counts included. The table has
        /// no lock, so a call from another thread is refused before it reads
        /// anything. An invalidation that was refused that way left a mark; it
        /// is paid off now by closing everything, which is the only safe
        /// reading of "some scripts became obsolete and we do not know which".
        /// </summary>
        private bool Enter(out ScriptLineageFailure failure)
        {
            if (Thread.CurrentThread.ManagedThreadId != ownerThreadId)
            {
                failure = ScriptLineageFailure.WrongThread;
                return false;
            }
            if (Interlocked.Exchange(ref poisoned, 0) != 0)
            {
                foreach (ScriptOperationScope scope in SnapshotScopes())
                    CloseOne(scope, ScriptLineageFailure.WrongThread);
            }

            failure = ScriptLineageFailure.None;
            return true;
        }

        private bool EnterForInvalidation()
        {
            if (Enter(out ScriptLineageFailure _))
                return true;

            Interlocked.Exchange(ref poisoned, 1);
            return false;
        }

        private bool TryRequireOpen(
            ScriptOperationScope scope,
            out ScriptLineageFailure failure)
        {
            if (scope == null || !scope.IsOwnedBy(this))
            {
                failure = ScriptLineageFailure.UnknownScope;
                return false;
            }
            if (!scope.IsOpen)
            {
                failure = scope.ClosedBy;
                return false;
            }
            if (!slots.TryGetValue(scope.ScriptInstanceId, out Slot slot) ||
                !object.ReferenceEquals(slot.Scope, scope))
            {
                failure = ScriptLineageFailure.UnknownScope;
                return false;
            }

            failure = ScriptLineageFailure.None;
            return true;
        }

        private bool TryRequirePending(
            ScriptContinuationToken token,
            out ScriptLineageFailure failure)
        {
            if (token == null || !token.IsOwnedBy(this))
            {
                failure = ScriptLineageFailure.UnknownToken;
                return false;
            }
            if (!token.IsPending)
            {
                failure = token.RetiredBy;
                return false;
            }
            if (!TryRequireOpen(token.Scope, out failure))
            {
                if (failure == ScriptLineageFailure.UnknownScope)
                    failure = ScriptLineageFailure.UnknownToken;
                return false;
            }

            failure = ScriptLineageFailure.None;
            return true;
        }

        private bool HasRoomFor(ulong actorSteamId)
        {
            return slots.Count < MaxOpenScripts &&
                   lastScriptInstanceId != ulong.MaxValue &&
                   CountOpenFor(actorSteamId) < MaxOpenScriptsPerActor;
        }

        private int CountOpenFor(ulong actorSteamId)
        {
            int count = 0;
            foreach (Slot slot in slots.Values)
            {
                if (slot.Scope.ActorSteamId == actorSteamId)
                    count++;
            }
            return count;
        }

        private void AddSlot(ScriptOperationScope scope)
        {
            slots.Add(
                scope.ScriptInstanceId,
                new Slot
                {
                    Scope = scope,
                    Pending = new List<ScriptContinuationToken>()
                });
        }

        private ScriptOperationScope[] SnapshotScopes()
        {
            var scopes = new ScriptOperationScope[slots.Count];
            int index = 0;
            foreach (Slot slot in slots.Values)
                scopes[index++] = slot.Scope;
            return scopes;
        }

        private void CloseWithDescendants(
            ScriptOperationScope scope,
            ScriptLineageFailure reason,
            ScriptLineageFailure descendantReason)
        {
            foreach (ScriptOperationScope other in SnapshotScopes())
            {
                if (other.IsDescendantOf(scope))
                    CloseOne(other, descendantReason);
            }
            CloseOne(scope, reason);
        }

        /// <summary>
        /// Close every script the same player started under the same epoch,
        /// admission and world as the given one, the given one included. A
        /// chain shares those values by construction, so this always covers
        /// the script's ancestors, its root and its descendants.
        /// </summary>
        private void CloseSameAuthority(
            ScriptOperationScope stale,
            ScriptLineageFailure reason)
        {
            foreach (ScriptOperationScope other in SnapshotScopes())
            {
                if (other.ActorSteamId == stale.ActorSteamId &&
                    other.SessionEpoch == stale.SessionEpoch &&
                    other.ActorAdmissionGeneration ==
                        stale.ActorAdmissionGeneration &&
                    other.WorldGeneration == stale.WorldGeneration)
                {
                    CloseOne(other, reason);
                }
            }
        }

        private int CloseOne(
            ScriptOperationScope scope,
            ScriptLineageFailure reason)
        {
            if (!slots.TryGetValue(scope.ScriptInstanceId, out Slot slot) ||
                !object.ReferenceEquals(slot.Scope, scope))
            {
                return 0;
            }

            for (int i = 0; i < slot.Pending.Count; i++)
                slot.Pending[i].Retire(reason);
            slot.Pending.Clear();
            scope.MarkClosed(reason);
            slots.Remove(scope.ScriptInstanceId);
            return 1;
        }
    }

    /// <summary>
    /// Producer identity of one script start, script event or script
    /// continuation. The fields are written as one canonical, length-prefixed,
    /// little-endian tuple and hashed, so the authority can rebuild the same
    /// identity from what it resolves itself and compare. A script name is
    /// peer-visible content and never becomes the handler token: the token is
    /// one of three fixed routes and the name only feeds the digest.
    /// </summary>
    public static class ScriptTrigger
    {
        public const string RunHandlerToken = "script.run:v1";
        public const string EventHandlerToken = "script.event:v1";
        public const string ContinuationHandlerToken =
            "script.continuation:v1";

        /// <summary>First byte of the tuple; a layout change must change it.</summary>
        public const byte TupleVersion = 1;

        /// <summary>The fixed route of a form; null for a refused form.</summary>
        public static string GetHandlerToken(ScriptTriggerForm form)
        {
            switch (form)
            {
                case ScriptTriggerForm.Run:
                    return RunHandlerToken;
                case ScriptTriggerForm.Event:
                    return EventHandlerToken;
                case ScriptTriggerForm.Continuation:
                    return ContinuationHandlerToken;
                default:
                    return null;
            }
        }

        /// <summary>
        /// Write the canonical tuple: version, form, entry kind, continuation
        /// kind, then script name, event ID, target identity and node UID each
        /// as a two-byte little-endian length and strict UTF-8 bytes, then the
        /// occurrence ordinal as eight little-endian bytes. A run names a
        /// script and nothing that belongs to an event or a node; an event
        /// names an event; a continuation names a script and its kind. A field
        /// a form does not use must be empty, so one occurrence has exactly
        /// one tuple.
        /// </summary>
        public static bool TryEncodeTuple(
            ScriptTriggerForm form,
            byte entryKind,
            ScriptContinuationKind continuationKind,
            string scriptName,
            string eventId,
            string targetIdentity,
            string nodeUid,
            ulong occurrenceOrdinal,
            out byte[] tuple,
            out ScriptLineageFailure failure)
        {
            tuple = null;
            if (GetHandlerToken(form) == null ||
                !ScriptOperationLineage.IsEntryKind(entryKind))
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }

            bool continuation = form == ScriptTriggerForm.Continuation;
            bool kindAccepted = continuation
                ? ScriptOperationLineage.IsNestedKind(continuationKind) ||
                  ScriptOperationLineage.IsDeferredKind(continuationKind)
                : continuationKind == ScriptContinuationKind.None;
            if (!kindAccepted)
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }

            bool nameRequired = form != ScriptTriggerForm.Event;
            bool eventRequired = form == ScriptTriggerForm.Event;
            bool eventAllowed = form != ScriptTriggerForm.Run;
            if (!ScriptOperationLineage.TryEncodeBounded(
                    scriptName,
                    ScriptOperationLineage.MaxScriptNameBytes,
                    !nameRequired,
                    out byte[] nameBytes) ||
                !ScriptOperationLineage.TryEncodeBounded(
                    eventId,
                    eventAllowed
                        ? ScriptOperationLineage.MaxEventIdBytes
                        : 0,
                    !eventRequired,
                    out byte[] eventBytes) ||
                !ScriptOperationLineage.TryEncodeBounded(
                    targetIdentity,
                    ScriptOperationLineage.MaxTargetIdentityBytes,
                    true,
                    out byte[] targetBytes) ||
                !ScriptOperationLineage.TryEncodeBounded(
                    nodeUid,
                    continuation
                        ? ScriptOperationLineage.MaxNodeUidBytes
                        : 0,
                    true,
                    out byte[] nodeBytes))
            {
                failure = ScriptLineageFailure.InvalidName;
                return false;
            }

            var buffer = new byte[
                4 +
                2 + nameBytes.Length +
                2 + eventBytes.Length +
                2 + targetBytes.Length +
                2 + nodeBytes.Length +
                8];
            int offset = 0;
            buffer[offset++] = TupleVersion;
            buffer[offset++] = (byte)form;
            buffer[offset++] = entryKind;
            buffer[offset++] = (byte)continuationKind;
            offset = WriteField(buffer, offset, nameBytes);
            offset = WriteField(buffer, offset, eventBytes);
            offset = WriteField(buffer, offset, targetBytes);
            offset = WriteField(buffer, offset, nodeBytes);
            for (int i = 0; i < 8; i++)
                buffer[offset++] = (byte)(occurrenceOrdinal >> (8 * i));

            tuple = buffer;
            failure = ScriptLineageFailure.None;
            return true;
        }

        /// <summary>
        /// Hash the canonical tuple into a trigger identity under the form's
        /// fixed route.
        /// </summary>
        public static bool TryCreate(
            ScriptTriggerForm form,
            byte entryKind,
            ScriptContinuationKind continuationKind,
            string scriptName,
            string eventId,
            string targetIdentity,
            string nodeUid,
            ulong occurrenceOrdinal,
            out ActorOperationTriggerIdentity identity,
            out ScriptLineageFailure failure)
        {
            identity = null;
            if (!TryEncodeTuple(
                    form,
                    entryKind,
                    continuationKind,
                    scriptName,
                    eventId,
                    targetIdentity,
                    nodeUid,
                    occurrenceOrdinal,
                    out byte[] tuple,
                    out failure))
            {
                return false;
            }

            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(tuple);

            if (!ActorOperationTriggerIdentity.TryCreate(
                    GetHandlerToken(form),
                    digest,
                    out identity,
                    out ActorOperationFailure _))
            {
                identity = null;
                failure = ScriptLineageFailure.MetadataRefused;
                return false;
            }

            failure = ScriptLineageFailure.None;
            return true;
        }

        private static int WriteField(byte[] buffer, int offset, byte[] field)
        {
            buffer[offset++] = (byte)field.Length;
            buffer[offset++] = (byte)(field.Length >> 8);
            Buffer.BlockCopy(field, 0, buffer, offset, field.Length);
            return offset + field.Length;
        }
    }
}
