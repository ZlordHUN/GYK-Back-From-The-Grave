using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The functions the native expression evaluator registers
    /// (<c>SmartExpression.CheckExpressionInit</c>). Expressions are embedded in
    /// craft definitions, logic entries, buffs and flow nodes, so one of these
    /// functions can run on any peer at any time with no script context at all.
    /// </summary>
    internal static partial class ScriptEffectCatalog
    {
        /// <summary>
        /// The most expression functions the table may hold. The native
        /// evaluator registers 65; the headroom is for a game update, and a
        /// larger table is refused whole.
        /// </summary>
        internal const int MaxExpressionFunctions = 128;

        /// <summary>
        /// One row per registered function, in native registration order:
        /// <c>Name|Effects|PlayerBinding|Continuation|Status|CoverageSite</c>.
        /// <para>
        /// The name set, the order, which functions name the local player,
        /// the context object or the item list, and which run a script, fire an
        /// event, open a window or redraw an object are re-derived from the
        /// decompiled source by the suite. The effect class and the read/write
        /// split are a reviewed judgement that the suite can only keep
        /// consistent with those facts.
        /// </para>
        /// <para>
        /// The status column is a survey with one narrow criterion, so that it
        /// can be recomputed: a row is <c>Partial</c> exactly when an online
        /// Harmony patch targets a native method the function body calls
        /// directly, on the overload and receiver the function uses, and the
        /// row names the first such patch. Patches on anything a callee goes on
        /// to call, and the state lanes that replicate what a function leaves
        /// behind, were not surveyed, so <c>Open</c> does not mean that no mod
        /// code is ever reached. <c>Partial</c> does not mean partly safe
        /// either: no row is <c>Enforced</c>, because no site decides which
        /// player an expression acted for.
        /// </para>
        /// <para>
        /// Seven rows carry a fact by review that their own body does not
        /// show. <c>AddBuff</c>, <c>AddBuffLen</c> and <c>RemoveBuff</c> change
        /// the local player's parameters inside <c>BuffsLogics</c>.
        /// <c>TakeWaterFromPump</c> throws its drop towards the local player's
        /// position. <c>ForceExecute</c> and <c>ForceExecuteCond</c> start
        /// scripts, a timer and object events inside <c>LogicData.Execute</c>.
        /// <c>UnlockTech</c> only opens a window; the unlock happens when that
        /// window is confirmed, after the expression has returned.
        /// </para>
        /// <para>
        /// Keep this initializer free of comments and of quotes inside rows: a
        /// source audit reads it with a regular expression.
        /// </para>
        /// </summary>
        private static readonly string[] ExpressionFunctionTable =
        {
            "WGOpar|Query|ContextWgoOnly|Synchronous|Open|",
            "Ppar|Query|LocalPlayerRead|Synchronous|Open|",
            "Ife|Query|NoPlayer|Synchronous|Open|",
            "Ifn|Query|NoPlayer|Synchronous|Open|",
            "GetDay|Query|NoPlayer|Synchronous|Open|",
            "IsDay|Query|NoPlayer|Synchronous|Open|",
            "IsNight|Query|NoPlayer|Synchronous|Open|",
            "GetTime|Query|NoPlayer|Synchronous|Open|",
            "GetTotalTime|Query|NoPlayer|Synchronous|Open|",
            "GetSessionTime|Query|NoPlayer|Synchronous|Open|",
            "SetPpar|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Players/PlayerParamSyncPatches.cs#SetParam_StringFloat_Prefix",
            "AddPpar|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Players/PlayerParamSyncPatches.cs#SetParam_StringFloat_Prefix",
            "DecPpar|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Players/PlayerParamSyncPatches.cs#SetParam_StringFloat_Prefix",
            "MultiplyPpar|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Players/PlayerParamSyncPatches.cs#SetParam_StringFloat_Prefix",
            "DividePpar|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Players/PlayerParamSyncPatches.cs#SetParam_StringFloat_Prefix",
            "HasOverheadBody|Query|LocalPlayerRead|Synchronous|Partial|Patches/Online/World/OnlineInteractionPatches.cs#GetOverheadItem_Postfix",
            "HasBodyInWGO|Query|ContextWgoOnly|Synchronous|Open|",
            "CanTakeWoodFromWGO|Query|LocalPlayerRead|Synchronous|Open|",
            "CanTakeStoneFromWGO|Query|LocalPlayerRead|Synchronous|Open|",
            "CanTakeOreMetalFromWGO|Query|LocalPlayerRead|Synchronous|Open|",
            "HasItemInWGO|Query|ContextWgoOnly|Synchronous|Open|",
            "TakeItemFromWGO|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/InventoryMutationSyncPatches.cs#Item_RemoveItemByItem_Postfix",
            "CanPutOverheadToWGO|Query|LocalPlayerRead|Synchronous|Partial|Patches/Online/World/OnlineInteractionPatches.cs#GetOverheadItem_Postfix",
            "CanPutOverheadToCrematorium|Query|LocalPlayerRead|Synchronous|Partial|Patches/Online/World/OnlineInteractionPatches.cs#GetOverheadItem_Postfix",
            "PutPromoZombie|CampaignMutation+CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/InventoryMutationSyncPatches.cs#WorldGameObject_AddToInventory_Postfix",
            "CanTakePromoZombie|Query|ContextWgoOnly|Synchronous|Open|",
            "TakePromoZombie|CampaignMutation+CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/World/WGODestructionPatches.cs#DestroyMe_Prefix",
            "CanLinkOverheadZombieWorker|Query|LocalPlayerRead|Synchronous|Open|",
            "LinkOverheadZombieWorker|CampaignMutation+CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/ZombieWorkerLinkTakePatches.cs#LinkTakeHold_Prefix",
            "HasLinkedZombieWorker|Query|ContextWgoOnly|Synchronous|Open|",
            "TakeLinkedZombieWorker|CampaignMutation+CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/ZombieWorkerLinkTakePatches.cs#LinkTakeHold_Prefix",
            "LinkOverheadWorkerToMine|CampaignMutation+CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/ZombieWorkerLinkTakePatches.cs#LinkTakeHold_Prefix",
            "TakeLinkedWorkerFromMine|CampaignMutation+CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/ZombieWorkerLinkTakePatches.cs#LinkTakeHold_Prefix",
            "PutOverheadToWGO|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/InventoryMutationSyncPatches.cs#WorldGameObject_AddToInventory_Postfix",
            "PutBarmanToWGO|CampaignMutation+CharacterMutation+SharedPresentation+ControlFlow|LocalPlayerWrite|Synchronous+NestedScript|Partial|Patches/Online/Progression/CutsceneSyncPatches.cs#RunFlowScript_Prefix",
            "OpenCraft|InitiatorOnlyUi|ContextWgoOnly|Synchronous|Open|",
            "GetZoneQ|Query|NoPlayer|Synchronous|Open|",
            "AddBuff|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/PersonalBuffUsagePatches.cs#AddBuffPrefix",
            "AddBuffLen|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/PersonalBuffUsagePatches.cs#AddBuffPrefix",
            "RemoveBuff|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/PersonalBuffUsagePatches.cs#RemoveBuffPrefix",
            "BlackList|CampaignMutation+ControlFlow|NoPlayer|Synchronous|Partial|Patches/Online/Progression/TechSyncPatches.cs#GameLogics_AddToBlackList_Postfix",
            "ForceExecute|CampaignMutation+ControlFlow|NoPlayer|Synchronous+NestedScript+WgoEvent+NativeTimer|Partial|Patches/Online/Players/PlayerParamSyncPatches.cs#ForceExecute_Postfix",
            "ForceExecuteCond|CampaignMutation+ControlFlow|NoPlayer|Synchronous+NestedScript+WgoEvent+NativeTimer|Partial|Patches/Online/Players/PlayerParamSyncPatches.cs#ForceExecuteCond_Postfix",
            "UnlockTech|CampaignMutation+InitiatorOnlyUi|NoPlayer|Synchronous+LatentOutput|Partial|Patches/Online/Progression/TechSyncPatches.cs#TechUnlockDialogGUI_Open_Postfix",
            "UnlockCraft|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/Progression/TechSyncPatches.cs#UnlockCraft_Postfix",
            "IsNotCraftingNow|Query|ContextWgoOnly|Synchronous|Open|",
            "OpenPorterStationGUI|InitiatorOnlyUi|ContextWgoOnly|Synchronous|Open|",
            "OpenResurrectionGUI|InitiatorOnlyUi|ContextWgoOnly|Synchronous|Open|",
            "IsDLCAvailable|Query|NoPlayer|Synchronous|Open|",
            "IsCraftUnlocked|Query|NoPlayer|Synchronous|Open|",
            "CanTakeWaterFromPump|Query|ContextWgoOnly|Synchronous|Open|",
            "TakeWaterFromPump|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous|Partial|Patches/Online/Gameplay/InventoryMutationSyncPatches.cs#Item_RemoveItemById_Postfix",
            "TakeWaterFromRefugeeWell|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|",
            "StartEvent|ControlFlow|ContextWgoOnly|Synchronous+WgoEvent|Partial|Patches/Online/Progression/CutsceneSyncPatches.cs#WorldGameObjectFireEvent_Prefix",
            "PlayerHasOverheadItem|Query|LocalPlayerRead|Synchronous|Partial|Patches/Online/World/OnlineInteractionPatches.cs#GetOverheadItem_Postfix",
            "UnlockRandomAlchemy|CampaignMutation+InitiatorOnlyUi|LocalPlayerRead|Synchronous|Partial|Patches/Online/Progression/TechSyncPatches.cs#TechUnlockDialogGUI_Open_Postfix",
            "UnlockAlchemy|CampaignMutation+InitiatorOnlyUi|NoPlayer|Synchronous|Partial|Patches/Online/Progression/TechSyncPatches.cs#TechUnlockDialogGUI_Open_Postfix",
            "OpenSoulContainerWindow|InitiatorOnlyUi|ContextWgoOnly|Synchronous|Open|",
            "OpenSoulHealingWindow|InitiatorOnlyUi|ContextWgoOnly|Synchronous|Open|",
            "FillCraftsList|InitiatorOnlyUi|ContextWgoOnly|Synchronous|Open|",
            "OpenSoulWorkbenchWindow|InitiatorOnlyUi|ContextWgoOnly|Synchronous|Open|",
            "GetItemPar|Query|ItemListOnly|Synchronous|Open|",
            "SetItemPar|CampaignMutation|ItemListOnly|Synchronous|Open|",
            "GetItemRS|Query|ItemListOnly|Synchronous|Open|",
            "GetItemWS|Query|ItemListOnly|Synchronous|Open|"
        };

        // Declared after the table it parses: within one part of a class the
        // field initializers run in textual order.
        private static readonly Table ExpressionFunctions = BuildExpressionFunctions(ExpressionFunctionTable);

        /// <summary>
        /// Looks one function up by the exact name scripts use. An unknown
        /// name, and every name while the table fails review, is refused: the
        /// caller must treat an unclassified function as undecided, never as
        /// harmless.
        /// </summary>
        internal static bool TryGetExpressionFunction(string name, out ScriptEffectRule rule)
        {
            return TryFind(ExpressionFunctions, name, out rule);
        }

        /// <summary>
        /// The same lookup against a supplied table. It exists so the claim
        /// that a table with any violation answers nothing can be exercised:
        /// the production table never fails review, so that path would
        /// otherwise never run. The rows are parsed by the code that parses the
        /// production table and searched by the code that searches it.
        /// </summary>
        internal static bool TryGetExpressionFunction(string[] rows, string name, out ScriptEffectRule rule)
        {
            return TryFind(BuildExpressionFunctions(rows), name, out rule);
        }

        private static bool TryFind(Table table, string name, out ScriptEffectRule rule)
        {
            rule = null;
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
                return false;
            return table.Index.TryGetValue(name, out rule);
        }

        /// <summary>Every classified function, in native registration order.</summary>
        internal static ScriptEffectRule[] GetExpressionFunctions()
            => (ScriptEffectRule[])ExpressionFunctions.Rules.Clone();

        /// <summary>The declared rows as text, for a comparison with the source.</summary>
        internal static string[] GetExpressionFunctionTable()
            => (string[])ExpressionFunctionTable.Clone();

        /// <summary>
        /// Checks a table of expression-function rows. The production table is
        /// checked through <see cref="Validate"/>; this overload exists so the
        /// refusal of each malformed row class can be exercised without
        /// editing the table.
        /// </summary>
        internal static bool ValidateExpressionFunctions(string[] rows, out string firstViolation)
        {
            ScriptEffectRule[] rules;
            return TryReadExpressionFunctions(rows, out rules, out firstViolation);
        }

        /// <summary>
        /// Parses a table of expression-function rows and hands back what a
        /// caller of that table would be able to see. On any violation that is
        /// an empty array, never the rows that parsed before the bad one.
        /// </summary>
        internal static bool TryReadExpressionFunctions(string[] rows, out ScriptEffectRule[] rules,
            out string firstViolation)
        {
            Table table = BuildExpressionFunctions(rows);
            rules = (ScriptEffectRule[])table.Rules.Clone();
            firstViolation = table.Violation;
            return firstViolation == null;
        }

        /// <summary>
        /// An expression function always hands its value back to the evaluator
        /// in the same call, so every row must be synchronous whatever else it
        /// starts.
        /// </summary>
        private static Table BuildExpressionFunctions(string[] rows)
        {
            return BuildTable(rows, RuleColumnCount, MaxExpressionFunctions,
                ScriptContinuation.Synchronous, "expression function");
        }

        private static string DescribeExpressionFunctions()
        {
            ScriptEffectRule[] rules = ExpressionFunctions.Rules;
            int query = 0, campaign = 0, character = 0, presentation = 0, ui = 0, controlFlow = 0;
            int playerRead = 0, playerWrite = 0, deferred = 0;
            int open = 0, partial = 0, enforced = 0;
            for (int i = 0; i < rules.Length; i++)
            {
                ScriptEffectRule rule = rules[i];
                if (rule.Has(ScriptEffects.Query)) query++;
                if (rule.Has(ScriptEffects.CampaignMutation)) campaign++;
                if (rule.Has(ScriptEffects.CharacterMutation)) character++;
                if (rule.Has(ScriptEffects.SharedPresentation)) presentation++;
                if (rule.Has(ScriptEffects.InitiatorOnlyUi)) ui++;
                if (rule.Has(ScriptEffects.ControlFlow)) controlFlow++;
                if (rule.PlayerBinding == ScriptPlayerBinding.LocalPlayerRead) playerRead++;
                if (rule.PlayerBinding == ScriptPlayerBinding.LocalPlayerWrite) playerWrite++;
                if (rule.Continuation != ScriptContinuation.Synchronous) deferred++;
                switch (rule.Status)
                {
                    case ScriptCoverageStatus.Open: open++; break;
                    case ScriptCoverageStatus.Partial: partial++; break;
                    case ScriptCoverageStatus.Enforced: enforced++; break;
                }
            }
            return "expression functions=" + rules.Length +
                " query=" + query +
                " campaign=" + campaign +
                " character=" + character +
                " presentation=" + presentation +
                " ui=" + ui +
                " control-flow=" + controlFlow +
                " local-player-read=" + playerRead +
                " local-player-write=" + playerWrite +
                " deferred=" + deferred +
                " open=" + open +
                " partial=" + partial +
                " enforced=" + enforced;
        }
    }
}
