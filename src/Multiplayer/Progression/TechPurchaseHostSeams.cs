using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's technology facts, read from the native balance data and the
    /// host's own save. A technology the balance data does not hold, or one
    /// whose definition the planner cannot copy, is not a technology here.
    /// </summary>
    internal sealed class NativeTechPurchaseFacts : ITechPurchaseHostFacts
    {
        public bool TryReadDefinition(string technologyId, out TechnologyDefinitionView definition)
        {
            definition = null;
            TechDefinition data = GameBalance.me?.GetDataOrNull<TechDefinition>(technologyId);
            if (data == null)
                return false;

            TechnologyPrice price = PriceOf(data);
            if (price == null)
                return false;

            var parents = new List<string>();
            if (data.parents != null)
            {
                foreach (TechDefinition parent in data.parents)
                {
                    if (parent != null)
                        parents.Add(parent.id);
                }
            }

            return TechnologyDefinitionView.TryCreate(technologyId, price, parents,
                data.crafts ?? new List<string>(), data.works ?? new List<string>(),
                data.phrases ?? new List<string>(), data.perks ?? new List<string>(),
                data.flowscript ?? string.Empty, data.hidden, data.invisible, (int)data.requires_dlc,
                out definition);
        }

        public ITechnologyCampaignView Campaign
        {
            get
            {
                GameSave save = MainGame.me?.save;
                return save == null ? null : new NativeTechPurchaseCampaign(save);
            }
        }

        /// <summary>The price a definition states, copied the same way for the host and the buyer.</summary>
        internal static TechnologyPrice PriceOf(TechDefinition data)
        {
            var keys = new List<string>();
            var values = new List<float>();
            if (data.price != null)
            {
                foreach (string key in data.price.Types)
                {
                    keys.Add(key);
                    values.Add(data.price.Get(key, 0f));
                }
            }

            return TechnologyPrice.TryCreate(keys, values, out TechnologyPrice price) ? price : null;
        }
    }

    /// <summary>The host's campaign lists, read from its save at the moment of the question.</summary>
    internal sealed class NativeTechPurchaseCampaign : ITechnologyCampaignView
    {
        private readonly GameSave save;

        public NativeTechPurchaseCampaign(GameSave save)
        {
            this.save = save ?? throw new ArgumentNullException(nameof(save));
        }

        public bool IsUnlocked(string technologyId) { return Has(save.unlocked_techs, technologyId); }
        public bool IsRevealed(string technologyId) { return Has(save.revealed_techs, technologyId); }
        public bool IsVisible(string technologyId) { return Has(save.visible_techs, technologyId); }
        public bool HasCraft(string craftId) { return Has(save.unlocked_crafts, craftId); }
        public bool HasWork(string workId) { return Has(save.unlocked_works, workId); }
        public bool HasPhrase(string phraseId) { return Has(save.unlocked_phrases, phraseId); }
        public bool HasPerk(string perkId) { return Has(save.unlocked_perks, perkId); }

        public bool IsDlcAvailable(int dlc)
        {
            return DLCEngine.IsDLCAvailable((DLCEngine.DLCVersion)dlc);
        }

        private static bool Has(List<string> list, string id)
        {
            return list != null && id != null && list.Contains(id);
        }
    }

    /// <summary>
    /// The native side of a committed purchase: the host unlocks the technology
    /// through the native save. The existing unlock broadcast then reaches every
    /// player, so no member applies the purchase from this command.
    /// </summary>
    internal sealed class NativeTechPurchaseEffects : ITechPurchaseEffects
    {
        public void ApplyCommitted(string technologyId)
        {
            GameSave save = MainGame.me?.save;
            if (save == null || string.IsNullOrEmpty(technologyId))
            {
                CoopMod.Logger.LogWarning("[TechPurchase] Committed purchase did not reach the native game: " + technologyId);
                return;
            }

            try
            {
                save.UnlockTech(technologyId);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[TechPurchase] Native unlock failed for " + technologyId + ": " + ex.GetType().Name);
            }
        }
    }

    /// <summary>The live purchase sources the host composition is built with.</summary>
    internal static class TechPurchaseHostSeams
    {
        internal static TechPurchaseRouteSources Live()
        {
            return new TechPurchaseRouteSources(new NativeTechPurchaseFacts(), new NativeTechPurchaseEffects());
        }
    }
}
