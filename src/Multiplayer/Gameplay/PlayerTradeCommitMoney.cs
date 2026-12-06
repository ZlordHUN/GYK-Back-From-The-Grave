using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Plans a bronze-denominated credit without saturation or silent loss when
    /// stored in the game's float money field. This does not mutate player data.
    /// </summary>
    internal static class PlayerTradeCommitMoney
    {
        private const int MaximumMoneyBronze = 999999999;

        public static bool TryPlan(
            float currentMoney, int incomingBronze,
            out float resultingMoney, out int resultingBronze)
        {
            resultingMoney = 0f;
            resultingBronze = 0;
            if (float.IsNaN(currentMoney) || float.IsInfinity(currentMoney) ||
                currentMoney < 0f || incomingBronze < 0 ||
                incomingBronze > MaximumMoneyBronze)
                return false;

            double roundedCurrent = Math.Round(
                (double)currentMoney * 100.0, MidpointRounding.AwayFromZero);
            if (roundedCurrent < 0.0 || roundedCurrent > MaximumMoneyBronze)
                return false;
            int currentBronze = (int)roundedCurrent;
            if (incomingBronze == 0)
            {
                // No credit means no normalization of an existing native float.
                resultingMoney = currentMoney;
                resultingBronze = currentBronze;
                return true;
            }

            long total = (long)currentBronze + incomingBronze;
            if (total > MaximumMoneyBronze)
                return false;

            float storedMoney = (float)(total / 100.0);
            double storedBronze = Math.Round(
                (double)storedMoney * 100.0, MidpointRounding.AwayFromZero);
            if (float.IsNaN(storedMoney) || float.IsInfinity(storedMoney) ||
                storedBronze != total)
                return false;

            resultingMoney = storedMoney;
            resultingBronze = (int)total;
            return true;
        }
    }
}
