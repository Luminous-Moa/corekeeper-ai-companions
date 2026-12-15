// 기지 선택 실기 결함 1·2 (2026-11-26, 2026-11-26-기지선택-실기 live-result.md 9절 · diag-tidy.md): a goal that is not a plan's step
// (a host /ai goal) never reached D-K5b's "what was taken stays in the bag" (PlanTaken only counts plan steps), so the idle work's
// tidy (T3) and the tidy-only wait (⑥) put it all back at the default keep 0 right after the goal ended:
//   결함 1 — 'take GoldOre 3 where=base:main' done, the 3 put back into the same chest 0.1 s later;
//   결함 2 — 'store Wood 10' done, the other 20 Wood put in as well.
// 사용자 결정 (2026-11-26): what such a goal leaves in the bag is kept by T3 and ⑥ until the next goal or plan is set (안 A,
// "다음 목표·계획까지"). Kept: a take — the count it took; a store with a count (or a keep) — that item's bag count after it.
// Only a goal that ended well (completed by its observed condition or by the action model's choice); a blocked / cancelled /
// replaced goal and an upper-LLM step.stop keep nothing. A plan's own step is left to the plan's records (PlanTaken, T1Kept).
using System;
using System.Collections.Generic;

public sealed class AITidyGoalKept
{
    private readonly Dictionary<string, int> _kept = new Dictionary<string, int>(StringComparer.Ordinal);
    public Dictionary<string, int> Kept => _kept;

    // the goal ended well: its outcome is completed and no upper-LLM step.stop ended it (that one ends a step whatever is done)
    public static bool EndedWell(GoalEnd e) => e.Outcome == "completed" && e.Why != ExpRun.UpperStopWhy;

    // what one ended goal keeps of its item (0: nothing)
    public static int Count(GoalKind kind, int count, int keep, bool endedWell, bool planStep, int bagAfter)
    {
        if (!endedWell || planStep || bagAfter <= 0) return 0;
        if (kind == GoalKind.Take) return count > 0 ? Math.Min(count, bagAfter) : bagAfter;
        if (kind == GoalKind.Store) return count > 0 || keep >= 0 ? bagAfter : 0;   // a store of everything leaves nothing it meant to keep
        return 0;
    }

    // a goal ended (AIGoals.ClearGoal, before the goal is cleared): its kept count joins the record (the larger per item)
    public void Ended(GoalKind kind, string item, int count, int keep, bool endedWell, bool planStep, int bagAfter)
    {
        if (string.IsNullOrEmpty(item)) return;
        int n = Count(kind, count, keep, endedWell, planStep, bagAfter);
        if (n <= 0) return;
        _kept[item] = Math.Max(_kept.TryGetValue(item, out int was) ? was : 0, n);
    }

    // a new goal or plan was set: the record ends (사용자 결정 "다음 목표·계획까지")
    public void Release() => _kept.Clear();
}
