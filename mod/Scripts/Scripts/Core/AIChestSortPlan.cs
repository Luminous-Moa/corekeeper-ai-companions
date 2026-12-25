// 기지 공용 상자 분류 정리 K3 (2026-11-15, work/2026-11/2026-11-15-상자분류정리/design.md 3-1 · 3-2 · 3-6 · 7-2 K3): the plan side of the
// chest place / craft check — pure rules on PlanStep (Core/AIPlanRules.cs) and ChestPlaceDecision (Core/AIChestSort.cs). The game side
// (AIShare.ChestSort.cs, AIPlanner.ChestSort.cs) calls them only behind chestsort.on (AITestSwitches.ChestSortActive); off, nothing here
// runs and no step is ever marked.
//   Gate         a plan step about to start, that step only: a chest craft is judged at the base of the place it leads to, when that is known
//                now (KnownPlace); a chest place is passed over without words when the chest craft before it was passed over and the bag
//                holds no such chest, else it runs (its goal's own check judges it)
//   PlacesNextAt whether the next chest step of a plan is a place at that base (the member's '놓는 중' goes on until then)
//   OutOfWalk    3-6 (재검수 B'10): a marked step is not walked by P1 · P2 / C5 (its materials are not used)
//   ChestSkipRepeat 3-6 (검수 C7): skips at one base within 30 minutes → "(이 기지에서 30분 안 n번째)"
using System;
using System.Collections.Generic;

public enum ChestStepKind { None, Craft, Place }

public static class AIChestSortPlan
{
    public const long RepeatMs = 30L * 60 * 1000;

    static bool SameItem(PlanStep a, PlanStep b) => string.Equals(a.Item, b.Item, StringComparison.OrdinalIgnoreCase);

    // the first place of the chest crafted at index i, when its base is known now: null with no such place, or when its where is told by where
    // the member stands (here, base) and a step before it moves the member
    public static PlanStep KnownPlace(IList<PlanStep> steps, int i, Func<PlanStep, ChestStepKind> kindOf)
    {
        bool moves = false;
        for (int j = i + 1; j < steps.Count; j++)
        {
            var s = steps[j];
            if (s == null) continue;
            if (kindOf(s) == ChestStepKind.Place && SameItem(s, steps[i]))
                return moves && (!AIPlaces.Parse(s.Where, out var at, out _) || at.Kind == "here" || at.Kind == "base") ? null : s;
            moves |= AIGoalKinds.TryWire(s.Do, out GoalKind kind) && MoveStepRules.It.Owns(kind);
        }
        return null;
    }

    // the last craft of that chest before index i was passed over
    static bool CraftPassed(IList<PlanStep> steps, int i, Func<PlanStep, ChestStepKind> kindOf)
    {
        for (int j = i - 1; j >= 0; j--)
            if (steps[j] != null && kindOf(steps[j]) == ChestStepKind.Craft && SameItem(steps[j], steps[i])) return steps[j].ChestSkip != null;
        return false;
    }

    public enum GateDo { Run, Skip }
    // the step at index i about to start. judgeCraft(the place it leads to) is asked for a craft. d: the decision asked here (null: none asked)
    public static GateDo Gate(IList<PlanStep> steps, int i, Func<PlanStep, ChestStepKind> kindOf, Func<int> inBag, Func<PlanStep, ChestPlaceDecision> judgeCraft, out ChestPlaceDecision d)
    {
        d = null;
        if (steps == null || i < 0 || i >= steps.Count || steps[i] == null) return GateDo.Run;
        var st = steps[i];
        if (st.ChestSkip != null) return GateDo.Skip;
        var k = kindOf(st);
        if (k == ChestStepKind.Place && CraftPassed(steps, i, kindOf) && inBag() <= 0) st.ChestSkip = ChestSkipNote.Silent;
        else if (k == ChestStepKind.Craft)
        {
            var place = KnownPlace(steps, i, kindOf);
            if (place != null) d = judgeCraft(place);
            if (d != null && d.Checked && !d.Allow) st.ChestSkip = d.Fact;
        }
        return st.ChestSkip != null ? GateDo.Skip : GateDo.Run;
    }

    // the next chest step of the plan, from index `from` on, is a place at that base
    public static bool PlacesNextAt(string baseId, IList<PlanStep> steps, int from, Func<PlanStep, ChestStepKind> kindOf, Func<PlanStep, string> baseOf)
    {
        for (int i = Math.Max(0, from); i < steps.Count; i++)
        {
            var k = steps[i] == null ? ChestStepKind.None : kindOf(steps[i]);
            if (k != ChestStepKind.None) return k == ChestStepKind.Place && baseOf(steps[i]) == baseId;
        }
        return false;
    }

    // after a passed-over step: the next step starts on the next tick, or (the last one) the plan ends as done — SoftSkip's two ends
    // (AIPlanShare.AfterSoft), without the tidy-failed note (an LLM step)
    public static AIPlanShare.SoftNext After(bool hasNext) => AIPlanShare.AfterSoft(hasNext);

    // 재검수 B'10: a marked step is not walked (the virtual bag does not spend the wood of a chest craft passed over)
    public static bool OutOfWalk(PlanStep st, bool active) => active && st != null && st.ChestSkip != null;

    // Held Allow whose base placing mark was taken by another member becomes a skip. placed of count: the goal's chests already down.
    public static ChestPlaceDecision PlacingLost(ChestPlaceDecision d, string item, bool host, int placed = 0, int count = 0)
    {
        var fact = new ChestSkipNote(
            ChestPlaceEventKind.PlacingLost,
            who: host ? ChestPlaceWho.Host : ChestPlaceWho.Llm,
            item: item ?? "", placed: placed, count: count);
        return new ChestPlaceDecision
        {
            Allow = false, Checked = true, BaseId = d?.BaseId ?? "",
            Fact = fact,
            Why = AIChestSort.FormatPlace(fact),
            Log = $"CHEST-SKIP {item}: another member's placing at {d?.BaseId} (the held go lost its mark)",
        };
    }
}

// 검수 C7: chest place / craft skips at one base (all members, the same process) within 30 minutes
public sealed class ChestSkipRepeat
{
    public static readonly ChestSkipRepeat Shared = new ChestSkipRepeat();
    readonly Dictionary<string, List<long>> _at = new Dictionary<string, List<long>>(StringComparer.Ordinal);
    public int Note(string baseId, long nowMs)
    {
        string k = baseId ?? "";
        if (!_at.TryGetValue(k, out var l)) _at[k] = l = new List<long>();
        l.RemoveAll(t => nowMs - t >= AIChestSortPlan.RepeatMs);
        l.Add(nowMs);
        return l.Count;
    }
    public void Clear() => _at.Clear();
}
