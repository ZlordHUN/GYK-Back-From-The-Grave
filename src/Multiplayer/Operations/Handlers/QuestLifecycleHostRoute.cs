using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's native side of a committed quest command. It is called once
    /// for each command the ledger commits, and never for a refusal or for a
    /// replay, because the route calls it only on a committed result. An
    /// implementation applies the quest to the host's game through the path
    /// the legacy quest lane uses, and must not throw.
    /// </summary>
    public interface IQuestLifecycleEffects
    {
        void ApplyCommitted(QuestLifecycleCommandRoute route, string questId, QuestLifecycleOutcome outcome);
    }

    /// <summary>
    /// What the host composition needs to decide a quest command: the
    /// catalog of quest triggers, the host's parameter seam, the host's own
    /// character, and the native side of a commit. The composition builds one
    /// of these per session. <see cref="Unavailable"/> refuses every command,
    /// because it knows no quest.
    /// </summary>
    public sealed class QuestLifecycleRouteSources
    {
        public static readonly QuestLifecycleRouteSources Unavailable =
            new QuestLifecycleRouteSources(new NoTriggers(), new NoParameters(), () => null, new NoEffects(),
                new NoTaskEffects());

        public QuestLifecycleRouteSources(
            IQuestTriggerCatalog catalog,
            IQuestParameterSource parameters,
            Func<string> hostCharacterId,
            IQuestLifecycleEffects effects)
            : this(catalog, parameters, hostCharacterId, effects, new NoTaskEffects())
        {
        }

        /// <summary>
        /// The sources of the quest routes, including the native side of a committed task update
        /// (quest.task-state:v1), which the composition also registers.
        /// </summary>
        public QuestLifecycleRouteSources(
            IQuestTriggerCatalog catalog,
            IQuestParameterSource parameters,
            Func<string> hostCharacterId,
            IQuestLifecycleEffects effects,
            IQuestTaskStateEffects taskEffects)
        {
            Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            Parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
            HostCharacterId = hostCharacterId ?? throw new ArgumentNullException(nameof(hostCharacterId));
            Effects = effects ?? throw new ArgumentNullException(nameof(effects));
            TaskEffects = taskEffects ?? throw new ArgumentNullException(nameof(taskEffects));
        }

        public IQuestTriggerCatalog Catalog { get; }
        public IQuestParameterSource Parameters { get; }
        public Func<string> HostCharacterId { get; }
        public IQuestLifecycleEffects Effects { get; }
        public IQuestTaskStateEffects TaskEffects { get; }

        private sealed class NoTaskEffects : IQuestTaskStateEffects
        {
            public void ApplyCommitted(string npcId, string taskId, QuestTaskState state)
            {
            }
        }

        private sealed class NoTriggers : IQuestTriggerCatalog
        {
            public bool TryGetDefinition(string questId, out QuestTriggerDefinition definition)
            {
                definition = null;
                return false;
            }
        }

        private sealed class NoParameters : IQuestParameterSource
        {
            public bool TryReadParameter(string characterId, string parameterKey, out float value)
            {
                value = 0f;
                return false;
            }
        }

        private sealed class NoEffects : IQuestLifecycleEffects
        {
            public void ApplyCommitted(QuestLifecycleCommandRoute route, string questId, QuestLifecycleOutcome outcome)
            {
            }
        }
    }

    /// <summary>
    /// The registered form of a quest route: the lifecycle handler with its
    /// native side. It delegates every registry and dispatcher question to the
    /// handler, and after the handler commits, it applies the committed quest
    /// through the effects once. A replayed or refused command never reaches
    /// the effects, because its result is not a commit.
    /// </summary>
    public sealed class QuestLifecycleHostRoute : IHostCommandHandler
    {
        private readonly QuestLifecycleCommandHandler handler;
        private readonly IQuestLifecycleEffects effects;

        public QuestLifecycleHostRoute(QuestLifecycleCommandHandler handler, IQuestLifecycleEffects effects)
        {
            this.handler = handler ?? throw new ArgumentNullException(nameof(handler));
            this.effects = effects ?? throw new ArgumentNullException(nameof(effects));
        }

        public QuestLifecycleCommandRoute Route => handler.Route;

        public string HandlerToken => handler.HandlerToken;

        public int MaximumPayloadBytes => handler.MaximumPayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => handler.IntentPolicy;

        public HostCommandCustodyClass CustodyClass => handler.CustodyClass;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return handler.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            ActorOperationTerminalResult result = handler.Execute(context, canonicalPayload);
            if (result != null && result.State == ActorOperationReceiptState.Committed &&
                QuestLifecycleCommandHandler.TryDecodePayload(
                    handler.Route,
                    canonicalPayload,
                    out string questId,
                    out ulong _,
                    out QuestLifecycleOutcome outcome,
                    out long _))
            {
                effects.ApplyCommitted(handler.Route, questId, outcome);
            }

            return result;
        }
    }
}
