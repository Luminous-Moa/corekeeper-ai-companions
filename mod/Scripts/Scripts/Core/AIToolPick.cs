// AIToolPick — the best tool of a kind among those this character can make now, and the blocked step's words about the tool it
// lacks (a mining tool too weak or none, no hoe, water can or shovel). Unity-free: core-tests TOOLPICK. The game side (AIToolFacts) reads
// the options from AICraftChain and the game data.
using System;
using System.Collections.Generic;

public enum ToolKind { Mining, Hoe, WaterCan, Shovel }

public struct ToolOption
{
    public string Id;
    public int Score1;   // mining bonus (Mining), item level (Hoe), water capacity (WaterCan), digging damage (Shovel)
    public float Score2;   // mining efficiency (Mining); 0 otherwise
    public string PlaceWords;   // where it is made now
    public List<(string Item, int Need, int Have)> Mats;
}

public static class AIToolPick
{
    // The best option: the larger Score1, then the larger Score2, then the smaller Id; -1 when none.
    public static int Best(IReadOnlyList<ToolOption> o)
    {
        int best = -1;
        if (o == null) return best;
        for (int i = 0; i < o.Count; i++)
        {
            if (best < 0) { best = i; continue; }
            var a = o[i]; var b = o[best];
            if (a.Score1 != b.Score1) { if (a.Score1 > b.Score1) best = i; continue; }
            if (Math.Abs(a.Score2 - b.Score2) > 0.0001f) { if (a.Score2 > b.Score2) best = i; continue; }
            if (string.CompareOrdinal(a.Id, b.Id) < 0) best = i;
        }
        return best;
    }

    public static string KindWord(ToolKind k) => k == ToolKind.Mining ? "캐는 도구" : k == ToolKind.Hoe ? "괭이" : k == ToolKind.Shovel ? "삽" : "물뿌리개";

    // A farming tool is missing. head: start with '{kind} 없음 — ' (false where the words before already say so).
    public static string MissingWords(ToolKind k, ToolOption? best, string fallbackId, string fallbackChain, string brokenId, string repairWords, bool head = true)
    {
        string kw = KindWord(k);
        string s = head ? $"{kw} 없음 — " : "";
        if (best.HasValue) s += $"지금 만들 수 있는 가장 좋은 {kw}: {best.Value.Id}(만드는 곳 {best.Value.PlaceWords}) {AICraftChain.MatsWords(best.Value.Mats)}";
        else
        {
            s += $"만들 곳이 있는 {kw} 레시피 없음";
            if (!string.IsNullOrEmpty(fallbackChain)) s += $"; 아는 것 가운데 가장 좋은 {fallbackId}: {fallbackChain}";
        }
        return s + BrokenWords(brokenId, repairWords);
    }

    // The mining tool cannot break the wall (needRed: its reduction). haveId: the tool the hand takes ("" bare hands), haveGross: its
    // estimated damage of one hit; better: the best tool that can be made now and is stronger, betterGross: its estimated damage;
    // fallbackChain: the chain to the best known tool without a place to make it ("" none).
    public static string ShortWords(string haveId, int haveGross, int needRed, ToolOption? better, int betterGross, string fallbackId, string fallbackChain, string brokenId, string repairWords)
    {
        string s = $"지금 가진 캐는 도구로 못 캠 — 가장 나은 {(string.IsNullOrEmpty(haveId) ? "맨손" : haveId)}(추정 한 번 피해 {haveGross})으로도 감소 {needRed}인 벽이 줄지 않음";
        if (better.HasValue)
        {
            var b = better.Value;
            s += $"; 더 좋은 캐는 도구: 지금 만들 수 있는 가장 좋은 {b.Id}(만드는 곳 {b.PlaceWords}) {AICraftChain.MatsWords(b.Mats)}";
            if (betterGross <= needRed) s += $" — {b.Id}(으)로도 못 캠(추정 {betterGross} ≤ 감소 {needRed})";
        }
        else s += "; 지금 가진 것보다 좋은 캐는 도구를 만들 곳이 없음";
        if (!string.IsNullOrEmpty(fallbackChain)) s += $"; 아는 것 가운데 가장 좋은 {fallbackId}: {fallbackChain}";
        return s + BrokenWords(brokenId, repairWords);
    }

    static string BrokenWords(string brokenId, string repairWords)
    {
        if (string.IsNullOrEmpty(brokenId)) return "";
        return $"; 가방의 {brokenId}은(는) 망가짐(내구도 0)" + (string.IsNullOrEmpty(repairWords) ? "" : " — " + repairWords);
    }
}
