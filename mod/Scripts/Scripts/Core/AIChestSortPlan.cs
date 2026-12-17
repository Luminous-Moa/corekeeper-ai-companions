// 기지 공용 상자 분류 정리 K3 (2026-11-15, work/2026-11/2026-11-15-상자분류정리/design.md 3-1 · 3-2 · 3-6 · 7-2 K3): the plan side of the
// chest place / craft check — pure rules on PlanStep (Core/AIPlanRules.cs) and ChestPlaceDecision (Core/AIChestSort.cs). The game side
// (AIShare.ChestSort.cs, AIPlanner.ChestSort.cs) calls them only behind chestsort.on (AITestSwitches.ChestSortActive); off, nothing here
// runs and no step is ever marked.
//   Mark         3-6 1 (검수 B1 · B2): a received plan's first chest craft / place judged once; skipped → it and every later chest step
//                marked (PlanStep.ChestSkip); allowed → that step 1, the first later place 1 (after a craft), the other later chest steps marked
//   Gate         3-6 2: a plan step about to start — marked → passed over; an unmarked chest craft judged again (the later steps re-marked)
//   FirstSkip    3-6 Apply (재검수 새5): step 1 of a received plan marked — the goal that ran ends (FailSteps' order), step 1 is passed over
//                on the next tick by the start helper (StartCurrentStep → Gate), which ends the plan as done when nothing is left
//   OutOfWalk    3-6 (재검수 B'10): a marked step is not walked by P1 · P2 / C5 (its materials are not used)
//   ChestSkipRepeat 3-6 (검수 C7): skips at one base within 30 minutes → "(이 기지에서 30분 안 n번째)"
//   ChestPassLog 3-1 (HEAD 결정): CHEST-PASS once per base until its table is Live
using System;
using System.Collections.Generic;

public enum ChestStepKind { None, Craft, Place }

public static class AIChestSortPlan
{
    public const long RepeatMs = 30L * 60 * 1000;

    // the chest steps after index `from` (craft and place, in order)
    public static List<PlanStep> Later(IList<PlanStep> steps, int from, Func<PlanStep, ChestStepKind> kindOf)
    {
        var l = new List<PlanStep>();
        if (steps == null || kindOf == null) return l;
        for (int i = Math.Max(0, from + 1); i < steps.Count; i++) if (steps[i] != null && kindOf(steps[i]) != ChestStepKind.None) l.Add(steps[i]);
        return l;
    }
    public static List<PlanStep> PlacesOf(IList<PlanStep> chestSteps, Func<PlanStep, ChestStepKind> kindOf)
    {
        var l = new List<PlanStep>();
        if (chestSteps != null && kindOf != null) foreach (var s in chestSteps) if (s != null && kindOf(s) == ChestStepKind.Place) l.Add(s);
        return l;
    }

    // 3-6 1: judge(step, its kind, the later place steps) is asked once for the first chest step of the plan. Returns that decision, or
    // null when the plan has no chest step. A decision not Checked (not a chest in a base, the table not Live: 17a) changes nothing.
    public static ChestPlaceDecision Mark(IList<PlanStep> steps, Func<PlanStep, ChestStepKind> kindOf, Func<PlanStep, ChestStepKind, IList<PlanStep>, ChestPlaceDecision> judge)
    {
        if (steps == null || kindOf == null || judge == null) return null;
        int first = -1;
        for (int i = 0; i < steps.Count; i++) if (steps[i] != null && kindOf(steps[i]) != ChestStepKind.None) { first = i; break; }
        if (first < 0) return null;
        var st = steps[first]; var k = kindOf(st);
        var later = Later(steps, first, kindOf);
        var d = judge(st, k, PlacesOf(later, kindOf));
        Apply(st, k, later, kindOf, d);
        if (d != null && d.Checked && !d.Allow) MarkSkippedChestTakes(steps, kindOf);
        return d;
    }

    // Marks preceding take steps for chest items whose only subsequent use in the plan is a skipped place step.
    static void MarkSkippedChestTakes(IList<PlanStep> steps, Func<PlanStep, ChestStepKind> kindOf)
    {
        if (steps == null || steps.Count < 2) return;
        for (int i = steps.Count - 2; i >= 0; i--)
        {
            var take = steps[i];
            if (take == null || take.ChestSkip != null || !string.Equals(take.Do, "take", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrEmpty(take.Item)) continue;
            bool hasSkippedPlace = false, usedElsewhere = false;
            for (int j = i + 1; j < steps.Count; j++)
            {
                var next = steps[j];
                if (next == null) continue;
                if (next.ChestSkip != null)
                {
                    if (kindOf(next) == ChestStepKind.Place && string.Equals(next.Item, take.Item, StringComparison.OrdinalIgnoreCase))
                        hasSkippedPlace = true;
                    continue;
                }
                if (string.Equals(next.Item, take.Item, StringComparison.OrdinalIgnoreCase)) { usedElsewhere = true; break; }
            }
            if (hasSkippedPlace && !usedElsewhere) take.ChestSkip = ChestSkipNote.Silent;
        }
    }

    // the decision onto the judged step and the chest steps after it (검수 B2: every later chest place too — a second place would find no
    // chest in the bag at its start check and stop the plan)
    public static void Apply(PlanStep st, ChestStepKind k, IList<PlanStep> later, Func<PlanStep, ChestStepKind> kindOf, ChestPlaceDecision d)
    {
        if (st == null || d == null || !d.Checked) return;
        if (!d.Allow)
        {
            st.ChestSkip = d.Fact ?? ChestSkipNote.Silent;
            if (later != null) foreach (var l in later) if (l != null) l.ChestSkip = ChestSkipNote.Silent;
            return;
        }
        int one = Math.Max(1, d.Count);
        if (st.Count > one) st.Count = one;
        st.ChestSkip = null;
        bool placeLeft = k == ChestStepKind.Craft;   // the first later place puts down the one chest made
        if (later != null) foreach (var l in later)
            {
                if (l == null) continue;
                if (placeLeft && kindOf != null && kindOf(l) == ChestStepKind.Place) { placeLeft = false; l.ChestSkip = null; if (l.Count > one) l.Count = one; continue; }
                l.ChestSkip = ChestSkipNote.Silent;
            }
    }

    public enum GateDo { Run, Skip }
    // 3-6 2: st about to start (not a code step: the caller leaves those out). Marked → Skip. An unmarked chest craft is judged again by
    // judgeCraft (the base may have changed since the plan came) and its later chest steps re-marked; an unmarked chest place runs — the
    // place goal's own check (AIPlaces.ShareSkip → AIShare.ChestPlaceCheck) judges it. d: the decision asked here (null: none asked)
    public static GateDo Gate(PlanStep st, ChestStepKind k, IList<PlanStep> later, Func<PlanStep, ChestStepKind> kindOf, Func<ChestPlaceDecision> judgeCraft, out ChestPlaceDecision d)
    {
        d = null;
        if (st == null) return GateDo.Run;
        if (st.ChestSkip != null) return GateDo.Skip;
        if (k != ChestStepKind.Craft || judgeCraft == null) return GateDo.Run;
        d = judgeCraft();
        if (d == null || !d.Checked) return GateDo.Run;
        Apply(st, k, later, kindOf, d);
        return st.ChestSkip != null ? GateDo.Skip : GateDo.Run;
    }

    // after a passed-over step: the next step starts on the next tick, or (the last one) the plan ends as done — SoftSkip's two ends
    // (AIPlanShare.AfterSoft), without the tidy-failed note (an LLM step)
    public static AIPlanShare.SoftNext After(bool hasNext) => AIPlanShare.AfterSoft(hasNext);

    // 3-6: step 1 marked — not checked against the world when the plan comes (CheckReason), no P1 · P2 recheck: it never starts
    public static bool FirstPassed(IList<PlanStep> steps, bool active) => active && steps != null && steps.Count > 0 && steps[0]?.ChestSkip != null;
    // 재검수 B'10: a marked step is not walked (the virtual bag does not spend the wood of a chest craft passed over)
    public static bool OutOfWalk(PlanStep st, bool active) => active && st != null && st.ChestSkip != null;

    // Held Allow whose base placing mark was taken by another member becomes a skip.
    public static ChestPlaceDecision PlacingLost(ChestPlaceDecision d, string item, bool host)
    {
        var fact = new ChestSkipNote(
            ChestPlaceEventKind.PlacingLost,
            who: host ? ChestPlaceWho.Host : ChestPlaceWho.Llm,
            item: item ?? "");
        return new ChestPlaceDecision
        {
            Allow = false, Checked = true, Count = 0, Group = -1, Empty = 1, BaseId = d?.BaseId ?? "",
            Fact = fact,
            Why = AIChestSort.FormatPlace(fact),
            Log = $"CHEST-SKIP {item}: another member's placing at {d?.BaseId} (the held go lost its mark)",
        };
    }
    public static bool ShapeOne(ChestPlaceDecision held) => held != null && held.Checked && held.Allow;
    public static string OneOfShape(string item) => $"{item} 1개 놓음 — 상자는 한 목표에 1개만(모양의 나머지 칸은 놓지 않음)";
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

// 3-1 (HEAD 결정): the CHEST-PASS line once per base while its table is not Live; a check on a Live table arms it again
public sealed class ChestPassLog
{
    public static readonly ChestPassLog Shared = new ChestPassLog();
    readonly HashSet<string> _said = new HashSet<string>(StringComparer.Ordinal);
    public bool Pass(string baseId) => _said.Add(baseId ?? "");
    public void Live(string baseId) => _said.Remove(baseId ?? "");
    public void Clear() => _said.Clear();
}
