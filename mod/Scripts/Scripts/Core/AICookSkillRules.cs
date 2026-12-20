using System;

public readonly struct CookBonusCounts
{
    public readonly int Normal;
    public readonly int Rare;
    public readonly int Epic;

    public int Total => Normal + Rare + Epic;

    public CookBonusCounts(int normal, int rare, int epic)
    {
        Normal = normal;
        Rare = rare;
        Epic = epic;
    }
}

// Pure calculation for Core Keeper cooking take bonus food rolls.
public static class AICookSkillRules
{
    public static float ExtraFoodChance(int conditionEffectValue)
    {
        return conditionEffectValue > 0 ? conditionEffectValue / 1000f : 0f;
    }

    public static float RareFoodChance(int conditionValue)
    {
        return conditionValue > 0 ? conditionValue / 100f : 0f;
    }

    public static bool IsUpgradedIngredient(
        bool primaryIsFlower, bool primaryIsRare, bool primaryIsLegendary,
        bool secondaryIsFlower, bool secondaryIsRare, bool secondaryIsLegendary)
    {
        if (primaryIsFlower && primaryIsRare) return true;
        if (secondaryIsFlower && secondaryIsRare) return true;
        return primaryIsLegendary || secondaryIsLegendary;
    }

    public static CookBonusCounts RollExtraFood(
        int amount,
        float extraChance,
        float rareChance,
        bool upgradedIngredient,
        Func<float> nextFloat)
    {
        if (amount <= 0 || extraChance <= 0f || nextFloat == null) return default;
        int normal = 0, rare = 0, epic = 0;
        for (int i = 0; i < amount; i++)
        {
            if (!(nextFloat() < extraChance)) continue;
            if (nextFloat() < rareChance)
            {
                if (upgradedIngredient) epic++;
                else rare++;
            }
            else if (upgradedIngredient)
            {
                rare++;
            }
            else
            {
                normal++;
            }
        }
        return new CookBonusCounts(normal, rare, epic);
    }
}
