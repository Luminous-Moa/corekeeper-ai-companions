// AIPlanInterleave — K1 '제련 기다리는 동안 뒤 단계 먼저 하기', the plan part (제작 Celeris 설계 design.md 3-4 ~ 3-7; 구현 B).
// Unity-free (core-tests K1B). The upper LLM's plan is kept as it gave it: a later step X that can be done without the take's
// result is moved right before the take (the take is the step after it), done first, and the plan goes on to the take — X was
// moved, so it is never done twice. X blocked or running too long → X goes back to its place (after the step it stood after) and
// the take is the step now again; no hold, no report. A set answer forgets it; a stop (hold, /ai stop, /ai goal)
// first puts X back, so the stopped plan reads in the upper LLM's order.
//
//   AIPlanQueue (partial)  MoveToCurrent / MoveBack / the end on Advance / EarlyDone (UnusedAfterStep's later steps) / PutBack
//   K1Order                the order check: the plan walked (P1) with X first must lack nothing more than as given
//   K1State · K1Flow       one member's K1 at one take: the round, the questions asked, the code's decisions noted once,
//                          the open wait — and what one 2-second tick does with the screen and Celeris's answer
using System;
using System.Collections.Generic;

public sealed class PlanInterleave
{
    public PlanStep Step, Take, Anchor;   // the step done first, the take it went before, the step it stood after
    public string TakeKey = "", AskKey = "";
    public string TakeStation, TakeOutput;   // 검수 B2: the station and result the take works (AISmelt.TakeWaitNow) — the take step may name no where
    public float At, LeftAtStart;         // when it was moved, the processing seconds left then
    public string End;                    // null while it runs; done | blocked | budget | set | stop | cut
    public string Why = "";
    public float StartedAt = -1f;         // 검수 G5: when X itself started (a deposit / tidy the 공용 side put before it does not count)
    public int CountWas = -1;             // 검수 G4: a count_is=more step put back with what it still had to do: its count before

    // 검수 G5: the budget runs from X's own start — xRunning: X is the step now; the first tick that sees it running starts the clock
    public bool Budget(bool xRunning, float now)
    {
        if (!xRunning) return false;
        if (StartedAt < 0f) { StartedAt = now; return false; }
        return K1Rule.TooLong(StartedAt, LeftAtStart, now);
    }
}

public sealed partial class AIPlanQueue
{
    public const string FirstMark = " (먼저 함: 제련 기다리는 동안, 다음은 꺼내기)";   // the report's mark (3-6)
    public PlanInterleave Interleave { get; private set; }          // running (X not passed yet), or null
    PlanInterleave _ended;                                           // the last one that ended, for the planner's note (TakeEnded)
    // by the take step (the object of the plan): the steps done first before it, those put back, how many were moved
    readonly Dictionary<PlanStep, List<PlanStep>> _earlyDone = new Dictionary<PlanStep, List<PlanStep>>();
    readonly Dictionary<PlanStep, HashSet<PlanStep>> _putBack = new Dictionary<PlanStep, HashSet<PlanStep>>();
    readonly Dictionary<PlanStep, int> _interleaves = new Dictionary<PlanStep, int>();

    // 검수 B2: the station of the take a step is done first for (no smelt_ready for it meanwhile), or null
    public string FirstTakeStation => Interleave?.TakeStation;
    public bool IsFirst(PlanStep st) => st != null && Interleave != null && ReferenceEquals(st, Interleave.Step);
    public string FirstMarkOf(PlanStep st) => IsFirst(st) ? FirstMark : "";

    // X (a step after the running take) goes to the running step's place; the take is the next step. Only the answer's own steps
    // (never a code step), not while the plan waits after a step (Paused), one at a time.
    public bool MoveToCurrent(PlanStep x, string takeKey, string askKey, float now, float left, string takeStation = null, string takeOutput = null)
    {
        if (!Active || Paused != null || Interleave != null || x == null || ByCode.Contains(x)) return false;
        var take = Current; if (take == null || ReferenceEquals(take, x)) return false;
        int i = _steps.IndexOf(x); if (i <= Index) return false;
        var anchor = _steps[i - 1];
        _steps.RemoveAt(i); _steps.Insert(Index, x);
        Interleave = new PlanInterleave { Step = x, Take = take, Anchor = anchor, TakeKey = takeKey ?? "", AskKey = askKey ?? "", At = now, LeftAtStart = left,
            TakeStation = string.IsNullOrEmpty(takeStation) ? take.Where : takeStation, TakeOutput = string.IsNullOrEmpty(takeOutput) ? take.Item : takeOutput };
        _interleaves[take] = Interleaves(take) + 1;
        return true;
    }

    // X back to its place: right after the step it stood after (that step gone: right after the take). The index stays — the take
    // (or a code step before it) is the step now. Returns X, or null when nothing ran.
    // newCount > 0 (검수 G4): a count_is=more X that did part of its count goes back with what is left (its own turn does not count anew)
    public PlanStep MoveBack(string end, string why = "", int newCount = -1)
    {
        var it = Interleave; if (it == null) return null;
        Interleave = null; it.End = end; it.Why = why ?? ""; _ended = it;
        int i = _steps.IndexOf(it.Step);
        if (i < 0 || i < Index) return null;
        _steps.RemoveAt(i);
        int a = it.Anchor == null ? -1 : _steps.IndexOf(it.Anchor);
        if (a < Index) { int t = _steps.IndexOf(it.Take); a = t >= Index ? t : Index; }
        _steps.Insert(Math.Min(a + 1, _steps.Count), it.Step);
        if (newCount > 0 && newCount != it.Step.Count) { it.CountWas = it.Step.Count; it.Step.Count = newCount; }
        if (!_putBack.TryGetValue(it.Take, out var pb)) _putBack[it.Take] = pb = new HashSet<PlanStep>();
        pb.Add(it.Step);
        return it.Step;
    }

    // Advance: X ended well — the take is next; X counts among the take's steps done first
    void InterleaveAdvance() => FirstDone();
    // 검수 R1: X ended well — marked at once (OnGoalEnded), not only at Advance: a stop or the budget before the next step starts
    // then never puts a finished X back (it would run twice)
    public void FirstDone()
    {
        var it = Interleave;
        if (it == null || !ReferenceEquals(Current, it.Step)) return;
        Interleave = null; it.End = "done"; _ended = it;
        if (!_earlyDone.TryGetValue(it.Take, out var l)) _earlyDone[it.Take] = l = new List<PlanStep>();
        l.Add(it.Step);
    }

    // Set (a new plan) / Clear: forgotten (the running one ends as end); Stop: put back first
    void InterleaveReset(string end)
    {
        if (Interleave != null) { Interleave.End = end; _ended = Interleave; Interleave = null; }
        _earlyDone.Clear(); _putBack.Clear(); _interleaves.Clear();
    }
    void InterleaveStop()
    {
        if (Interleave != null) MoveBack("stop", "계획이 멈춤");
        _earlyDone.Clear(); _putBack.Clear(); _interleaves.Clear();
    }

    // the one that ended since the last call (the planner notes it once), or null
    public PlanInterleave TakeEnded() { var e = _ended; _ended = null; return e; }

    // the steps done first before this take step: the smelt's 'unused result' check (3-7 N7) counts them with the steps after
    // the take — a result only X used is not 'unused'
    public List<PlanStep> EarlyDone(PlanStep take) => take != null && _earlyDone.TryGetValue(take, out var l) ? new List<PlanStep>(l) : new List<PlanStep>();
    public bool WasPutBack(PlanStep take, PlanStep st) => take != null && _putBack.TryGetValue(take, out var s) && s.Contains(st);
    public int Interleaves(PlanStep take) => take != null && _interleaves.TryGetValue(take, out int n) ? n : 0;

    // 제련 겹침 안전망 A (design 4-3 동작 1): the take running now is deferred — the store steps of its result after it come out of the
    // plan with it (in order, returned); the take stays the step now (it ends as '끝남(미룸)' and the plan goes on as after a done step)
    public List<PlanStep> Defer(PlanStep take, string output)
    {
        var res = new List<PlanStep>();
        if (!Active || take == null || !ReferenceEquals(Current, take) || string.IsNullOrEmpty(output)) return res;
        for (int i = _steps.Count - 1; i > Index; i--)
        {
            var s = _steps[i];
            if (s == null || s.Do != "store" || AILifeGoalForm.Text(s.Item) != output) continue;
            res.Insert(0, s); _steps.RemoveAt(i); ByCode.Remove(s); CodeKind.Remove(s);
        }
        return res;
    }
}

// 3-3 순서 바꿈 검사: the plan from the take walked (P1) as given and with X first — X is no candidate when, walked with X first,
// any step lacks more of an item (direct or chained) than as given: X would use up what a step before it needs (a step that was
// short anyway is not counted against X; X itself short means it cannot be done now)
public static class K1Order
{
    public static bool Ok(IList<PlanStep> fromTake, PlanStep x, PlanWorld w, out string why)
    {
        why = "";
        if (fromTake == null || x == null || w == null || !Contains(fromTake, x)) { why = "계획에 없음"; return false; }
        var moved = new List<PlanStep> { x };
        foreach (var s in fromTake) if (!ReferenceEquals(s, x)) moved.Add(s);
        var a = Missing(AIPlanMaterials.Walk(fromTake, w), fromTake); var b = Missing(AIPlanMaterials.Walk(moved, w), moved);
        foreach (var kv in b)
        {
            int was = a.TryGetValue(kv.Key, out int n) ? n : 0;
            if (kv.Value > was) { why = $"먼저 하면 '{kv.Key.step.Text}'의 {kv.Key.item} 모자람 {was} → {kv.Value}"; return false; }
        }
        return true;
    }
    static bool Contains(IList<PlanStep> l, PlanStep x) { foreach (var s in l) if (ReferenceEquals(s, x)) return true; return false; }
    sealed class RefEq : IEqualityComparer<(PlanStep step, string item)>
    {
        public bool Equals((PlanStep step, string item) p, (PlanStep step, string item) q) => ReferenceEquals(p.step, q.step) && p.item == q.item;
        public int GetHashCode((PlanStep step, string item) p) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(p.step) ^ (p.item ?? "").GetHashCode();
    }
    static Dictionary<(PlanStep step, string item), int> Missing(PlanWalkResult r, IList<PlanStep> steps)
    {
        var d = new Dictionary<(PlanStep step, string item), int>(new RefEq());
        void Add(PlanShortRow row) { if (row.Step < 0 || row.Step >= steps.Count) return; var k = (steps[row.Step], row.Item); d[k] = (d.TryGetValue(k, out int n) ? n : 0) + row.Missing; }
        foreach (var row in r.Direct) Add(row);
        foreach (var row in r.Chained) Add(row);
        return d;
    }
}

// one member's K1 at one take (station + result + put)
public sealed class K1State
{
    public string TakeKey;
    public int Round;                                   // +1 every time the take is the step again after a step done first or a closed wait
    readonly Dictionary<string, int> _rounds = new Dictionary<string, int>(StringComparer.Ordinal);
    readonly Queue<string> _roundOrder = new Queue<string>();
    public readonly HashSet<PlanStep> Refused = new HashSet<PlanStep>();   // steps the queue would not move (not tried again at this take)
    public string CodeKey; public bool CodeAnswer;      // the last code decision noted (NoteCode once per decision)
    public string WaitKey; public float WaitSince = -1f; // the decision to wait that is open (its note when the take goes on)
    public float WaitLeftAt = -1f;

    public void Reset(string takeKey)
    {
        TakeKey = takeKey;
        Round = !string.IsNullOrEmpty(takeKey) && _rounds.TryGetValue(takeKey, out int nextRound) ? nextRound : 0;
        Refused.Clear(); CodeKey = null; WaitKey = null; WaitSince = -1f;
    }

    public void AdvanceRound()
    {
        Round++;
        if (!string.IsNullOrEmpty(TakeKey))
        {
            if (!_rounds.ContainsKey(TakeKey))
            {
                while (_rounds.Count >= 256 && _roundOrder.Count > 0) _rounds.Remove(_roundOrder.Dequeue());
                _roundOrder.Enqueue(TakeKey);
            }
            _rounds[TakeKey] = Round;
        }
    }

    // the open wait ends (the take went on, a step was moved first, the decision changed): its key and seconds, or null
    public string CloseWait(float now, out float waited)
    {
        waited = 0f; string k = WaitKey;
        if (k == null) return null;
        waited = now - WaitSince; WaitKey = null; WaitSince = -1f; CodeKey = null;
        AdvanceRound();
        return k;
    }
}

public enum K1Act { Wait, Do }

public static class K1Flow
{
    // 검수 G1 · G2: the candidate of this take — the same whatever the screen says (an enemy coming and going kept changing it, and the
    // key with it): never a step code put in (the queue would not move it), nor one put back or refused at this take; orderOk: the
    // order check (K1Order), run for every candidate
    public static K1Row Candidate(K1Facts f, AIPlanQueue q, PlanStep take, K1State st, Func<PlanStep, bool> orderOk)
        => K1Rule.Pick(f, r => r.Ref != null && !q.ByCode.Contains(r.Ref) && !q.WasPutBack(take, r.Ref) && !st.Refused.Contains(r.Ref) && (orderOk == null || orderOk(r.Ref)));

    public static bool EffectiveYes(K1Screen sc, int interleaves)
        => sc != null && sc.Verdict == K1Verdict.Do && interleaves < K1Params.MaxInterleavesPerTake;

    public static bool ShouldCloseWait(K1State st, string key, K1Screen sc, int interleaves)
        => st != null && st.WaitKey != null && (st.WaitKey != key || EffectiveYes(sc, interleaves));

    // One tick standing at the take. sc: the screen of this tick's facts; key: K1Rule.Key of it;
    // interleaves: steps done first at this take already. noteCode(answer, why): the decision, recorded once (key + answer).
    // closedWait(key, waited): an open wait that this tick ends.
    public static K1Act Next(K1State st, string takeKey, K1Screen sc, string key, int interleaves, float now,
        Action<bool, string> noteCode, Action<string, float> closedWait, out string why)
    {
        if (st.TakeKey != takeKey)
        {
            if (st.WaitKey != null) { string k0 = st.CloseWait(now, out float w0); closedWait?.Invoke(k0, w0); }
            st.Reset(takeKey);
        }
        var v = sc != null ? sc.Verdict : K1Verdict.Wait;
        why = sc != null ? sc.Why : "";
        if (v != K1Verdict.Wait && interleaves >= K1Params.MaxInterleavesPerTake) { v = K1Verdict.Wait; why = $"이 꺼내기에서 먼저 한 단계 {interleaves}번(상한)"; }
        bool yes = EffectiveYes(sc, interleaves);
        if (ShouldCloseWait(st, key, sc, interleaves)) { string k1 = st.CloseWait(now, out float w1); closedWait?.Invoke(k1, w1); }
        if (st.CodeKey != key || st.CodeAnswer != yes) { noteCode?.Invoke(yes, why); st.CodeKey = key; st.CodeAnswer = yes; }
        return yes ? K1Act.Do : Waiting(st, key, now);
    }
    // K1 실기 결함 8 (k1a · k1-putback · k1d: the take ended well, the plan moved on or ended, and the next 2 s tick closed the wait as
    // '단계 바뀜'): the take step itself ended done — its processing is out — so the open wait ends now as '가공 끝'. The key and
    // seconds of the wait closed (null: none open).
    public static string TakeDone(K1State st, bool takeStepDone, float now, out float waited)
    {
        waited = 0f;
        return st != null && takeStepDone ? st.CloseWait(now, out waited) : null;
    }
    static K1Act Waiting(K1State st, string key, float now)
    {
        if (st.WaitKey == null) { st.WaitKey = key; st.WaitSince = now; }
        return K1Act.Wait;
    }
}

// 검수 B1 (review-1.md): the take's AISmelt progress (what it put / took, what it took out first, what it made owed) is held while a
// step is done first — the take goal is put down then — and given back when the same take (GoalKey) is set again; any other smelt
// goal set, or the plan set / stopped / cleared, drops it. Without it the take counted from 0 again after the step done first.
public sealed class K1TakeHeld
{
    public string Key = "";
    public string Source = "";   // the plan (goal source) it was held for — another plan's same take gets nothing
    public string ActiveStationKey = "";
    public int PutUnits, Received;
    public readonly List<OwedBatchSnap> OwedBatches = new List<OwedBatchSnap>();
    public readonly List<(string item, int n)> Cleared = new List<(string, int)>(), OwedItems = new List<(string, int)>();
    public bool Any => PutUnits > 0 || Received > 0 || Cleared.Count > 0 || OwedItems.Count > 0 || !string.IsNullOrEmpty(ActiveStationKey);
    public void CopyTo(ref int putUnits, ref int received, List<(string item, int n)> cleared, List<OwedBatchSnap> owedBatches, List<(string item, int n)> owedItems)
    {
        putUnits = PutUnits; received = Received;
        owedBatches.Clear(); owedBatches.AddRange(OwedBatches);
        cleared.Clear(); cleared.AddRange(Cleared); owedItems.Clear(); owedItems.AddRange(OwedItems);
    }
    public void CopyTo(ref int putUnits, ref int received, List<(string item, int n)> cleared, List<OwedBatchSnap> owedBatches, List<(string item, int n)> owedItems, ref string activeStationKey)
    {
        CopyTo(ref putUnits, ref received, cleared, owedBatches, owedItems);
        activeStationKey = ActiveStationKey ?? "";
    }
}
public sealed class K1TakeCarry
{
    K1TakeHeld _h;
    public bool Holding => _h != null;
    public string HeldKey => _h?.Key;
    // held only with a key and some progress; a later Hold replaces it
    public bool Hold(K1TakeHeld h) { _h = h != null && !string.IsNullOrEmpty(h.Key) && h.Any ? h : null; return _h != null; }
    // a smelt goal is set: its progress when it is the held take, else null — either way the hold ends
    public K1TakeHeld Take(string key, string source = null) { var h = _h; _h = null; return h != null && h.Key == key && (h.Source ?? "") == (source ?? "") ? h : null; }
    public void Drop() => _h = null;
}

// 검수 G3 (review-1.md): the 2-second look at a take counted the later steps (recipes, stations, ores, teammates) and walked the plan
// twice per candidate every tick. The same take, round, plan (its steps' words), bag and tile give the same rows and order checks:
// they are used again, CacheSeconds at most (what is out of view may change meanwhile).
public sealed class K1Cache
{
    public string Sig;
    public float At = -1f;
    public List<K1Row> Later;
    public int Hits, Misses;
    readonly Dictionary<PlanStep, (bool ok, string why)> _order = new Dictionary<PlanStep, (bool, string)>();
    // true: the rows and order checks of sig may be used; false: they were dropped (count them again)
    public bool Use(string sig, float now)
    {
        if (At >= 0f && Sig == sig && now - At < K1Params.CacheSeconds) { Hits++; return true; }
        Sig = sig; At = now; Later = null; _order.Clear(); Misses++;
        return false;
    }
    public bool Order(PlanStep x, Func<PlanStep, (bool ok, string why)> check, out string why)
    {
        if (!_order.TryGetValue(x, out var r)) { r = check(x); _order[x] = r; }
        why = r.why ?? "";
        return r.ok;
    }
    public void Clear() { Sig = null; At = -1f; Later = null; _order.Clear(); }
    // source (검수 N2, review-2): the plan's source — the same words set again are other step objects (the rows point at them)
    // ways (K1 채집 어림): K1Ways.Version — a finished way read counts the rows again
    public static string Signature(string takeKey, int round, IList<PlanStep> plan, int index, IDictionary<string, int> bag, int tileX, int tileY, string source = null, int ways = 0)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(source).Append("|w").Append(ways).Append('|').Append(takeKey).Append('#').Append(round).Append('@').Append(index).Append('|').Append(tileX).Append(',').Append(tileY).Append('|');
        if (plan != null) foreach (var s in plan) sb.Append(s?.Text).Append(';');
        sb.Append('|');
        if (bag != null) { var keys = new List<string>(bag.Keys); keys.Sort(StringComparer.Ordinal); foreach (var k in keys) sb.Append(k).Append('=').Append(bag[k]).Append(','); }
        return sb.ToString();
    }
}
