// The upper report separates carried items outside the main inventory from the bag.
using System.Collections.Generic;

public static class AIBagText
{
    // "본 가방 밖 칸: PlayerGrave 1(30번 칸). 꺼내 쓰기·보관·제작·먹기는 본 가방(0~29번 칸)만 씀." or "" when none
    public static string OutsideLine(IList<(string item, int count, int slot)> outside, int mainStart, int mainEnd)
    {
        if (outside == null || outside.Count == 0) return "";
        var parts = new List<string>();
        foreach (var x in outside) parts.Add($"{x.item} {x.count}({x.slot}번 칸)");
        return $"본 가방 밖 칸: {string.Join(", ", parts)}. 꺼내 쓰기·보관·제작·먹기는 본 가방({mainStart}~{mainEnd - 1}번 칸)만 씀.";
    }
}

// Food choices show timed effects that match the character's active conditions.
public static class AIFoodEffectText
{
    public static string Name(string conditionId, int value)
        => conditionId == "HealOverTime" ? $"체력 회복(값 {value})" : conditionId == "HealthAddition" ? $"체력 {(value >= 0 ? "+" : "")}{value}" : $"{conditionId}(값 {value})";
    // 검수 고칠 것-2: "health went down after eating it" is kept only when no enemy was within HarmEnemyRange while
    // eating (else a hit taken while eating read as the food's effect) or the food's own data lowers health, and is said
    // for HarmMaxAgeSeconds after that eating
    public const float HarmEnemyRange = 8f;
    public const float HarmMaxAgeSeconds = 120f;
    public static bool HarmKept(int before, int after, bool enemyNear, bool foodHurts) => after < before && (!enemyNear || foodHurts);
    public static string HarmText(string food, int before, int after, float ageSec)
        => after < before && ageSec >= 0f && ageSec <= HarmMaxAgeSeconds ? $" 지난번({ageSec:F0}초 전) {food}를 먹은 1초 뒤 체력 {before}→{after}(줄었음)." : "";
}
