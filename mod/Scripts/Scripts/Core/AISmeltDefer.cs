// AISmeltDefer — 제련 겹침 안전망 A (2026-11-15 제련겹침계획 design.md 4-3; smeltdefer.on) and the smelt batch key (2-5, M4 · N2).
// Unity-free (core-tests SD).
//  - SmeltBatchBook: one member's smelt batches (station + result + batch number), kept in that member's planner State — a new
//    plan or K1's reset do not touch it, only the planner's Reset (M7c). A batch opens when my plan first names that station and
//    result; it closes when my put record there ends (LoadOver), or when my plan has not named it for 300 s — never so while it
//    was deferred or my put record is still there (N2). After a deferred batch a new confirmed put of mine opens the next one.
//  - DeferRule: the take K1 found nothing to put before is deferred, not stood beside, when no later step uses the result
//    (PlanRest — the steps done first already used it, M1 — none, or stores of it only), 60 s or more are left (a take with a
//    count no more than my put: until my count is out, L5) and this batch was not deferred yet. Whatever the host's
//    instructions (사용자 결정 H1: brief.md:99 lets the upper side put an instruction off; the host takes the result from the base).
using System;
using System.Collections.Generic;

public sealed class SmeltBatch
{
    public string Station = "", Output = "";
    public int No;                           // 1, 2, … per station and result
    public double OpenedAt, LastPlanAt;      // unix seconds
    public bool HadLoad; public long LoadPutUnix;   // my put record there was seen, its last put
    // 안전망 A
    public bool Deferred; public double DeferredAt; public long DeferPutUnix;
    public bool Listed;                      // the smelt_deferred line still goes in the reports (N4)
    public float DeferLeft;                  // seconds left when it was deferred
    public int TakeNeed;                     // the deferred take's count left (0: none)
    public string LastWhy;                   // the last 'not deferred' reason logged (once per reason, the words before its brackets)
    // 겹침 호출 (2-5 한도, M4): the calls made for this batch at my plan / at another member's plan, the wait last told (-1: never),
    // the wait last counted (the call-again head says how it grew)
    public int OwnCalls, OthersCalls;
    public float ToldW = -1f, LastW = -1f;
    public bool Counted;                     // counted once already (the log's first line is out)
    public PlanStep TakeStep;                // the take step deferred (the plan still holds it until it moves on: not 'set again')
    public bool OffByPlan;                   // the smelt_deferred line stopped because the plan took it again (검수 하8: back when that take leaves the plan)
}

public sealed class SmeltBatchBook
{
    readonly Dictionary<string, SmeltBatch> _open = new Dictionary<string, SmeltBatch>(StringComparer.Ordinal);
    readonly Dictionary<string, int> _last = new Dictionary<string, int>(StringComparer.Ordinal);
    static string Pair(string station, string output) => (station ?? "") + "|" + (output ?? "");

    public IEnumerable<SmeltBatch> Open => _open.Values;
    public SmeltBatch Get(string station, string output) => _open.TryGetValue(Pair(station, output), out var b) ? b : null;
    // my plan names this station and result now: its open batch (a new one when none is open)
    public SmeltBatch Touch(string station, string output, double now)
    {
        if (string.IsNullOrEmpty(station) || string.IsNullOrEmpty(output)) return null;
        var b = Get(station, output) ?? OpenNew(station, output, now);
        b.LastPlanAt = now;
        return b;
    }
    SmeltBatch OpenNew(string station, string output, double now)
    {
        string k = Pair(station, output);
        int no = (_last.TryGetValue(k, out int n) ? n : 0) + 1; _last[k] = no;
        var b = new SmeltBatch { Station = station, Output = output, No = no, OpenedAt = now, LastPlanAt = now };
        _open[k] = b;
        return b;
    }
    public static string Key(string member, SmeltBatch b) => b == null ? "" : $"{member}|{b.Station}|{b.Output}#{b.No}";

    // Every 2 s. load(station, output): my put record of that result there (has) and its last put; inPlan: my plan names it now;
    // stationEmpty: nothing of that result is out or coming at the station (검수 하1: a batch deferred with no put record of mine closes
    // then — it never has a record to end, and the 300 s rule is not for a deferred batch). Returns what closed or opened (for the log).
    public List<string> Tick(double now, Func<string, string, (bool has, long putUnix)> load, Func<string, string, bool> inPlan, Func<string, string, bool> stationEmpty = null)
    {
        var said = new List<string>();
        foreach (var b in new List<SmeltBatch>(_open.Values))
        {
            if (inPlan != null && inPlan(b.Station, b.Output)) b.LastPlanAt = now;
            var (has, put) = load != null ? load(b.Station, b.Output) : (false, 0L);
            if (has)
            {
                if (b.Deferred && put > b.DeferPutUnix)
                {
                    // N2: a new confirmed put after the deferred batch is a new batch (its wait may be deferred again)
                    _open.Remove(Pair(b.Station, b.Output));
                    var nb = OpenNew(b.Station, b.Output, now); nb.HadLoad = true; nb.LoadPutUnix = put; nb.LastPlanAt = b.LastPlanAt;
                    said.Add($"{b.Station} {b.Output} #{b.No} → #{nb.No} (미룬 뒤 새 넣기)");
                    continue;
                }
                b.HadLoad = true; b.LoadPutUnix = put;
                continue;
            }
            if (b.HadLoad) { _open.Remove(Pair(b.Station, b.Output)); said.Add($"{b.Station} {b.Output} #{b.No} 닫힘(넣은 기록 끝)"); continue; }
            if (b.Deferred && stationEmpty != null && stationEmpty(b.Station, b.Output)) { _open.Remove(Pair(b.Station, b.Output)); said.Add($"{b.Station} {b.Output} #{b.No} 닫힘(넣은 기록 없이 미룸, 시설에 그 결과물이 남지 않음)"); continue; }
            if (!b.Deferred && now - b.LastPlanAt >= SmeltOverlapParams.BatchIdleSec) { _open.Remove(Pair(b.Station, b.Output)); said.Add($"{b.Station} {b.Output} #{b.No} 닫힘(계획에 300초 없음)"); }
        }
        return said;
    }

    public void Defer(SmeltBatch b, double now, long putUnix, float left, int takeNeed)
    {
        if (b == null) return;
        b.Deferred = true; b.DeferredAt = now; b.DeferPutUnix = putUnix; b.Listed = true; b.DeferLeft = left; b.TakeNeed = Math.Max(0, takeNeed);
    }
    public void Clear() { _open.Clear(); _last.Clear(); }
}

public enum SmeltDeferWhyKind
{
    NoUsers = 1,
    OnlyStores = 2
}

public static class DeferRule
{
    public const string QuestionId = "K1-defer";   // the yes/no record's q of the code's defer decision (NoteCode)

    // The later steps (PlanRest) that use output: none, or stores of output only → true; userSteps: those steps' words; userAt: their
    // indexes in rest
    public static bool OnlyStoresList(string output, IList<(string Do, string Item, string Mode, string Text, int Slot)> rest, Func<string, IList<string>> materials, out List<string> userSteps)
        => OnlyStoresList(output, rest, materials, out userSteps, out _);
    public static bool OnlyStoresList(string output, IList<(string Do, string Item, string Mode, string Text, int Slot)> rest, Func<string, IList<string>> materials, out List<string> userSteps, out List<int> userAt)
    {
        userSteps = new List<string>(); userAt = new List<int>();
        bool other = false;
        if (rest != null)
            for (int i = 0; i < rest.Count; i++)
            {
                var s = rest[i];
                string u = AISmeltRules.UsedBy(output, new[] { s }, materials);
                if (u == null) continue;
                userSteps.Add(u); userAt.Add(i);
                string stItem = AILifeGoalForm.Text(s.Item);
                if (!(s.Do == "store" && (stItem == output || (stItem == null && s.Slot < 0)))) other = true;
            }
        return !other;
    }

    // The later steps (PlanRest) that use output: none, or stores of output only → true; users: those steps' words
    public static bool OnlyStores(string output, IList<(string Do, string Item, string Mode, string Text, int Slot)> rest, Func<string, IList<string>> materials, out string users)
    {
        bool ok = OnlyStoresList(output, rest, materials, out List<string> used);
        users = string.Join(" → ", used);
        return ok;
    }

    public static string OkWhyText(SmeltDeferWhyKind whyKind, IReadOnlyList<string> userSteps)
        => whyKind == SmeltDeferWhyKind.OnlyStores && userSteps != null && userSteps.Count > 0
            ? $"뒤 단계는 '{string.Join(" → ", userSteps)}'뿐이라 결과물을 쓰지 않음"
            : "뒤 단계가 결과물을 쓰지 않음";

    // 4-3 조건: wait — K1's screen said wait; candidate — K1 had a step to put before; left — the seconds left (L5); deferredBefore —
    // this batch was deferred already (M7c). why: the reason either way
    public static bool Ok(bool wait, bool candidate, float left, bool onlyStores, string users, bool deferredBefore, out string why)
    {
        if (!wait) { why = "K1이 뒤 단계를 먼저 함"; return false; }
        if (candidate) { why = "K1이 끼울 단계가 있음"; return false; }
        if (left < SmeltOverlapParams.DeferMinLeft) { why = $"남은 시간이 {SmeltOverlap.Sec(SmeltOverlapParams.DeferMinLeft)}초 아래(약 {SmeltOverlap.Sec(left)}초)"; return false; }
        if (!onlyStores) { why = $"뒤 단계가 결과물을 씀('{users}')"; return false; }
        if (deferredBefore) { why = "이 제련 묶음은 이미 한 번 미룸"; return false; }
        why = string.IsNullOrEmpty(users)
            ? OkWhyText(SmeltDeferWhyKind.NoUsers, null)
            : OkWhyText(SmeltDeferWhyKind.OnlyStores, new[] { users });
        return true;
    }

    // 4-3 동작 5: the event, once (N3: the seconds stood beside if it went back now; whether to set the take again is the upper side's)
    public static string EventText(string station, string output, float left, string why, string steps, SmeltWaitEst back, string ahead)
        => $"{station} {output} 꺼내기를 미룸(약 {SmeltOverlap.Sec(left)}초 남음, {why}). 미룬 단계: {steps}. "
           + (back.Known ? $"지금 다시 꺼내러 가면 곁에서 약 {SmeltOverlap.Sec(back.W)}초 섬{(string.IsNullOrEmpty(ahead) ? "" : $"({ahead})")}. " : "")
           + "다 구워지면 smelt_ready로 알림. 바로 꺼내려면 set에 smelt take를 다시 넣음";

    // 4-3 ⑤ (M7d, N3 · N4): the report's smelt_deferred line of one deferred batch while it is listed; seenAgoSec ≥ 0: how long ago the
    // station was last seen when nothing says whether it is empty
    public static string Line(string station, string output, int mine, SmeltWaitEst back, double seenAgoSec)
        => $"{station} {output} 꺼내기 미룸 — 내 몫 약 {Math.Max(0, mine)}개"
           + (back.Known ? $", 지금 돌아가면 약 {SmeltOverlap.Sec(back.W)}초 섬" : "")
           + (seenAgoSec >= 0 ? $", 시설을 마지막으로 본 지 {(int)(seenAgoSec / 60)}분" : "");

    // N4: the board's row of the station says nothing of the result is left there (no output, nothing coming, none of its material in)
    public static bool BoardEmpty(BoardStation s, string output, string input)
        => s != null && s.StateKnown && !(s.OutputItem == output && (s.OutputN > 0 || s.Coming > 0)) && !(!string.IsNullOrEmpty(input) && s.InputItem == input && s.InputN > 0);
}
