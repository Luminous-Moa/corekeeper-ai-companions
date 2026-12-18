using System;
using System.Collections.Generic;

// Pure facility classification and base-plan placement rules derived from game component properties.
public static class AIFacilityRules
{
    // Matches CraftingType.Simple (enum value 0).
    public const int CraftingTypeSimple = 0;

    public static bool IsPowerSource(bool isPlaceable, bool hasElectricity, int sourceEnergy, bool isLever)
        => isPlaceable && hasElectricity && sourceEnergy > 1 && !isLever;

    public static bool IsMaintenance(bool isPlaceable, bool hasCrafting, int craftingType, int recipeCount)
        => isPlaceable && hasCrafting && craftingType == CraftingTypeSimple && recipeCount == 0;

    public static bool IsSharedBaseFacility(bool isCraftStation, bool isMaintenance, bool isPowerSource)
        => isCraftStation || isMaintenance || isPowerSource;

    public static string RowKindFor(bool isChest, bool isPot, bool isPowerSource, bool isProcess, bool requiresElectricity, bool isMakeByName)
    {
        if (isChest) return "chest";
        if (isPot) return "cook";
        if (isPowerSource || (isProcess && requiresElectricity)) return "station";
        if (isProcess) return "smelt";
        if (isMakeByName) return "make";
        return "station";
    }

    public static bool NearElectricalAnchor(bool isPowerSource, bool requiresElectricity)
        => isPowerSource || requiresElectricity;

    // Coordinates of placed slots holding electrical sources or consumers for adjacent placement.
    public static List<(int x, int y)> ElectricalNearSlots(IList<BasePlanSlot> slots, Func<string, bool> isElectricalAnchor)
    {
        var anchors = new List<(int x, int y)>();
        if (slots == null || isElectricalAnchor == null) return anchors;
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (s == null || s.State != BasePlanSlot.Placed) continue;
            string name = !string.IsNullOrEmpty(s.Seen) ? s.Seen : s.Item;
            if (!string.IsNullOrEmpty(name) && isElectricalAnchor(name))
                anchors.Add((s.X, s.Y));
        }
        return anchors;
    }
}
