// AIIdleWork — what the character does while it waits for the upper LLM's answer after a plan stopped blocked (실행층 정비 ①
// 설계 4장, 커밋 6). Unity-free (core-tests IDLE). No goal is set (4-0: a goal raises the goal revision and the answer to the
// stop's report would be dropped as stale): the work lives in the planner's state and the ① rules pick it out of a build
// with no goal.
//   inside the base (4-1; 기지범위-판정-통일 2026-11-26: the one shared base judgement — the main base's judged range with its moat,
//   else 20 tiles round it, AIShare.InMainBase; before it, the built base's shape, else 15 tiles round the base tile):
//     the owed deposit, the bag tidy, the chest sort (below); else stand (4-2). A held plan's give steps stay in the plan.
//   outside the base (4-3, HEAD 결정 — only what the user's decision 3 (가) allows): a visible ore of a raw material the
//     plan was short of first, else another visible ore, else stand. Never a remembered ore, an exploration, a dig; no
//     amount is set (the upper LLM's gather steps are not replaced); only ores within OreRangeTiles of where the idle work
//     started (R-b: mining one after another does not lead it farther and farther)
//   an answer with set or hold ends it at once (the new plan / the hold wins); keep and ask leave it going.
//   공용생활 (share-design-craft-review R3 2b): inside the base the owed deposit (the 공용 ledger's store steps, AIShare.DepositSteps)
//     goes first — what is in the bag of another's share goes to the shared chest; one that failed rests
//   the base quick stack (Core/AIQuickStackRules.cs): a round that runs stands before everything in the base; a new one is asked
//     after the owed deposit and before the tidy's walks (two or more tidy rows)
// Lines: "IDLE inbase=<y|n> by=base action=<wait|gather|deposit|quickstack|tidy|sort> <item>".
using System;
using System.Collections.Generic;

public sealed class IdleWorkParams
{
    public float GiveFailRestSeconds = 45f;        // a deposit that failed is not tried again for this long
    // 검수 G2 (impl-3-review): a row the idle work started that failed, or that was found stale after the pick, is left out
    // this long (the ① rules' own 5 s for a stale pick); a pick thrown away is looked at again after the same time
    public float LeaveSeconds = 5f;
    // 검수 반영 3 (impl-4-review 3: with auto off the periodic look only asks — a keep answered again and again leaves the ore mining
    // going for ever): two keeps in a row to the periodic look, or this long since the idle work started → outside the base it
    // stands instead of mining (the periodic look itself goes on)
    public int LowerKeeps = 2;
    public float LowerAfterSeconds = 600f;
    // impl-5-share-review R-b (impl-6): outside the base only the ores within this many tiles of where the idle work started (its
    // first look) are picked — mining one ore after another does not lead it ever farther (design 4-3 '근처에서'); none: it stands
    public float OreRangeTiles = 12f;
    // 제작쪽 실기결함 4 (2026-11-13, sp-idle: 9 single ore walls 3-9 tiles away, IDLE … action=wait for ~290 s): with no goal while
    // the idle work picks, the nearest this many single ore-wall mine rows stay direct choices in the build (AIExpedition.Compose
    // moved every one into the expedition list, and the idle work reads only the build)
    public int DirectOres = 4;
    public static readonly IdleWorkParams Default = new IdleWorkParams();

    // the keys of the nearest `max` ore rows (d2: squared distance), nearest first
    public static List<string> NearestOreKeys(IEnumerable<(string key, float d2)> ores, int max)
    {
        var l = new List<(string key, float d2)>();
        if (ores != null) l.AddRange(ores);
        l.Sort((a, b) => a.d2.CompareTo(b.d2));
        var res = new List<string>();
        for (int i = 0; i < l.Count && res.Count < max; i++) if (!res.Contains(l[i].key)) res.Add(l[i].key);
        return res;
    }
}

// 검수 R1 (impl-3-review): one built row as the idle work reads it (the brain fills it from the build; Core decides which are ore).
// With no goal the build offers the visible gathering as gather_group rows (same kind, 2 or more); their item is the first
// member's product — the wall item for a plain wall (WallDirtBlock), Wood for roots, the thing for a break (Mushroom), the ore
// for an ore wall. Only a group whose members are all ore walls is an ore (design 4-3 '보이는 광석').
public sealed class IdleRow
{
    public string Kind = "", Key = "", Item = "", Label = "";
    public int Members, OreWalls;                  // gather_group: its targets, and how many of them are ore walls
    public float Dist;
    public bool HasTile; public int X, Y;          // R-b: the row's tile (the ore range from the idle work's start); none: not limited
}

// what one look of the idle work sees
public sealed class IdleFacts
{
    public float Now;
    public bool InBase;                            // 4-1 · 기지범위-판정-통일: the character is in the main base by the shared judgement (AIShare.InMainBase)
    public Func<string, int> InBag = _ => 0;
    public IList<(int row, string item, bool remembered)> Ores = new List<(int, string, bool)>();
    // 공용생활 R3 2b: the owed deposit store steps at the base (AIPlanner.IdleDeposits; empty outside the base or with nothing owed)
    public IList<(string item, int count, string where)> Deposits = new List<(string, int, string)>();
    public int WaitRow = -1;
    // 검수 반영 3: what the idle work started still runs (an ore being mined, an errand) and the build's
    // 'continue' row — kept, not picked again (the build never offers the running target itself)
    public bool RunningOwn; public int ContRow = -1;
    // 상자분류정리 K7 (design 5-1 · 5-2, U3): inside the base the sort's next take (one misplaced item out of one base chest, for its role
    // chest) — asked only when nothing comes before it (deposit → tidy → sort → wait), so its plan is made only then; null: no sort (off,
    // or the sort says not now). SortTripOn: a trip has takes left and carries no gear — its next take goes before the deposit (one chest's
    // takes, then their deposits); a carried gear goes into its chest at the next look (검수 B10)
    public Func<IdleSortPick> SortTake;
    public bool SortTripOn;
    // 안 쓰는 물건 정리 X2 (design.md 2-5 · 2-9): the bag tidy's store rows in the main base (T3 in the idle work, the 정리 전용 대기 ⑥) —
    // AIShare.TidyIdleRows: the item, how many over, the chest; empty with chest sorting inactive (then nothing below changes). TidyBusy: a report on
    // the way or a trigger waiting, or a tidy errand in flight — no tidy starts then (검수 A1)
    public IList<(string item, int count, string where)> Tidy = new List<(string, int, string)>();
    public bool TidyBusy;
    // the base quick stack (Core/AIQuickStackRules.cs): Busy — a round runs (locks, the press, the landing, the unlock): it stands where
    // it is; Ready — asked only when nothing comes before it and two or more tidy rows are left: this look may start a round
    public bool QuickStackBusy;
    public Func<bool> QuickStackReady;
}

// 상자분류정리 K7: one take of the sort — Count of Item out of the chest From (its where, chest:x,y), for the role chest To
public sealed class IdleSortPick { public string Item = "", From = "", To = ""; public int Count; public bool Gear;
    public int Slot = -1, Variation = -1, Dur = -1; public string GearKey = "";   // 안 쓰는 물건 정리 X7b (5-2): a marked piece's chest slot and the three (-1: by name, as before)
}

public sealed class IdleDecision
{
    public bool InBase; public string By = "";
    public string Action = "wait";                 // wait | gather | deposit | tidy | sort | quickstack | keep (what it started goes on)
    public int Row = -1; public string Item = "";
    public int DepositCount; public string DepositWhere = "";   // 공용생활 R3 2b: the deposit's count and chest
    public IdleSortPick Sort;                      // 상자분류정리 K7: the sort's take (action sort)
    public int TidyCount; public string TidyWhere = "";   // 안 쓰는 물건 정리 X2: the tidy's count and chest (action tidy)
    public string Line => $"IDLE inbase={(InBase ? "y" : "n")} by={By} action={Action}{(Item != "" ? " " + Item : "")}";
}

public sealed class IdleWorkState
{
    public bool Active { get; private set; }
    public string Why { get; private set; } = "";
    public float StartedAt { get; private set; } = -1f;
    public readonly HashSet<string> ShortRaw = new HashSet<string>(StringComparer.Ordinal);   // raw materials the plan was short of (P1, 커밋 5)
    // 공용생활 R3 2b: a deposit in flight; a failed one rests every deposit for GiveFailRestSeconds (the 공용 ledger keeps the entry)
    public bool DepositRunning; public float DepositRestUntil = -1f;
    public void DepositEnded(bool ok, float now, IdleWorkParams P) { DepositRunning = false; if (!ok) DepositRestUntil = now + P.GiveFailRestSeconds; }
    public int PeriodicKeeps { get; private set; } // 검수 반영 3: keeps in a row answered to the periodic look
    bool _lowered;
    // 검수 반영 3: an answer to the periodic look while the idle work runs — keep counts, anything else starts the count over.
    // Returns true when this answer lowers it (the ore mining outside the base becomes standing)
    public bool PeriodicAnswer(string kind, IdleWorkParams P)
    {
        if (!Active) return false;
        if (kind != "keep") { PeriodicKeeps = 0; return false; }
        PeriodicKeeps++;
        if (_lowered || PeriodicKeeps < P.LowerKeeps) return false;
        _lowered = true; return true;
    }
    public bool Lowered(float now, IdleWorkParams P) => Active && (_lowered || StartedAt >= 0f && now - StartedAt >= P.LowerAfterSeconds);
    // R-b: where the idle work started — the tile of its first look (NoteHome keeps the first one until the next Start); the ores
    // farther than P.OreRangeTiles from it are not picked (FarOres: how many the last look left out for that)
    public bool HasHome { get; private set; }
    public int HomeX { get; private set; }
    public int HomeY { get; private set; }
    public int FarOres;
    public void NoteHome(int x, int y) { if (!Active || HasHome) return; HasHome = true; HomeX = x; HomeY = y; }

    readonly Dictionary<string, float> _left = new Dictionary<string, float>(StringComparer.Ordinal);   // 검수 G2: row key → left out until
    public void Leave(string key, float now, IdleWorkParams P) { if (!string.IsNullOrEmpty(key)) _left[key] = now + P.LeaveSeconds; }
    public bool LeftOut(string key, float now) => !string.IsNullOrEmpty(key) && _left.TryGetValue(key, out float until) && now < until;
    // a pick found stale after it was made: its row is left out
    public void LeavePick(IdleDecision d, string key, float now, IdleWorkParams P) => Leave(key, now, P);

    public void Start(string why, float now, IEnumerable<string> shortRaw = null)
    {
        _noted = false; _lastAction = _lastItem = "";
        Active = true; Why = why ?? ""; StartedAt = now; ShortRaw.Clear(); _left.Clear(); PeriodicKeeps = 0; _lowered = false; DepositRunning = false; DepositRestUntil = -1f;
        HasHome = false; HomeX = HomeY = 0; FarOres = 0;
        if (shortRaw != null) foreach (var s in shortRaw) if (!string.IsNullOrEmpty(s)) ShortRaw.Add(s);
    }
    public void Stop(string why) { if (!Active) return; Active = false; Why = why ?? ""; ShortRaw.Clear(); _left.Clear(); DepositRunning = false; }
    // an answer to a report: set / hold end the idle work at once (4-0); keep / ask leave it going. Returns whether it ended.
    public bool Answer(string kind)
    {
        if (!Active) return false;
        if (kind == "set" || kind == "hold") { Stop("답: " + kind); return true; }
        return false;
    }
    // 공용생활 §11 팀 현황 대기 작업 (AIShare.IdleWorkNow → team.members.now "대기 작업: …"): what the idle work does now, in words —
    // "기지 안 기다림" / "기지 밖 CopperOre 캐는 중" / "맡기기 CopperBar→공용 상자"; "" when it does not run
    string _lastAction = "", _lastItem = ""; bool _lastIn, _noted;
    public void Note(IdleDecision d)
    {
        if (d == null) return;
        if (d.Action == "keep" && _noted) return;   // what it started goes on: the words stay
        _noted = true; _lastAction = d.Action ?? ""; _lastItem = d.Item ?? ""; _lastIn = d.InBase;
    }
    public string NowText()
    {
        if (!Active) return "";
        if (!_noted) return "기다림";
        switch (_lastAction)
        {
            case "deposit": return $"맡기기 {_lastItem}→공용 상자";
            case "gather": return $"기지 밖 {_lastItem} 캐는 중";
            case "sort": return "정리";   // 상자분류정리 K7 (6장): only the words '대기 작업: 정리' — the sort's progress is not reported
            case "tidy": return "가방 정리";   // 안 쓰는 물건 정리 X2: T3 (while chest sorting is active)
            case "quickstack": return AIQuickStackRules.DoingText;
            default: return _lastIn ? "기지 안 기다림" : "기지 밖 기다림";
        }
    }
}

public static class AIIdleWork
{
    // 반영 확인 N13: the skill the idle work started (kept over a keep; a continue / wait row starts none)
    public static string RunKeyAfter(string action, string kind, string key, string prev) => action == "keep" ? prev ?? "" : kind == "continue" || kind == "wait" ? "" : key ?? "";
    // 사용자 플레이 3 A2 (사용자 결정 2026-11-10 '호스트 목표 중에도 위쪽 LLM 주기 호출', 2026-11-12 "그렇게 해줘"): with auto off a plan or a
    // goal that ended well left nobody watching after its one end report (Watching false). The idle work starts then too — a real
    // end (done) of something that is reported (a source: a plan, a host /ai goal), no plan or goal running now, auto off (auto on
    // is watched anyway, unchanged), not running already. The end report is the first call; the periodic look follows (Watching).
    public static bool StartAfterDone(bool auto, bool done, bool planActive, bool goalReal, bool idleActive, string source)
        => !auto && done && !planActive && !goalReal && !idleActive && !string.IsNullOrEmpty(source);
    public static bool RunningOwn(string runningKey, string idleRunKey) => !string.IsNullOrEmpty(runningKey) && !string.IsNullOrEmpty(idleRunKey) && runningKey == idleRunKey;
    // 검수 R1 · G2: the ore rows of a build — gather_group rows whose members are all ore walls (not a dirt wall, a root or a
    // mushroom group), not left out now, nearest first (Decide takes a short raw material first, then the nearest)
    // R-b (impl-6): with P, a row with a tile farther than P.OreRangeTiles from where the idle work started (st.HomeX, HomeY) is
    // left out (st.FarOres counts them); no start noted or no tile: not limited
    public static List<(int row, string item, bool remembered)> OreRows(IList<IdleRow> rows, IdleWorkState st, float now, IdleWorkParams P = null)
    {
        var l = new List<(int i, IdleRow r)>();
        if (st != null) st.FarOres = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            // 실기 craftbase-1 s1: one ore wall's own 'mine' row is an ore too (ores 2 tiles apart make no group)
            if (r == null || r.Kind != "gather_group" && r.Kind != "mine" || r.Members <= 0 || r.OreWalls != r.Members || string.IsNullOrEmpty(r.Item)) continue;
            if (st != null && st.LeftOut(r.Key, now)) continue;
            if (P != null && st != null && st.HasHome && r.HasTile && Beyond(r.X, r.Y, st.HomeX, st.HomeY, P.OreRangeTiles)) { st.FarOres++; continue; }
            l.Add((i, r));
        }
        l.Sort((a, b) => a.r.Dist.CompareTo(b.r.Dist));
        var o = new List<(int row, string item, bool remembered)>();
        foreach (var x in l) o.Add((x.i, x.r.Item, (x.r.Label ?? "").StartsWith(AIFieldChoices.RememberedOreLabel, StringComparison.Ordinal)));
        return o;
    }
    static bool Beyond(int x, int y, int hx, int hy, float r) { float dx = x - hx, dy = y - hy; return dx * dx + dy * dy > r * r; }
    // 4-1: inside the base — 기지범위-판정-통일 (2026-11-26, 사용자 결정): the shared base judgement the game read (IdleFacts.InBase), as
    // every other base test; the built shape and the 15 tiles are gone
    public static bool InBase(IdleFacts f, IdleWorkParams P, out string by) { by = "base"; return f.InBase; }

    public static IdleDecision Decide(IdleWorkState st, IdleFacts f, IdleWorkParams P)
    {
        var d = new IdleDecision { InBase = InBase(f, P, out string by), By = by };
        if (!st.Active) return d;
        bool low = st.Lowered(f.Now, P);   // 검수 반영 3: outside the base an ore being mined is not kept, none is picked
        if (f.RunningOwn && f.ContRow >= 0 && !(low && !d.InBase)) { d.Action = "keep"; d.Row = f.ContRow; d.Item = ""; return d; }
        if (d.InBase)
        {
            // a quick stack round that runs comes before everything: it stands until its locks are off
            if (f.QuickStackBusy) { d.Action = "quickstack"; d.Item = ""; return d; }
            // 상자분류정리 K7: a sort trip with takes left (no gear carried) takes its next item out of the same chest before the deposits
            if (f.SortTripOn && f.SortTake != null && !st.DepositRunning && SortPick(d, f)) return d;
            // 공용생활 R3 2b: another's share in the bag goes to the shared chest first
            if (!st.DepositRunning && st.DepositRestUntil <= f.Now && f.Deposits != null)
                foreach (var x in f.Deposits)
                    if (!string.IsNullOrEmpty(x.item) && x.count > 0 && f.InBag(x.item) > 0) { d.Action = "deposit"; d.Item = x.item; d.DepositCount = Math.Min(x.count, f.InBag(x.item)); d.DepositWhere = x.where ?? ""; return d; }
            // the quick stack starts after the deposits, before the tidy's walks
            if (QuickStackPick(d, f, st.DepositRunning)) return d;
            // 안 쓰는 물건 정리 X2 (design 2-5): deposit → tidy (T3) → sort → wait; no rows (off, nothing over): as before
            if (TidyPick(d, f, st.DepositRunning)) return d;
            // 상자분류정리 K7 (5-2): deposit → sort → wait
            if (f.SortTake != null && !st.DepositRunning && SortPick(d, f)) return d;
        }
        else if (!low)
        {
            int pick = -1; string item = "";
            foreach (var o in f.Ores) if (!o.remembered && st.ShortRaw.Contains(o.item)) { pick = o.row; item = o.item; break; }
            if (pick < 0) foreach (var o in f.Ores) if (!o.remembered) { pick = o.row; item = o.item; break; }
            if (pick >= 0) { d.Action = "gather"; d.Row = pick; d.Item = item; return d; }
        }
        d.Action = "wait"; d.Row = f.WaitRow;
        return d;
    }
    // 안 쓰는 물건 정리 X2: the first tidy row with something in the bag — not while a report is on the way or a trigger waits, nor while
    // another errand runs (busy)
    static bool TidyPick(IdleDecision d, IdleFacts f, bool busy)
    {
        if (busy || f.TidyBusy || f.Tidy == null) return false;
        foreach (var x in f.Tidy)
            if (!string.IsNullOrEmpty(x.item) && x.count > 0 && f.InBag(x.item) > 0) { d.Action = "tidy"; d.Item = x.item; d.TidyCount = Math.Min(x.count, f.InBag(x.item)); d.TidyWhere = x.where ?? ""; return true; }
        return false;
    }
    // 안 쓰는 물건 정리 X2 (design 2-9 ⑥): the 정리 전용 대기 — the tidy rows only (no deposit, sort, ore, wait walk): tidy or none
    public static IdleDecision DecideTidyOnly(TidyWaitState st, IdleFacts f, IdleWorkParams P)
    {
        var d = new IdleDecision { InBase = InBase(f, P, out string by), By = by, Action = "none" };
        if (st == null || !st.Active || !d.InBase) return d;
        if (f.QuickStackBusy) { d.Action = "quickstack"; d.Item = ""; return d; }
        if (QuickStackPick(d, f, st.Running)) return d;
        if (!TidyPick(d, f, st.Running)) { d.Action = "none"; d.Item = ""; }
        return d;
    }
    // the base quick stack's turn: nothing of the tidy runs, no owed deposit row is left in the bag, two or more tidy rows — then the
    // game side is asked whether a round may start now
    static bool QuickStackPick(IdleDecision d, IdleFacts f, bool busy)
    {
        if (busy || f.TidyBusy || f.QuickStackReady == null || f.Tidy == null || f.Tidy.Count < AIQuickStackRules.MinGain) return false;
        if (f.Deposits != null) foreach (var x in f.Deposits) if (!string.IsNullOrEmpty(x.item) && x.count > 0 && f.InBag(x.item) > 0) return false;
        bool ready;
        try { ready = f.QuickStackReady(); } catch { ready = false; }
        if (!ready) return false;
        d.Action = "quickstack"; d.Item = ""; return true;
    }
    static bool SortPick(IdleDecision d, IdleFacts f)
    {
        IdleSortPick p = null;
        try { p = f.SortTake(); } catch { p = null; }
        if (p == null || string.IsNullOrEmpty(p.Item) || p.Count <= 0) return false;
        d.Action = "sort"; d.Sort = p; d.Item = p.Item; return true;
    }
}
