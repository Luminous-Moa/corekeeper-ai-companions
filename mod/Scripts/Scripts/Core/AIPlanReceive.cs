// AIPlanReceive — the branch decisions of a received set and of C5, as values (실행층 정비 ① 설계 5-1 · 5-3, 지킬 것 1 · 4 · 5 · 6 · 9;
// 검수 반영 7). Unity-free (core-tests P1R). AIPlanner (Apply, ReceiveFailed, C5Fill) only carries these out.
using System.Collections.Generic;

public static class AIPlanReceive
{
    // 지킬 것 1: step 1 is checked against the world again after P1 · P2 when it was only short (not cut) or P2 put a step first
    public static bool Recheck(bool firstShort, bool inserted) => firstShort || inserted;

    // 지킬 것 4: after that check — no error: start Plan.Current; any error (short or not): taken all the same, held at it
    public enum Branch { Start, Hold }
    public static Branch After(string recheckError) => recheckError == null ? Branch.Start : Branch.Hold;

    // 지킬 것 5 · 6: the fail branch in order — the goal that ran ends first (ClearGoal + CancelPendingChoices + AIBody.Stop, the
    // hold's stop path), then the 'cannot start' branch on Plan.Current without Advance, its report queued (_pendingTrigger)
    public enum FailStep { EndGoal, CancelChoices, StopBody, CannotStartNoAdvance, QueueReport }
    public static List<FailStep> FailSteps(bool goalRunning)
    {
        var l = new List<FailStep>();
        if (goalRunning) { l.Add(FailStep.EndGoal); l.Add(FailStep.CancelChoices); l.Add(FailStep.StopBody); }
        l.Add(FailStep.CannotStartNoAdvance); l.Add(FailStep.QueueReport);
        return l;
    }

    // 지킬 것 9 (C5, 5-3): of one more P1 · P2 from step st, the steps put in front of st — only when they fill st's own shortage
    // (filled false: nothing is put in, the step goes to P3)
    public static List<PlanStep> C5Inserts(PlanFillResult f, PlanStep st, out bool filled)
    {
        var all = new List<PlanStep>(); filled = false;
        if (f == null || st == null) return all;
        foreach (var x in f.Inserts) if (ReferenceEquals(x.before?.Origin, st)) all.AddRange(x.steps);
        bool stillShort = false;
        if (f.After != null) foreach (var d in f.After.Direct) if (d.Step >= 0 && d.Step < f.Steps.Count && ReferenceEquals(f.Steps[d.Step]?.Origin, st)) stillShort = true;
        filled = all.Count > 0 && !stillShort;
        return filled ? all : new List<PlanStep>();
    }
}
