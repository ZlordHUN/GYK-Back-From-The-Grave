using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Closed source inventory for installed native body-capacity producers.
    /// The raw graph audit found only two connected increments; neighboring
    /// absolute Set(2/3) nodes are disconnected and never authorize a write.
    /// </summary>
    internal static class CampaignBodyCapacityProducerPolicy
    {
        internal static bool TryGetOccurrence(
            string scriptName,
            string graphName,
            string parameterName,
            float amount,
            float positionX,
            float positionY,
            out CampaignBodyCapacityOccurrence occurrence)
        {
            occurrence = default(CampaignBodyCapacityOccurrence);
            if (!IsApprovedInquisitorIncrement(scriptName, graphName,
                    parameterName, amount, positionX, positionY))
                return false;
            occurrence = positionX == 9030f
                ? CampaignBodyCapacityOccurrence.NpcInquisitorNode9030_8820
                : CampaignBodyCapacityOccurrence.NpcInquisitorNode15330_14745;
            return true;
        }

        internal static bool TryGetOccurrenceSite(
            CampaignBodyCapacityOccurrence occurrence,
            out float positionX,
            out float positionY)
        {
            switch (occurrence)
            {
                case CampaignBodyCapacityOccurrence.NpcInquisitorNode9030_8820:
                    positionX = 9030f;
                    positionY = 8820f;
                    return true;
                case CampaignBodyCapacityOccurrence.NpcInquisitorNode15330_14745:
                    positionX = 15330f;
                    positionY = 14745f;
                    return true;
                default:
                    positionX = 0f;
                    positionY = 0f;
                    return false;
            }
        }

        internal static bool IsApprovedQuestMinimum(
            string source,
            float minimum)
            => string.Equals(source,
                    "task milestone 'bishop_church_opened'",
                    StringComparison.Ordinal) && minimum == 1f;

        internal static bool IsApprovedInquisitorIncrement(
            string scriptName,
            string graphName,
            string parameterName,
            float amount,
            float positionX,
            float positionY)
        {
            if (!string.Equals(scriptName, "npc_inquisitor", StringComparison.Ordinal) ||
                !string.Equals(graphName, "npc_inquisitor", StringComparison.Ordinal) ||
                !string.Equals(parameterName, "body_max", StringComparison.Ordinal) ||
                amount != 1f)
                return false;

            return (positionX == 9030f && positionY == 8820f) ||
                   (positionX == 15330f && positionY == 14745f);
        }
    }
}
