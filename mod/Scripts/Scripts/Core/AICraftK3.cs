// AICraftK3 — the craft side's K3 '재료가 모자라 막혀 위쪽 답을 기다리는 동안 모자란 원료를 직접 캐러 갈까', by hand rules (사용자 결정
// 2026-11-13: 제작 쪽은 Celeris 없이 손 규칙만; 제작 설계 design.md 4장, k3-bias/tables.md 결론 '코드가 먼저 거를 것', 채집 손 규칙
// handrule-impl-1 '제작 쪽에 알릴 것'). Unity-free (core-tests K3). The caller (AIPlanner.CraftK3.cs) gathers the facts when a craft step
// of the plan ended blocked for want of materials (goal_stalled: the stop and its report would go now); this file says whether to
// put one gather step of the raw material in front of the blocked step while the upper LLM's answer is awaited:
//
//   K3Params   every number of K3 in one place (the distance and health of Q1 are the gather side's, as they are)
//   K3Short    what the blocked step lacks, from the plan walk (P1 · P2 after Fill), as raw material to mine
//   K3Facts    the facts of one decision (the record's facts)
//   K3Rule     the code's screens (no: cannot mine it, enemy, health, no pickaxe, the shared stock fills it, the step cannot
//              start, the cap of this block) → the remembered way read → no known way / too far → AIGatherHand.Q1Rule(fromAbove)
//   K3Flow     the way read over ticks (one plan per tick, RememberedWayJob) and the decision at its end
//   K3State    one member's K3: the decision waiting for its way read, the gather step running, the gathers per blocked step
//   AIPlanQueue (partial)  the gather step put in front of the blocked step (kind k3, by=craft-K3, max_s, 위에서정함); a stop
//              takes it out first, so the stopped plan reads in the upper LLM's order
//   K3Json     the record's facts and the outcome line
// Yes: the gather step runs (the gather side's Q1 1 · 2 · 4 · C, K4 max_s 240 s, K5 end-step); the goal_stalled report goes with
// the plan showing it; a set / hold answer ends it with the plan; when it ends the blocked step runs again (blocked again →
// judged again, at most MaxPerBlock gathers before one blocked step). No: held as any block (idle work, report).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public static class K3Params
{
    public const string QuestionId = "K3";               // the record's q
    public const float MinHpFrac = K1Params.MinHpFrac;   // health below this → no (K1's place: 50 %)
    public const int MaxEnemies = 0;                     // more enemies in view than this → no
    public const float MaxCost = 60f;                    // the way's cost (tiles walked + walls × WallTiles) above this → no (design 2-2 FetchMaxPathTiles; tables '길 > 60칸')
    public const int MaxSeconds = 240;                   // the gather step's max_s (K4: then it ends 'done', 확보 a/N)
    public const int MaxPerBlock = 2;                    // gather steps put before one blocked step (its object) at most; then the stop as before
    public const int MaxReadTicks = 6;                   // the way read: ticks at most (one plan per tick, RememberedWayJob.MaxTries plans) — then decided with what it has
    // Q1 as the gather side has it: Q1NearCost 40 (line 2), Q1Hp 35 % (line 4), WallTiles; read, never changed here
    public static GatherScriptParams Q1 => GatherScriptParams.Default;
    public static float NearCost => Q1.Q1NearCost;
}

// one item the blocked step lacks, as raw material: a smelted result (CopperBar) → its input (CopperOre) × per; else the item itself
public sealed class K3ShortRow
{
    public string Item = "", Raw = "";
    public int Missing, Per = 1, RawNeed;
    // K3 실기 결함 2 (k3n-noore t=1178.4 need=1): the raw material in my bag already covers the shortage (no put used it: P2 / C5 put
    // none in) — nothing to mine; the block is not for want of ore (BagRaw: that raw in my bag counted mine, less the puts' use)
    public bool BagEnough; public int BagRaw;
    public bool Smelted;
    public bool Ore => K3Rule.IsOre(Raw);
}

public static class K3Short
{
    // the direct shortage of step st after P2 (Fill: what P2 could not fill, the steps it put in counted); raw: the smelt recipe of
    // a result (null: not smelted). bagRaw: the raw material in the bag — what the puts P2 put in do not use of it counts against
    // the need (gathering n more then makes up the rest)
    // owed (공용 답 dev-54 A2): what of the raw material in the bag I hold for others (AIShare.OwedCount) — not mine, so not counted
    // as at hand ('enough in my bag, no trip' never stands on another's share). Teammates' bags are not shared stock (design).
    public static List<K3ShortRow> Of(PlanFillResult f, PlanStep st, Func<string, PlanSmeltCost> smelt, Func<string, int> bagRaw = null, Func<string, int> owed = null)
    {
        var rows = new List<K3ShortRow>();
        if (f?.After == null || f.Steps == null || st == null) return rows;
        foreach (var d in f.After.Direct)
        {
            if (d.Step < 0 || d.Step >= f.Steps.Count || !ReferenceEquals(f.Steps[d.Step]?.Origin, st) || d.Missing <= 0) continue;
            var r = rows.Find(x => x.Item == d.Item);
            if (r == null) { r = new K3ShortRow { Item = d.Item }; rows.Add(r); }
            r.Missing += d.Missing;
        }
        foreach (var r in rows)
        {
            var sc = smelt?.Invoke(r.Item);
            if (sc != null && !string.IsNullOrEmpty(sc.Input)) { r.Raw = sc.Input; r.Per = Math.Max(1, sc.Per); r.Smelted = true; }
            else r.Raw = r.Item;
            int need = r.Missing * r.Per;
            if (bagRaw != null && r.Smelted)
            {
                int used = 0;
                foreach (var ins in f.Inserts) foreach (var s in ins.steps)
                    if (s != null && s.Do == "smelt" && s.Mode == "put") { var c = smelt?.Invoke(s.Item); if (c != null && c.Input == r.Raw) used += Math.Max(0, s.Count) * Math.Max(1, c.Per); }
                r.BagRaw = Math.Max(0, bagRaw(r.Raw) - Math.Max(0, owed?.Invoke(r.Raw) ?? 0) - used);
                need -= r.BagRaw;
                r.BagEnough = need <= 0;
            }
            r.RawNeed = Math.Max(1, need);
        }
        return rows;
    }
}

// 검수 review-k3 S1: the shared stock (AIShare.Usable) holds the very chests and station outputs the plan walk already counted as
// 'there' (the chests beside the station, the known chests P2 takes from, the station outputs). The shortage is what is left after
// them, so only the shared stock the walk could not count (a chest this member does not know, …) may fill it: usable less what
// the walk's world holds of the item. The near chests are mostly among the known chests: the larger of the two counts, not both.
public static class K3Share
{
    public static int WalkKnown(PlanWorld w, string item)
    {
        if (w == null || string.IsNullOrEmpty(item)) return 0;
        int chests = 0, near = 0, station = 0;
        if (w.Chests != null) foreach (var c in w.Chests) if (c?.Items != null && c.Items.TryGetValue(item, out int n) && n > 0) chests += n;
        if (w.NearStation != null) foreach (var kv in w.NearStation) if (kv.Value > 0 && kv.Key.EndsWith("|" + item, StringComparison.Ordinal)) near += kv.Value;
        if (w.StationShare != null) foreach (var kv in w.StationShare) if (kv.Value > 0 && kv.Key.EndsWith("|" + item, StringComparison.Ordinal)) station += kv.Value;
        return Math.Max(chests, near) + station;
    }
    public static int Extra(PlanWorld w, string item, int usable) => Math.Max(0, Math.Max(0, usable) - WalkKnown(w, item));
}

public sealed class K3Facts
{
    // the blocked step
    public string Step = "", Why = "", Source = "";
    public int StepNo, PlanCount;
    public List<K3ShortRow> Short;          // null: not walked
    // 검수 참고 R7: more than one ore short (CopperBar and TinBar) — the first ore not gathered for this blocked step yet, else the first ore
    public K3ShortRow Target => Short == null ? null : Short.Find(r => r.Ore && (Gathered == null || !Gathered.Contains(r.Raw))) ?? Short.Find(r => r.Ore);
    public ISet<string> Gathered;           // raw materials a gather was put in for before this blocked step (R7)
    // me
    public int? Hp, HpMax, Enemies;
    public string Pick;                     // the pickaxe in the bag (null: none)
    // the shared stock beyond what the plan walk already counted (K3Share.Extra of AIShare.Usable(…).UsableWithComing): of the short
    // item and of its raw material; SharedItemAll / SharedRawAll: the usable stock as AIShare counts it (the record)
    public int SharedItem, SharedRaw, SharedItemAll, SharedRawAll;
    public string StartBad;                 // the gather step's own check (null: it can start)
    public int Round;                       // gather steps put before this blocked step already
    // where to mine: an ore of the raw in view (straight tiles), the remembered way read (GatherWayFact; null: not read)
    public double? SeenDist; public int SeenX, SeenY;
    // Ores in view as gather rows when supplied.
    public List<K3SeenOre> Seen;
    public int SeenCut;
    public GatherWayFact Way;
    public bool WayUnfinished;              // the read did not end in MaxReadTicks (decided with what it had)
}

// One ore in view as a gather row.
public sealed class K3SeenOre
{
    public int X, Y; public double Dist;
    public GatherRow Row = new GatherRow();
}

public enum K3Verdict { No, Yes, Read }

public sealed class K3Screen
{
    public K3Verdict Verdict;
    public string Line = "", Why = "";
    public string Place;                    // "보임" | "기억" (the place it would go)
    public int X, Y; public double? Cost;
    public string Screen => Verdict == K3Verdict.Yes ? "code_yes" : "code_no";
}

public static class K3Rule
{
    public static bool IsOre(string item) => !string.IsNullOrEmpty(item) && item.EndsWith("Ore", StringComparison.Ordinal);   // the remembered way reads ore walls only

    static K3Screen No(string line, string why) => new K3Screen { Verdict = K3Verdict.No, Line = line, Why = why };

    public static K3Screen Pre(K3Facts f)
    {
        var no = Screens(f);
        if (no != null) return no;
        if (f.SeenDist.HasValue) return Final(f);
        return new K3Screen { Verdict = K3Verdict.Read, Line = "read", Why = $"기억한 {f.Target.Raw} 길 읽기" };
    }

    // 제작K3-기지벽 검수 L1: the screens alone (a no; null: none says no) — the ores in view are read for base walls only after them
    // (AIPlanner.CraftK3.cs K3Blocked)
    public static K3Screen Screens(K3Facts f)
    {
        if (f.Round >= K3Params.MaxPerBlock) return No("cap", $"이 막힘에 원료 캐기를 이미 {f.Round}번 끼움(상한 {K3Params.MaxPerBlock})");
        if (f.Short == null || f.Short.Count == 0) return No("short", "재료 부족이 아닌 막힘(계획 걷기에서 이 단계의 모자람을 찾지 못함)");
        var bad = f.Short.Find(r => !r.Ore);
        if (bad != null) return No("raw", $"모자란 {bad.Item}{(bad.Smelted ? $"의 원료 {bad.Raw}" : "")}는 캐서 메울 수 없음(광석 아님)");
        // K3 실기 결함 2: the bag's raw material covers it — no ore to mine; what is missing is the smelt put + take C5 could not put in
        var enough = f.Target;
        if (enough != null && enough.BagEnough) return No("bag", $"가방의 {enough.Raw} {enough.BagRaw}개로 {enough.Item} 모자람 {enough.Missing}개를 메울 수 있어 캘 것 없음(막힘은 원료가 아니라 제련 넣기·꺼내기를 끼우지 못한 것)");
        if ((f.Enemies ?? 0) > K3Params.MaxEnemies) return No("enemy", $"보이는 적 {f.Enemies}");
        if (f.Hp.HasValue && f.HpMax.HasValue && f.HpMax.Value > 0 && f.Hp.Value < K3Params.MinHpFrac * f.HpMax.Value) return No("hp", $"체력 {f.Hp}/{f.HpMax} < {K3Params.MinHpFrac * 100:F0}%");
        if (string.IsNullOrEmpty(f.Pick)) return No("pick", "가방에 캐는 도구 없음");
        var t = f.Target;
        if (f.SharedItem >= t.Missing) return No("share", $"공용으로 메울 수 있음({t.Item}: 계획 걷기가 세지 못한 쓸 수 있는 공용 몫 {f.SharedItem} ≥ 모자람 {t.Missing})");
        if (t.Smelted && f.SharedRaw >= t.RawNeed) return No("share", $"공용으로 메울 수 있음({t.Raw}: 계획 걷기가 세지 못한 쓸 수 있는 공용 몫 {f.SharedRaw} ≥ 캘 수 {t.RawNeed})");
        if (f.StartBad != null) return No("start", $"채집 단계를 시작할 수 없음 — {f.StartBad}");
        return null;
    }

    // after the read: the nearer of the ore in view (straight tiles) and the remembered way (its cost); none → no; too far → no;
    // then the gather side's Q1 (fromAbove: lines 1 · 2 · 4 · C)
    public static K3Screen Final(K3Facts f)
    {
        var t = f.Target; string raw = t?.Raw ?? "";
        var w = f.Way; bool way = w != null && w.Found;
        bool seen = f.SeenDist.HasValue && (!way || f.SeenDist.Value <= w.Cost);
        if (!seen && !way)
            return No("way", $"알거나 기억한 {raw} 없음{(w == null ? "" : $"(기억한 길: {(string.IsNullOrEmpty(w.Why) ? "없음" : w.Why)}{(f.WayUnfinished ? ", 읽기가 끝나지 않음" : "")})")}");
        double cost = seen ? f.SeenDist.Value : w.Cost;
        var s = new K3Screen { Place = seen ? "보임" : "기억", X = seen ? f.SeenX : w.TileX, Y = seen ? f.SeenY : w.TileY, Cost = cost };
        string at = $"{(seen ? "보이는" : "기억한")} {raw} ({s.X},{s.Y}) {(seen ? "직선" : "길 비용")} {K1Fmt.Num(K1Later.R1(cost))}";
        if (cost > K3Params.MaxCost) { s.Verdict = K3Verdict.No; s.Line = "far"; s.Why = $"{at} > {K1Fmt.Num(K3Params.MaxCost)}"; return s; }
        var q = seen ? new GatherQ1Facts { PickDur = w?.Durability ?? -1, Hits = -1, Cost = (float)cost } : w.Q1(f.Hp ?? 0, f.HpMax ?? 0);
        if (seen) q.HpFrac = f.HpMax.HasValue && f.HpMax.Value > 0 ? (f.Hp ?? 0) / (float)f.HpMax.Value : 1f;
        var a = AIGatherHand.Q1Rule(q, K3Params.Q1, fromAbove: true);
        s.Verdict = a.Yes ? K3Verdict.Yes : K3Verdict.No; s.Line = "Q1:" + a.Line;
        s.Why = $"{at}; 채집 손 규칙 Q1 {(a.Yes ? "예" : "아니오")} 줄 {a.Line}" + (a.Line == "1" ? $"(곡괭이 내구 {q.PickDur} < 칠 횟수 {q.Hits})" : a.Line == "4" ? $"(체력 {Math.Round(q.HpFrac * 100)}% < {K3Params.Q1.Q1Hp * 100:F0}%)" : a.Line == "2" ? $"(비용 ≤ {K1Fmt.Num(K3Params.NearCost)})" : "(위에서 정한 단계)");
        return s;
    }

    // the decision's key: the plan, the blocked step (its words and place), the raw material and the gathers before it so far
    public static string Key(string source, string step, int stepNo, string raw, int round) => $"K3|{source}|{step}#{stepNo}|{raw}#{round}";

    // the gather step put in (the gather side's K3 contract: these three only — ApplyStepExtras copies them onto the goal)
    public static PlanStep Gather(string raw, int n) => new PlanStep("gather", raw, Math.Max(1, n))
    { CountIs = "more", MaxSeconds = K3Params.MaxSeconds, By = AIGatherHand.ByCraftK3, FromAbove = true };

    // how the gather step ended: done by its count, by max_s (K4), by the gather side's lines 1 · 4 (K5), or not done
    public static string EndOf(bool done, string why)
    {
        if (!done) return "fail";
        why = why ?? "";
        if (why.Contains("step.stop")) return "upper_stop";   // 검수 참고 R8: the upper LLM ended it (step.stop)
        if (why.Contains("초가 지나 이 단계를 끝냄")) return "timeout";
        if (why.Contains("채집 손 규칙")) return "hand";
        return "enough";
    }
}

// the decision waiting for the way read (the blocked end is held for a few ticks: the plan stays, no goal; then yes or the stop)
public sealed class K3Pending
{
    public K3Facts Facts;
    public RememberedWayJob Job;
    public PlanStep Step;                   // the blocked step (the plan's object)
    public StepResult Result;               // the blocked step's result (held and reported once the decision is made)
    public string Source = "", Key = "";
    public int Ticks;
    public float At;
}

// the side goal beside the held plan, running (SideSource: its goal's source, the plan's + "|k3" — never a step of the plan)
public sealed class K3Running
{
    public PlanStep Gather, Blocked;
    public string Key = "", Source = "", SideSource = "", Raw = "", Place = "";
    public int Need, BagAt;
    public float At;
}

public sealed class K3State
{
    public K3Pending Pending;
    public K3Running Running;
    public K3Since Since;                   // K3 실기 결함 1: what code did for the K3 plan after its report (a set answer to it passes that over)
    readonly Dictionary<PlanStep, int> _rounds = new Dictionary<PlanStep, int>();
    public int Round(PlanStep st) => st != null && _rounds.TryGetValue(st, out int n) ? n : 0;
    readonly Dictionary<PlanStep, HashSet<string>> _raws = new Dictionary<PlanStep, HashSet<string>>();
    public void Put(PlanStep st, string raw = null) { if (st == null) return; _rounds[st] = Round(st) + 1; if (!string.IsNullOrEmpty(raw)) { if (!_raws.TryGetValue(st, out var s)) _raws[st] = s = new HashSet<string>(StringComparer.Ordinal); s.Add(raw); } }
    public ISet<string> Gathered(PlanStep st) => st != null && _raws.TryGetValue(st, out var s) ? new HashSet<string>(s, StringComparer.Ordinal) : null;
    public void Clear() { Pending = null; Running = null; Since = null; _rounds.Clear(); _raws.Clear(); }
}

public static class K3Flow
{
    // the pending decision still belongs to the plan: the same plan, the blocked step still the step, no goal set meanwhile
    public static bool Same(K3Pending p, bool planActive, string planSource, PlanStep current, bool goalReal)
        => p != null && planActive && !goalReal && planSource == p.Source && ReferenceEquals(current, p.Step);

    // one tick of the read: one plan (step), then — done, or MaxReadTicks used — the decision (null: read on next tick)
    public static K3Screen Tick(K3Pending p, Func<RememberedWayJob, bool> step)
    {
        p.Ticks++;
        bool done = p.Job == null || p.Job.Done || step(p.Job);
        if (!done && p.Ticks < K3Params.MaxReadTicks) return null;
        p.Facts.Way = p.Job?.Result; p.Facts.WayUnfinished = !done;
        return K3Rule.Final(p.Facts);
    }

    // the blocked end is K3's: a goal_stalled of the plan's craft step the upper LLM gave (not a code step, not a K1 step done first),
    // judged while the plan still runs (before it is held), no decision waiting
    public static bool Asks(string trigger, AIPlanQueue q, K3State st)
    {
        var c = q?.Current;
        return st != null && trigger == "goal_stalled" && q.Active && st.Pending == null && c != null && c.Do == "craft"
            && !q.ByCode.Contains(c) && !q.IsFirst(c);
    }

    // yes: the side gather beside the blocked step (the queue is not touched; its goal has its own source); the state counts it
    public static PlanStep Put(K3State st, PlanStep blocked, K3ShortRow t, string key, string source, string place, float now, int bagAt)
    {
        if (st == null || t == null || blocked == null || string.IsNullOrEmpty(source)) return null;
        var g = K3Rule.Gather(t.Raw, t.RawNeed);
        st.Put(blocked, t.Raw);
        st.Running = new K3Running { Gather = g, Blocked = blocked, Key = key ?? "", Source = source, SideSource = SideOf(source), Raw = t.Raw, Need = t.RawNeed, At = now, BagAt = bagAt, Place = place ?? "" };
        return g;
    }
    public static string SideOf(string planSource) => planSource + "|k3";

    // the side gather went with the held plan: "set" (another plan), "stop" (hold, /ai stop, /ai goal), or null (still held)
    public static string Gone(K3Running r, bool held, string heldSource, bool planActive)
        => r == null || held && heldSource == r.Source ? null : planActive ? "set" : "stop";
    // the same, read from the state and the queue now. K3 실기 결함 4 (k3s3 t=2497.9 → 2521.6): asked right where the plan stops or is
    // replaced (/ai stop, /ai goal, a hold or set answer, a host goal), not only at the next planner tick — under the test hold the
    // planner does not tick, so the end was noted after the hold with the hold's seconds in it
    public static string GoneNow(K3State st, AIPlanQueue q)
    {
        var r = st?.Running;
        return r == null ? null : Gone(r, q != null && q.IsHeld, q?.Held?.Source, q != null && q.Active);
    }

    // the goal that ended is the running side gather's (its own source)
    public static bool Ends(K3State st, string endedSource) => st?.Running != null && !string.IsNullOrEmpty(endedSource) && st.Running.SideSource == endedSource;

    // the decision now (a cached read, no ore remembered, an ore in view) or Read (pending)
    public static K3Screen Start(K3Facts f, RememberedWayJob job)
    {
        var s = K3Rule.Pre(f);
        if (s.Verdict != K3Verdict.Read) return s;
        if (job == null || job.Done) { f.Way = job?.Result; return K3Rule.Final(f); }
        return s;
    }
}

public static class K3Json
{
    static void S(StringBuilder sb, string s) { if (s == null) sb.Append("null"); else AIYesNoBody.Q(sb, s); }
    static void K(StringBuilder sb, string k) { AIYesNoBody.Q(sb, k); sb.Append(':'); }
    static void N(StringBuilder sb, double? d) => sb.Append(d.HasValue ? K1Fmt.Num(d.Value) : "null");

    public static string Trigger(K3Facts f) => $"계획 {f.StepNo}/{f.PlanCount}단계 '{f.Step}'이(가) 재료가 모자라 막힘(위쪽에 goal_stalled 보고, 답을 기다림)";

    public static void Way(StringBuilder sb, GatherWayFact w)
    {
        if (w == null) { sb.Append("null"); return; }
        sb.Append('{'); K(sb, "찾음"); sb.Append(w.Found ? "true" : "false"); sb.Append(','); K(sb, "x"); N(sb, w.TileX); sb.Append(','); K(sb, "y"); N(sb, w.TileY); sb.Append(',');
        K(sb, "걸음"); N(sb, w.Walk); sb.Append(','); K(sb, "벽"); N(sb, w.Walls); sb.Append(','); K(sb, "칠횟수"); N(sb, w.Hits); sb.Append(',');
        K(sb, "비용"); N(sb, K1Later.R1(w.Cost)); sb.Append(','); K(sb, "본때"); S(sb, w.SeenAgo ?? ""); sb.Append(','); K(sb, "시도"); N(sb, w.Tried); sb.Append(',');
        K(sb, "까닭"); S(sb, w.Why ?? ""); sb.Append(','); K(sb, "곡괭이내구"); N(sb, w.Durability); sb.Append('}');
    }

    // the record's facts (src: already-written JSON members of 출처, e.g. "\"멤버\":\"…\",…")
    public static string Facts(K3Facts f, K3Screen sc, string src)
    {
        var sb = new StringBuilder(1024);
        var t = f.Target;
        sb.Append('{'); K(sb, "q"); S(sb, K3Params.QuestionId); sb.Append(','); K(sb, "계기"); S(sb, Trigger(f)); sb.Append(',');
        K(sb, "막힌단계"); sb.Append('{'); K(sb, "단계"); S(sb, f.Step); sb.Append(','); K(sb, "순번"); N(sb, f.StepNo); sb.Append(','); K(sb, "모두"); N(sb, f.PlanCount); sb.Append(','); K(sb, "까닭"); S(sb, f.Why ?? ""); sb.Append("},");
        K(sb, "모자람");
        if (f.Short == null) sb.Append("null");
        else
        {
            sb.Append('[');
            for (int i = 0; i < f.Short.Count; i++)
            {
                var r = f.Short[i]; if (i > 0) sb.Append(',');
                sb.Append('{'); K(sb, "물건"); S(sb, r.Item); sb.Append(','); K(sb, "모자람"); N(sb, r.Missing); sb.Append(','); K(sb, "원료"); S(sb, r.Raw); sb.Append(',');
                K(sb, "개당"); N(sb, r.Per); sb.Append(','); K(sb, "원료모자람"); N(sb, r.RawNeed); sb.Append(','); K(sb, "광석"); sb.Append(r.Ore ? "true" : "false"); sb.Append('}');
            }
            sb.Append(']');
        }
        sb.Append(','); K(sb, "원료"); S(sb, t?.Raw); sb.Append(','); K(sb, "캘수"); N(sb, t?.RawNeed); sb.Append(',');
        K(sb, "길"); Way(sb, f.Way); sb.Append(',');
        K(sb, "길읽기끝나지않음"); sb.Append(f.WayUnfinished ? "true" : "false"); sb.Append(',');
        K(sb, "보임"); if (f.SeenDist.HasValue) { sb.Append('{'); K(sb, "거리"); N(sb, K1Later.R1(f.SeenDist.Value)); sb.Append(','); K(sb, "x"); N(sb, f.SeenX); sb.Append(','); K(sb, "y"); N(sb, f.SeenY); sb.Append('}'); } else sb.Append("null");
        sb.Append(','); K(sb, "보임기지벽뺌"); N(sb, f.SeenCut);
        sb.Append(',');
        K(sb, "공용"); sb.Append('{'); K(sb, "물건"); S(sb, t?.Item); sb.Append(','); K(sb, "쓸수있음"); N(sb, f.SharedItem); sb.Append(','); K(sb, "원료쓸수있음"); N(sb, f.SharedRaw); sb.Append(","); K(sb, "공용전체"); N(sb, f.SharedItemAll); sb.Append(","); K(sb, "원료공용전체"); N(sb, f.SharedRawAll); sb.Append("},");
        K(sb, "나"); sb.Append('{'); K(sb, "체력"); N(sb, f.Hp); sb.Append(','); K(sb, "최대체력"); N(sb, f.HpMax); sb.Append(','); K(sb, "보이는적"); N(sb, f.Enemies); sb.Append(','); K(sb, "곡괭이"); S(sb, f.Pick); sb.Append("},");
        K(sb, "채집시작"); S(sb, f.StartBad); sb.Append(','); K(sb, "차례"); N(sb, f.Round); sb.Append(',');
        K(sb, "답"); sb.Append(sc != null && sc.Verdict == K3Verdict.Yes ? "true" : "false"); sb.Append(','); K(sb, "줄"); S(sb, sc?.Line ?? ""); sb.Append(','); K(sb, "까닭"); S(sb, sc?.Why ?? ""); sb.Append(',');
        K(sb, "출처"); sb.Append('{'); K(sb, "판"); S(sb, "game"); sb.Append(','); K(sb, "거름"); S(sb, sc?.Screen ?? "code_no"); if (!string.IsNullOrEmpty(src)) sb.Append(',').Append(src);
        sb.Append("}}");
        return sb.ToString();
    }

    // Note: the gather step ended. end: enough | timeout | hand | fail | set | stop; above: the upper side's answer that ended it (set | stop) or null
    public static string Outcome(string step, string place, int gained, int need, float secs, string end, string why, string above)
    {
        var sb = new StringBuilder("{");
        K(sb, "고른것"); S(sb, "예"); sb.Append(','); K(sb, "끼운단계"); S(sb, step); sb.Append(','); K(sb, "간곳"); S(sb, place); sb.Append(',');
        K(sb, "캔수"); N(sb, gained); sb.Append(','); K(sb, "캘수"); N(sb, need); sb.Append(','); K(sb, "걸린초"); N(sb, K1Later.R1(secs)); sb.Append(',');
        K(sb, "끝"); S(sb, end); sb.Append(','); K(sb, "까닭"); S(sb, why ?? ""); sb.Append(','); K(sb, "위쪽답"); S(sb, above);
        sb.Append('}');
        return sb.ToString();
    }
}

// K3 실기 결함 1 (k3a2 t=406.5 → 413.5): the work code did for the K3 plan after a report went — the K3 gather's raw (its own goal_stalled
// report went as it was put in) and the code's smelt puts that ended done (C5 after the gather). A set answer to that report was decided
// without it (report #5 showed the K3 gather just started; it ended at 411.0 and C5's put of the 3 ore ran when the answer came at 413.5)
// and set gather 3 → put 3 → take 3 → craft again: 3 more ore mined and put, 3 bars left in the furnace (smelt_ready at 459.5). The head
// steps of such an answer the code already did are passed over (K3SinceRule.Credit); the rest is followed as given.
// Per (the code put on its way, 검수 N3): the raw units a result uses, read at its own furnace (0: by the smelt recipe given to Credit)
public sealed class K3SincePut { public string Station = "", Item = ""; public int Results, LastSent, Per; }
public sealed class K3Since
{
    public string Source = "", Key = "", Raw = "";
    public int Report = -1;        // the last report sent when the gather went in (its own goal_stalled report, or the one on the way)
    public int BagAt, Gathered;    // the raw in the bag when it went in; what the gather added (bag − BagAt; a running one: so far)
    public readonly List<K3SincePut> Puts = new List<K3SincePut>();
    // a code smelt put that ended done (its count of results put); lastSent: the last report sent then
    public void Put(string station, string item, int results, int lastSent)
    { if (results > 0 && !string.IsNullOrEmpty(item)) Puts.Add(new K3SincePut { Station = station ?? "", Item = item, Results = results, LastSent = lastSent }); }
}
public enum K3CreditKind
{
    GatherSkip = 1,
    GatherReduce = 2,
    PutSkip = 3
}

public sealed class K3CreditEntry
{
    public K3CreditKind Kind { get; }
    public StepRefFact StepRef { get; }
    public StepRefFact ReducedStepRef { get; }
    public string Item { get; }
    public int Count { get; }
    public string Station { get; }
    public bool ViaInflight { get; }

    public K3CreditEntry(
        K3CreditKind kind,
        StepRefFact stepRef,
        StepRefFact reducedStepRef,
        string item,
        int count,
        string station,
        bool viaInflight)
    {
        Kind = kind;
        StepRef = stepRef ?? StepRefFact.None;
        ReducedStepRef = reducedStepRef ?? StepRefFact.None;
        Item = item ?? "";
        Count = count;
        Station = station ?? "";
        ViaInflight = viaInflight;
    }
}

public sealed class K3Credit
{
    public int Skip;                      // the head steps passed over
    public PlanStep Reduced;              // the gather right after them, with what the K3 gather got taken off (null: none)
    public readonly List<K3CreditEntry> Entries = new List<K3CreditEntry>();
    public bool Any => Skip > 0 || Reduced != null;
}
public static class K3SinceRule
{
    public static string FormatEntry(K3CreditEntry e)
    {
        if (e == null) return "";
        switch (e.Kind)
        {
            case K3CreditKind.GatherSkip:
                return $"{e.StepRef.Text}(기다리는 중 채집으로 이미 {e.Item} {e.Count}개를 캠{(e.ViaInflight ? ", 넣는 중인 코드 넣기가 이어짐" : "")})";
            case K3CreditKind.GatherReduce:
                return $"{e.StepRef.Text} → {e.ReducedStepRef.Text}(기다리는 중 채집으로 캔 것 중 아직 쓸 수 있는 {e.Count}개를 뺌)";
            case K3CreditKind.PutSkip:
                return $"{e.StepRef.Text}(코드가 이미 {e.Station}에 {e.Item} {e.Count}개분을 넣음)";
            default:
                return "";
        }
    }

    public static string FormatEntries(IReadOnlyList<K3CreditEntry> entries)
    {
        if (entries == null || entries.Count == 0) return "";
        var parts = new string[entries.Count];
        for (int i = 0; i < entries.Count; i++) parts[i] = FormatEntry(entries[i]);
        return string.Join("; ", parts);
    }

    public static string EventText(int report, IReadOnlyList<K3CreditEntry> entries)
        => $"위쪽 답(보고 #{report})의 앞 단계 중 그 보고 뒤에 코드가 이미 한 것은 건너뜀: {FormatEntries(entries)}";

    // steps: the set answer's steps; report: the report it answers; planSource: the plan it replaces (the K3 plan, or no credit). Only the
    // head, in order: a gather of the K3 raw (more: its count against what the gather got; total: the bag when it went in + that), then smelt
    // puts the code did after the report (same item, the same station or none named). The last step always stays.
    // 검수 R1 (review.md): the ore the K3 gather got counts for the answer's gather only as far as it can still be used by what follows —
    // what of it is still in the bag (bagNow − BagAt, less what a code put on its way will press), the raw of the puts passed over with it,
    // and a code put on its way (inflight) when the answer's put right after it is the same item at the same named station (its press then
    // lands on that step: the same goal key). Else (another furnace, another count, a store) it stays as given — the ore is in the furnace
    // already and the answer's next step would start without it. bagNow < 0: not known (the old count: all it got). smelt: an item's input
    // and per (null: the K3 raw, 1).
    public static K3Credit Credit(K3Since s, IList<PlanStep> steps, int report, string planSource, int bagNow = -1, K3SincePut inflight = null, Func<string, PlanSmeltCost> smelt = null)
    {
        var c = new K3Credit();
        if (s == null || steps == null || steps.Count < 2 || string.IsNullOrEmpty(planSource) || planSource != s.Source) return c;
        int gathered = s.Report >= report ? Math.Max(0, s.Gathered) : 0;
        var puts = new List<K3SincePut>();
        foreach (var p in s.Puts) if (p.LastSent >= report) puts.Add(new K3SincePut { Station = p.Station, Item = p.Item, Results = p.Results, LastSent = p.LastSent });
        int PerRaw(string item) { var sc = smelt?.Invoke(item); return sc == null ? (smelt == null ? 1 : 0) : sc.Input == s.Raw ? Math.Max(1, sc.Per) : 0; }   // raw units a result of item uses (0: not of this raw)
        K3SincePut PutFor(List<K3SincePut> from, PlanStep st) => from.Find(x => x.Item == st.Item && x.Results > 0 && (string.IsNullOrEmpty(st.Where) || x.Station == st.Where));
        bool IsPut(PlanStep st) => st != null && st.Do == "smelt" && st.Mode == "put" && st.Count > 0;
        for (int i = 0; i < steps.Count - 1; i++)
        {
            var st = steps[i];
            if (st == null) break;
            if (st.Do == "gather" && st.Item == s.Raw && gathered > 0 && st.Count > 0)
            {
                bool total = AIGoalCount.Resolve(st.CountIs, false) == AIGoalCount.Total;
                int need = total ? Math.Max(0, st.Count - Math.Max(0, s.BagAt)) : st.Count;
                int usable = gathered, viaInflight = 0;
                if (bagNow >= 0)
                {
                    int flyPer = inflight == null ? 0 : inflight.Per > 0 ? inflight.Per : PerRaw(inflight.Item);   // 검수 N3: read at its furnace
                    int inflightRaw = inflight != null ? inflight.Results * flyPer : 0;
                    int fromPuts = 0; var tmp = new List<K3SincePut>(); foreach (var p in puts) tmp.Add(new K3SincePut { Station = p.Station, Item = p.Item, Results = p.Results });
                    for (int j = i + 1; j < steps.Count - 1 && IsPut(steps[j]); j++)
                    {
                        var p = PutFor(tmp, steps[j]);
                        if (p == null || p.Results < steps[j].Count) break;
                        p.Results -= steps[j].Count; fromPuts += steps[j].Count * PerRaw(steps[j].Item);
                    }
                    var next = i + 1 < steps.Count - 1 ? steps[i + 1] : null;
                    if (inflight != null && IsPut(next) && PutFor(puts, next) == null && next.Item == inflight.Item && !string.IsNullOrEmpty(next.Where) && next.Where == inflight.Station)
                        viaInflight = Math.Min(inflight.Results, next.Count) * flyPer;
                    int inBag = Math.Max(0, bagNow - Math.Max(0, s.BagAt) - inflightRaw);
                    usable = Math.Min(gathered, inBag + fromPuts);
                    if (usable < need) viaInflight = Math.Min(viaInflight, gathered - usable);
                    else viaInflight = 0;
                }
                if (usable + viaInflight >= need)
                {
                    c.Skip++;
                    var entry = new K3CreditEntry(K3CreditKind.GatherSkip, StepRefFact.Of(st), StepRefFact.None, s.Raw, gathered, "", viaInflight > 0);
                    c.Entries.Add(entry);
                    gathered -= need;
                    continue;
                }
                if (!total && usable > 0)
                {
                    c.Reduced = Copy(st, st.Count - usable);
                    var entry = new K3CreditEntry(K3CreditKind.GatherReduce, StepRefFact.Of(st), StepRefFact.Of(c.Reduced), s.Raw, usable, "", false);
                    c.Entries.Add(entry);
                }
                break;
            }
            if (IsPut(st))
            {
                var p = PutFor(puts, st);
                if (p != null && p.Results >= st.Count)
                {
                    c.Skip++;
                    p.Results -= st.Count;
                    var entry = new K3CreditEntry(K3CreditKind.PutSkip, StepRefFact.Of(st), StepRefFact.None, st.Item, st.Count, p.Station, false);
                    c.Entries.Add(entry);
                    continue;
                }
                break;
            }
            break;
        }
        return c;
    }
    // the code smelt put of the K3 plan on its way when a set answer comes (검수 N1 · N3): its confirmed presses are noted as a put done
    // after the report (lastSent) — between the press and the step's end (K3SinceStep) the ore is out of the bag and no put was noted yet,
    // so the gather stayed (결함 1 again) — and the presses left are the put on its way, with per as read at its furnace (null: none left)
    public static K3SincePut OnItsWay(K3Since s, string station, string item, int count, int pressed, int per, int lastSent)
    {
        if (s == null || string.IsNullOrEmpty(item) || count <= 0) return null;
        pressed = Math.Max(0, Math.Min(count, pressed));
        if (pressed > 0) s.Put(station, item, pressed, lastSent);
        int left = count - pressed;
        return left > 0 ? new K3SincePut { Station = station ?? "", Item = item, Results = left, LastSent = lastSent, Per = Math.Max(1, per) } : null;
    }
    // the answer's steps with the credit applied: the head passed over, the gather after it reduced
    public static List<PlanStep> Apply(IList<PlanStep> steps, K3Credit c)
    {
        var r = new List<PlanStep>(steps);
        if (c == null || !c.Any) return r;
        r.RemoveRange(0, Math.Min(c.Skip, Math.Max(0, r.Count - 1)));
        if (c.Reduced != null && r.Count > 0) r[0] = c.Reduced;
        return r;
    }
    static PlanStep Copy(PlanStep st, int n) => new PlanStep(st.Do, st.Item, n, st.Where, st.Keep, st.Slot, st.Mode, st.Second, st.MaxCount, st.MaxOrder)
    { CountIs = st.CountIs, MaxSeconds = st.MaxSeconds, By = st.By, FromAbove = st.FromAbove, WhereByCode = st.WhereByCode };
}
