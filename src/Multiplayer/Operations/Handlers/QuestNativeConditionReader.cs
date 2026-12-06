using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Progression;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The trigger texts of one catalogued quest, and who owns each player
    /// parameter the texts read. Built from the story catalog by the host;
    /// this file reads no catalog itself.
    /// </summary>
    public sealed class QuestTriggerDefinition
    {
        private readonly Dictionary<string, string> ownership;

        /// <param name="startTrigger">The start trigger text, as the catalog holds it.</param>
        /// <param name="successTrigger">The success trigger text.</param>
        /// <param name="failTrigger">The fail trigger text.</param>
        /// <param name="parameterOwnership">Each declared player parameter's key and ownership.</param>
        public QuestTriggerDefinition(
            string startTrigger,
            string successTrigger,
            string failTrigger,
            IEnumerable<KeyValuePair<string, string>> parameterOwnership)
        {
            StartTrigger = startTrigger;
            SuccessTrigger = successTrigger;
            FailTrigger = failTrigger;
            ownership = new Dictionary<string, string>(StringComparer.Ordinal);
            if (parameterOwnership == null)
                return;
            foreach (KeyValuePair<string, string> pair in parameterOwnership)
            {
                if (pair.Key == null || pair.Value == null)
                    throw new ArgumentException("a declared parameter needs a key and an ownership");
                ownership.Add(pair.Key, pair.Value);
            }
        }

        /// <summary>The start trigger text, or null when the catalog has none.</summary>
        public string StartTrigger { get; }

        /// <summary>The success trigger text, or null when the catalog has none.</summary>
        public string SuccessTrigger { get; }

        /// <summary>The fail trigger text, or null when the catalog has none.</summary>
        public string FailTrigger { get; }

        /// <summary>The ownership the quest declares for a parameter, or null when it declares none.</summary>
        public string OwnershipOf(string parameterKey)
        {
            string owner;
            return parameterKey != null && ownership.TryGetValue(parameterKey, out owner) ? owner : null;
        }
    }

    /// <summary>
    /// The host's catalog of quest definitions, for the trigger reader. It
    /// answers for a quest the host holds a definition for, and for no other.
    /// A quest that is not catalogued is not a quest here (an achievement is
    /// not).
    /// </summary>
    public interface IQuestTriggerCatalog
    {
        bool TryGetDefinition(string questId, out QuestTriggerDefinition definition);
    }

    /// <summary>
    /// The one seam over the host's campaign state that the reader reads
    /// player parameters through. It answers for one character. The reader
    /// asks only for the host's own character, the one whose game evaluates
    /// the quest trigger; it never asks for the sender's.
    /// </summary>
    public interface IQuestParameterSource
    {
        /// <summary>The value of one parameter of one character, or false when the state holds none.</summary>
        bool TryReadParameter(string characterId, string parameterKey, out float value);
    }

    /// <summary>
    /// Why the reader refused a trigger. Zero is not a refusal.
    /// </summary>
    public enum QuestTriggerRefusal : byte
    {
        None = 0,

        /// <summary>The trigger asked for is not start, success or fail.</summary>
        UndefinedTrigger = 1,

        /// <summary>The host holds no definition for the quest.</summary>
        NoDefinition = 2,

        /// <summary>The text is outside the catalog grammar.</summary>
        UnknownForm = 3,

        /// <summary>A dice roll: a number or a parameter value from 0.01 up to 1.</summary>
        DiceRoll = 4,

        /// <summary>A call to a named function, which only a script step can evaluate.</summary>
        ScriptFunction = 5,

        /// <summary>A parameter the quest does not declare as shared_campaign.</summary>
        NotCampaignParameter = 6,

        /// <summary>The host has no character to read a parameter for.</summary>
        NoHostCharacter = 7,

        /// <summary>The state holds no finite value for the parameter.</summary>
        ParameterUnavailable = 8
    }

    /// <summary>
    /// The host's own reading of a quest trigger, for the quest lifecycle
    /// command handler. It interprets exactly the four catalog forms: blank
    /// (zero), 0 or 1, Ppar of a shared_campaign flag and 1-Ppar of one. It
    /// refuses every other text, with a reason, and it never calls game code
    /// or changes state.
    ///
    /// Ppar reads the host's own character through the parameter seam. The
    /// catalog declares each parameter's owner, and only shared_campaign
    /// values qualify, so the answer does not depend on which character holds
    /// it. A personal, session, local or world value is refused unread. A
    /// value from 0.01 up to 1 is a dice roll, refused as the handler refuses
    /// it, so the reader never hands the handler a chance.
    ///
    /// Built by the host composition through QuestNativeConditionSource, with
    /// the product catalog and parameter seams. No other product file builds it.
    /// </summary>
    public sealed class QuestNativeConditionReader : IQuestNativeConditions
    {
        /// <summary>The only ownership a parameter may have for a quest trigger to read it.</summary>
        public const string CampaignOwnership = "shared_campaign";

        /// <summary>
        /// The least value at which native EvaluateChance can fire. The
        /// command suite pins it equal to the handler's ChanceFloor.
        /// </summary>
        public const float ChanceFloor = 0.01f;

        /// <summary>From this value on EvaluateChance always fires. Pinned like ChanceFloor.</summary>
        public const float CertainValue = 1f;

        private readonly IQuestTriggerCatalog catalog;
        private readonly IQuestParameterSource parameters;
        private readonly Func<string> hostCharacterId;

        public QuestNativeConditionReader(
            IQuestTriggerCatalog catalog,
            IQuestParameterSource parameters,
            Func<string> hostCharacterId)
        {
            this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            this.parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
            this.hostCharacterId = hostCharacterId ?? throw new ArgumentNullException(nameof(hostCharacterId));
        }

        public bool TryReadTrigger(string questId, QuestNativeTrigger trigger, out float value)
        {
            return TryEvaluate(questId, trigger, out value, out QuestTriggerRefusal _);
        }

        /// <summary>
        /// Evaluates one trigger of one quest. True gives the number native
        /// SmartExpression would evaluate to; false gives the reason.
        /// </summary>
        public bool TryEvaluate(string questId, QuestNativeTrigger trigger, out float value, out QuestTriggerRefusal refusal)
        {
            value = 0f;
            refusal = QuestTriggerRefusal.None;

            QuestTriggerDefinition definition;
            string text;
            switch (trigger)
            {
                case QuestNativeTrigger.Start:
                case QuestNativeTrigger.Success:
                case QuestNativeTrigger.Fail:
                    if (string.IsNullOrEmpty(questId) || !catalog.TryGetDefinition(questId, out definition) || definition == null)
                        return Refuse(QuestTriggerRefusal.NoDefinition, out refusal);
                    text = TextOf(definition, trigger);
                    break;
                default:
                    return Refuse(QuestTriggerRefusal.UndefinedTrigger, out refusal);
            }

            string key;
            QuestTriggerForm form = QuestTriggerGrammar.Classify(text, out key);
            switch (form)
            {
                case QuestTriggerForm.Blank:
                    return true;

                case QuestTriggerForm.Number:
                    value = text == "1" ? CertainValue : 0f;
                    return true;

                case QuestTriggerForm.Ppar:
                case QuestTriggerForm.OneMinusPpar:
                    return ReadParameter(definition, form, key, out value, out refusal);

                default:
                    return RefuseText(text, out refusal);
            }
        }

        private bool ReadParameter(
            QuestTriggerDefinition definition,
            QuestTriggerForm form,
            string key,
            out float value,
            out QuestTriggerRefusal refusal)
        {
            value = 0f;
            refusal = QuestTriggerRefusal.None;
            if (definition.OwnershipOf(key) != CampaignOwnership)
                return Refuse(QuestTriggerRefusal.NotCampaignParameter, out refusal);

            string character = hostCharacterId();
            if (string.IsNullOrEmpty(character))
                return Refuse(QuestTriggerRefusal.NoHostCharacter, out refusal);

            float raw;
            if (!parameters.TryReadParameter(character, key, out raw) || IsNotFinite(raw))
                return Refuse(QuestTriggerRefusal.ParameterUnavailable, out refusal);

            float read = form == QuestTriggerForm.OneMinusPpar ? 1f - raw : raw;
            if (IsNotFinite(read))
                return Refuse(QuestTriggerRefusal.ParameterUnavailable, out refusal);
            if (IsChance(read))
                return Refuse(QuestTriggerRefusal.DiceRoll, out refusal);

            value = read;
            return true;
        }

        private static bool RefuseText(string text, out QuestTriggerRefusal refusal)
        {
            double number;
            if (QuestTriggerGrammar.TryParseDecimal(text, out number) &&
                number >= ChanceFloor && number < CertainValue)
                return Refuse(QuestTriggerRefusal.DiceRoll, out refusal);
            if (QuestTriggerGrammar.IsFunctionCall(text))
                return Refuse(QuestTriggerRefusal.ScriptFunction, out refusal);
            return Refuse(QuestTriggerRefusal.UnknownForm, out refusal);
        }

        private static bool Refuse(QuestTriggerRefusal reason, out QuestTriggerRefusal refusal)
        {
            refusal = reason;
            return false;
        }

        private static string TextOf(QuestTriggerDefinition definition, QuestNativeTrigger trigger)
        {
            if (trigger == QuestNativeTrigger.Start)
                return definition.StartTrigger;
            return trigger == QuestNativeTrigger.Success ? definition.SuccessTrigger : definition.FailTrigger;
        }

        /// <summary>From the chance floor up to, not including, 1: a roll native EvaluateChance makes.</summary>
        private static bool IsChance(float value)
        {
            return value >= ChanceFloor && value < CertainValue;
        }

        private static bool IsNotFinite(float value)
        {
            return float.IsNaN(value) || float.IsInfinity(value);
        }
    }

    /// <summary>
    /// Builds the condition source the quest lifecycle command handler takes.
    /// The handler asks for it once per command, so each call returns a
    /// reader over the current campaign state. The host composition is the
    /// only caller; its seams are the product adapters of QuestHostSeams.
    /// </summary>
    public static class QuestNativeConditionSource
    {
        public static Func<IQuestNativeConditions> Create(
            IQuestTriggerCatalog catalog,
            IQuestParameterSource parameters,
            Func<string> hostCharacterId)
        {
            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));
            if (parameters == null)
                throw new ArgumentNullException(nameof(parameters));
            if (hostCharacterId == null)
                throw new ArgumentNullException(nameof(hostCharacterId));

            return () => new QuestNativeConditionReader(catalog, parameters, hostCharacterId);
        }
    }
}
