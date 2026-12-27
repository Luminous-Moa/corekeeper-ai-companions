// AIPlanHold — a plan held at its blocked step until the upper LLM answers (AIStepResult: a result that Holds). The held plan is
// neither running (Active) nor a stopped record (Stopped*): the idle work runs, PlanOrphaned and StartNextStep see no plan, and
// what the plan keeps (bag tidy names, the T3 keep, gear use, store routes, order numbers, station rows, smelt shares) is read
// through Keeps* — the running plan or the held one. Unity-free (Tools/core-tests).
//  - keep (again): the held step starts again on the next tick as it first did (RestartStep); from the RepeatWaitFrom-th block
//    of its line it stays held (the idle work goes on) until RepeatWaitSeconds after that block (KeepWaits, HeldResumeDue). keep or ask with step.stop
//    (accept): the next step on the next tick; the held step was the last — the plan closes, no call. step.count: refused.
//    set: replaced. hold, host /ai goal: let go (a stopped record shown once). /ai stop, reset: cleared.
//  - An answer to a report sent before the plan was held does not count as an answer to it (Seen).
using System.Collections.Generic;
using System.Text;

public enum HeldAnswerOutcome { NotHandled, Rejected, Resumed, AcceptedNext, AcceptedClosed }

public sealed class PlanHeld
{
    public string Source; public List<PlanStep> Steps; public int Index;   // the queue when it was held and the held step
    public StepResult Result; public float At;
    public int FirstReport;       // the first report that carried the held plan (0: none yet)
    public long Done;             // work already done on the held step before ClearGoal (for plan.short)
    public float ResumeAt = -1f;  // a keep that waits: the held step starts again at this time (-1: none)
}

public sealed partial class AIPlanQueue
{
    public PlanHeld Held { get; private set; }
    public bool IsHeld => Held != null;
    public PlanStep HeldStep => Held == null || Held.Index < 0 || Held.Index >= Held.Steps.Count ? null : Held.Steps[Held.Index];
    // the step the next StartNextStep starts again without moving on (keep on a held step): only while it is still Current
    public PlanStep RestartStep { get; private set; }
    public int RestartDone { get; private set; }
    public void ClearRestart() { RestartStep = null; RestartDone = 0; }

    // what the plan keeps, read by the places that keep it: the running plan, else the held one
    public bool Keeps => Active || IsHeld;
    public string KeepsSource => Active ? Source : Held?.Source;
    public List<PlanStep> KeepsSteps() => Active ? Steps() : Held != null ? new List<PlanStep>(Held.Steps) : new List<PlanStep>();
    // added one by one: List.AddRange may make an array of its own
    public void KeepsSteps(List<PlanStep> into)
    {
        var from = Active ? _steps : Held?.Steps;
        if (from != null) for (int i = 0; i < from.Count; i++) into.Add(from[i]);
    }
    public int KeepsIndexOf(PlanStep s) => Active ? _steps.IndexOf(s) : Held?.Steps.IndexOf(s) ?? -1;
    public int KeepsIndex => Active ? Index : Held?.Index ?? -1;
    // the walk record fits the plan it keeps (its claims are derived from it: AIShare's publish)
    public bool WalkFits(ShareWalk w) => Keeps && w != null && w.Fits(KeepsSource, KeepsSteps(), KeepsIndex);
    // the places of the steps the plan still goes to (the board's Wheres: another member's idle sort leaves them): after the running
    // step (its goal holds its own place), from the held step on (no goal holds it while the plan is held)
    public List<string> KeepsWheresAhead()
    {
        var r = new List<string>(); var steps = KeepsSteps();
        for (int i = Active ? Index + 1 : Held != null ? Held.Index : steps.Count; i < steps.Count; i++)
            if (!string.IsNullOrEmpty(steps[i]?.Where)) r.Add(steps[i].Where);
        return r;
    }

    // The running plan is held at the step running now (a step done first goes back, as Stop does).
    // The steps code put in stay marked.
    public void Hold(StepResult r, float now)
    {
        if (!Active) return;
        InterleaveStop();
        Held = new PlanHeld { Source = Source, Steps = new List<PlanStep>(_steps), Index = Index, Result = r, At = now, Done = r != null && r.Done > 0 ? r.Done : 0 };
        _steps.Clear(); Source = null; Index = -1; Paused = null; RestartStep = null; RestartDone = 0;
    }

    // keep: the plan runs again with the held step as Current, marked to start again on the next StartNextStep
    public void ResumeHeld()
    {
        if (Held == null) return;
        int done = (int)System.Math.Max(0L, System.Math.Min(int.MaxValue, Held.Done));
        Restore();
        RestartStep = Current;
        RestartDone = done;
        if (done > 0 && Current != null && Current.Do == "use")
            Current.UseDone = System.Math.Max(Current.UseDone, done);
    }

    // keep on the held step: true — it waits, still held, until Held.ResumeAt (AIPlanHoldRules.ResumeAt); false — it starts
    // again now (ResumeHeld)
    public bool KeepWaits(float now)
    {
        if (Held == null) return false;
        float at = AIPlanHoldRules.ResumeAt(Held.Result?.Nth ?? 0, Held.At, now);
        if (at <= now) return false;
        Held.ResumeAt = at;
        return true;
    }
    // a waiting keep whose time has come
    public bool HeldResumeDue(float now) => Held != null && Held.ResumeAt >= 0f && now >= Held.ResumeAt;

    // keep / ask with step.stop: the plan runs again from the held step (the next StartNextStep moves on). False: the held step was
    // the last — the plan is cleared now
    public bool AcceptHeld()
    {
        if (Held == null) return false;
        Restore();
        if (HasNext) return true;
        Clear();
        return false;
    }

    // hold, the host's /ai goal: the held plan becomes the stopped record (shown once, forgotten after the next answer)
    public void ReleaseHeld(string why)
    {
        if (Held == null) return;
        StoppedAt = HeldStep; StoppedRest = HeldRest(); StoppedWhy = why; StoppedSource = Held.Source; StoppedDone = HeldDone();
        Held = null; RestartStep = null; RestartDone = 0;
    }

    public List<PlanStep> HeldRest()
    {
        var r = new List<PlanStep>();
        if (Held != null) for (int i = Held.Index + 1; i < Held.Steps.Count; i++) r.Add(Held.Steps[i]);
        return r;
    }

    public List<PlanStep> HeldDone()
    {
        var r = new List<PlanStep>();
        if (Held != null) for (int i = 0; i < Held.Index && i < Held.Steps.Count; i++) r.Add(Held.Steps[i]);
        return r;
    }

    private void Restore()
    {
        _steps.Clear(); _steps.AddRange(Held.Steps);
        Source = Held.Source; Index = Held.Index; Paused = null;
        Held = null;
    }

    public static AIPlanQueue CloneOf(AIPlanQueue src, ReportFailRefSnapshot failRefs = null)
    {
        if (src == null) return null;
        var map = new Dictionary<PlanStep, PlanStep>();
        PlanStep Map(PlanStep st)
        {
            if (st == null) return null;
            if (!map.TryGetValue(st, out var c)) { map[st] = c = PlanStep.CopyOf(st); AISlotPins.Draw(c); }
            return c;
        }
        List<PlanStep> MapList(List<PlanStep> list)
        {
            if (list == null) return null;
            var dst = new List<PlanStep>(list.Count);
            for (int i = 0; i < list.Count; i++) dst.Add(Map(list[i]));
            return dst;
        }
        var copy = new AIPlanQueue();
        copy.Source = src.Source;
        copy.Index = src.Index;
        copy.StoppedWhy = src.StoppedWhy;
        copy.StoppedAt = Map(src.StoppedAt);
        copy.StoppedRest = MapList(src.StoppedRest);
        copy.StoppedSource = src.StoppedSource;
        copy.StoppedDone = MapList(src.StoppedDone);
        copy.Paused = src.Paused;
        copy._stopAnswer = src._stopAnswer;
        if (src.Held != null)
        {
            var held = new PlanHeld();
            held.Source = src.Held.Source;
            held.Steps = MapList(src.Held.Steps);
            held.Index = src.Held.Index;
            held.Result = failRefs != null ? StepResult.ResolveForReport(src.Held.Result, failRefs) : StepResult.CopyOf(src.Held.Result);
            held.At = src.Held.At;
            held.FirstReport = src.Held.FirstReport;
            held.Done = src.Held.Done;
            held.ResumeAt = src.Held.ResumeAt;
            copy.Held = held;
        }
        copy.RestartStep = Map(src.RestartStep);
        for (int i = 0; i < src._steps.Count; i++) copy._steps.Add(Map(src._steps[i]));
        foreach (var st in src.ByCode)
            if (st != null) copy.ByCode.Add(Map(st));
        foreach (var kv in src.CodeKind)
            if (kv.Key != null) copy.CodeKind[Map(kv.Key)] = kv.Value;
        if (src.Interleave != null)
        {
            var inter = new PlanInterleave();
            inter.Step = Map(src.Interleave.Step);
            inter.Take = Map(src.Interleave.Take);
            inter.Anchor = Map(src.Interleave.Anchor);
            inter.TakeKey = src.Interleave.TakeKey;
            inter.AskKey = src.Interleave.AskKey;
            inter.TakeStation = src.Interleave.TakeStation;
            inter.TakeOutput = src.Interleave.TakeOutput;
            inter.At = src.Interleave.At;
            inter.LeftAtStart = src.Interleave.LeftAtStart;
            inter.End = src.Interleave.End;
            inter.Why = src.Interleave.Why;
            inter.StartedAt = src.Interleave.StartedAt;
            inter.CountWas = src.Interleave.CountWas;
            copy.Interleave = inter;
        }
        return copy;
    }

    // The report's "plan" while held: {"stopped":{"at","why":"붙잡힘 — …","left"}} (plus "short" when materials are short)
    private string HeldReportJson(System.Func<string, string> esc, string why, string planShort = null)
    {
        var sb = new StringBuilder("{\"stopped\":{");
        string heldWhyText = why ?? (Held?.Result == null
            ? "붙잡힘"
            : AIStepResult.HeldHead + AIStepResult.Head(Held.Result)
              + (Held.Result.Path != StepPath.Unconfirmed && Held.Result.Nth >= 2 ? $" · 같은 단계 {Held.Result.Nth}번째 막힘" : ""));
        sb.Append($"\"at\":\"{esc(HeldStep?.Text ?? "")}\",\"why\":\"{esc(heldWhyText)}\",\"left\":[");
        var rest = HeldRest();
        for (int i = 0; i < rest.Count; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(esc(rest[i].Text + AIPlanCode.ReportMark(KindOf(rest[i])))).Append('"'); }
        sb.Append("]}");
        if (!string.IsNullOrEmpty(planShort)) sb.Append($",\"short\":\"{esc(planShort)}\"");
        sb.Append('}');
        return sb.ToString();
    }
}

public static class AIPlanHoldRules
{
    public enum HeldAct { Stay, Resume, Accept, RejectCount }

    // The answer to a held plan. seen false (the answer is to a report sent before the plan was held): Stay. keep: no step — again
    // (Resume), step.stop — accept, step.count — refused. ask: no step — Stay, step.stop — accept, step.count — refused.
    public static HeldAct OnAnswer(string decision, bool hasStep, bool stop, bool seen)
    {
        if (!seen) return HeldAct.Stay;
        if (decision != "keep" && decision != "ask") return HeldAct.Stay;
        if (hasStep && stop) return HeldAct.Accept;
        if (hasStep) return HeldAct.RejectCount;
        return decision == "keep" ? HeldAct.Resume : HeldAct.Stay;
    }

    // keep on a step held again and again: from its line's RepeatWaitFrom-th block (the n of 'n번째 막힘') it starts again
    // RepeatWaitSeconds after that block (heldAt), else now
    public const int RepeatWaitFrom = 3;
    public const float RepeatWaitSeconds = 30f;
    public static float ResumeAt(int nth, float heldAt, float now)
    {
        if (nth < RepeatWaitFrom) return now;
        float at = heldAt + RepeatWaitSeconds;
        return at > now ? at : now;
    }

    // the held plan's why while a keep waits: when it starts again (left: seconds to Held.ResumeAt)
    public static string WaitWords(float left)
        => $"keep 받음 — 같은 단계 {RepeatWaitFrom}번째 이상 막힘이라 마지막 막힘 {(int)RepeatWaitSeconds}초 뒤(약 {(int)System.Math.Ceiling(left > 0f ? left : 0f)}초 뒤) 다시 시작, 그동안 대기 일";

    // a set whose first step is the held step's text goes on with the held step's line (its n-th block counts on)
    public static bool SameLine(PlanStep held, PlanStep first) => held != null && first != null && held.Text == first.Text;

    // a step of that text that ended done or went on ends the line (the next block of the same text counts from 1)
    public static bool LineEnds(string lineText, string stepText, bool ended) => ended && !string.IsNullOrEmpty(lineText) && lineText == stepText;

    public static bool Seen(int reportId, int firstReport) => firstReport > 0 && reportId >= firstReport;

    public const string CountRefused = "붙잡힌 단계에는 step.count를 쓰지 않음 — 수를 바꿔 다시 하려면 그 단계로 시작하는 set";
    public static string OtherGoalRefused(string goalText) => $"붙잡힌 단계를 다시·받아들이지 않음: 다른 목표 '{goalText}'가 도는 중";
}
