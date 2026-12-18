// AIGiveFacts — floor-left give records (FloorLeftLog), give time limits (AIGiveLimits), and plan production check (AIPlanQueue.Produces). Unity-free (core-tests).
using System;
using System.Collections.Generic;

// Records gives left on the floor unreceived per plan source, keeping the last Keep entries.
// Another plan (another source) giving the same item is not affected.
public sealed class FloorLeftLog
{
    public const int Keep = 16;
    sealed class Rec { public string Source, Item; }
    readonly List<Rec> _l = new List<Rec>();
    public int Count => _l.Count;
    public void Note(string source, string item, int bagAfter = -1, float at = -1f, bool stackable = false, int variation = 0, int amount = -1)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(item)) return;
        _l.Add(new Rec { Source = source, Item = item });
        while (_l.Count > Keep) _l.RemoveAt(0);
    }
    public bool Has(string source, string item) => !string.IsNullOrEmpty(source) && _l.Exists(x => x.Source == source && x.Item == item);
}

public static class AIGiveFacts
{
    public const float GiveMaxTrackTiles = 60f;
    public const float GiveTrackMaxSeconds = 45f;
}

// The give skill's time limits (design 2-5 규칙 3): no recipient within a tile 20 s after the skill started -> failed; no receipt 6 s
// after the drop -> failed, and what lies on the floor is told ("바닥에 둠").
public static class AIGiveLimits
{
    public const float ApproachSeconds = 20f;
    public const float ReceiptSeconds = 6f;

    // null while within the limits; "approach" / "receipt" when one is over. on: the limits hold for this give (the switch and a give step the ① rules run).
    public static string Over(bool on, bool sent, float sinceStart, float sinceSent)
    {
        if (!on) return null;
        if (!sent) return sinceStart > ApproachSeconds ? "approach" : null;
        return sinceSent > ReceiptSeconds ? "receipt" : null;
    }

    // the give skill's failure reason carries this when the item was left on the floor (실기 6 K9b: the idle work reads it)
    public const string FloorMark = "— 바닥에 둠";

    public static string FloorWords(string item, int count, string recipient)
        => $"바닥에 둠: {item} {count} ({recipient} 곁, 수령 확인 안 됨)";
}

public sealed partial class AIPlanQueue
{
    // 사용자 플레이 3 G: the plan took the item up itself in steps already done (gather / craft / take, smelt take) — a new one, or the
    // floor one picked up on purpose: the upper LLM's own give, not a floor thing that came back by itself
    public static bool Produces(IEnumerable<PlanStep> done, string item)
    {
        if (done == null || string.IsNullOrEmpty(item)) return false;
        foreach (var s in done)
            if (s != null && AILifeGoalForm.Text(s.Item) == item && (s.Do == "gather" || s.Do == "craft" || s.Do == "take" || s.Do == "smelt" && s.Mode == "take")) return true;
        return false;
    }

}
