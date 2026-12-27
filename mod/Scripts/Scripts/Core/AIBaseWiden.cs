// AIBaseWiden — 기지 넓히기 W1 (계획 2026-11-17-기지넓히기 plan.md 2.1 · 2.2 · 2.3 · 2.7 · 2.8 · 2.9; ①단계 설계 6A.4 · 6A.6): the rules
// of carrying out a widen dig job (BasePlanDig) — Unity-free, core-tests BASEWIDEN. The game side (AIBaseWidenRun, W2) only acts on them.
//   Clock        the job's state each look: planned (nobody yet) → doing (a worker claimed it, or a tile dug) → paused (no worker and
//                nothing for 2 min: S4's OpenDigs gives it no more, the edge fill is on again) → stopped no_worker (no tile dug for
//                30 min, no try of the widening); todo empty → done (a tile dug) or stopped tools / skipped (none dug). With digging
//                off (baseplan-dig.off, HEAD H5) a job is left open: paused at most, never stopped by the clock
//   Pick         who digs (HEAD H1 · H2): one worker a job; a member waiting for the job's key (a slot's widening, a farm worker for
//                the farm key) first; when none such could take it for 2 min, the nearest member in the base. Left out: not in the
//                world or the base, a fight, down, danger, another skill (a move included), a goal with a wall limit, resting after
//                three failed starts, a pickaxe that breaks no tile of the job
//   NextFor      the worker's next tile: AIBaseDigRules.Next (4-next to the base ∪ dug, not claimed by another, nearest) over the
//                todo tiles not left out for now and breakable by this worker's pickaxe
//   TileFailed   6 s no progress, no stand, the walk not there in 60 s: left out 3 min, the second time skipped; Recheck: skipped
//   Prune        tiles no member can break (the best pickaxe) skipped (tools), tiles not reached from the base through the job skipped
//   WorkerFailed a worker that could not start for the same reason: tried again after 1 · 3 · 10 min, then it rests 30 min
//   HostStop     '/ai base 캐기 멈춤': every open job stopped (host: no try), the dug tiles stay in the base
//   words        the start notice (what for, the direction, the tiles, the stop command), the progress line
// 1차 X1 (plan-6 3.1 · 3.2-4 · 4.2 X1): the steps after the dig — phase dig → seal → door → (edge) → store → done. Behind SealFlow (false
// until X6): every way a dig ends (Finish · Clock no_worker · dig_off · no facts · HostStop) goes to EndDig — a job with dug tiles goes on
// to seal, none dug stops as before; with the flag off they are as before. Clock · Finish never end a job after its dig (phase ≠ dig);
// the clock of the steps after (2 min paused, seal 30 min notice, door 30 min → open + door_wait, edge 5 min, store 10 min → door_store),
// Pick's turn (① the worker ② the worker before (3 s – 2 min after its turn) ③ a waiting member ④ the nearest after 2 min; seal short of
// blocks: only a member with them), NextStep (the build's steps; a step not built yet → the next one or done; seal_fail after 30 min not
// counted), the job's snapshot (area · base0 · rim0 · exits0 · parts0) and an old job's stand-ins (AreaOf · Base0Of).
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>What the game sees of one member for the widen worker pick (W2 fills it once a look).</summary>
public sealed class WidenMember
{
    public string Name = "";
    public bool InWorld = true, InBase, Combat, Down, Danger, Busy, Limit;
    public bool Waiting;          // waits for the job's key now (a base item's slot being widened, a farm worker for the farm key)
    public int Pick;              // its mining damage (20 bare hands + its best pickaxe)
    public int Blocks;            // 1차 X1 (plan-6 3.2-4): the natural wall blocks in its bag and the base chests it knows (seal short of blocks)
    public int Doors;             // 1차 X4 (plan-6 3.5 ③): the doors in its bag (another member with one takes the work)
    public bool EdgePlan;         // 1차 X4 (plan-6 3.8): it has an edge plan (AIEdge) — the door step goes on to edge
    public bool Idle;             // X15 (HEAD 2026-11-19): it has no goal now (a door_wait's craft goal is given only to such a member); review-impl2 꼭C 답3: nor a plan of the upper LLM running (never cut: given when its work ends)
    public HashSet<string> Stations;   // review-impl2 하C: the station kinds it knows (its view and memory; ObjectID names) — a never judged on every member's
    public float X, Y;
    public bool Stale;            // 고침1 (2026-11-20): its own look is older than 3 s (taken as busy) — only for the nobody-picked line
    public bool Host;             // 고침2 (사용자 결정 2026-11-20 "호스트가 시킨 일을 하는 도중에는 안 끌어가게 해"): it works what the host asked now (a /ai goal, or a goal / plan carrying a followed host instruction) — no widen work taken (Can, FreeNow, door_wait)
}

/// <summary>The widen run's memory, one a world (not saved: a restart takes the job up again from base-plan.json).</summary>
public sealed class WidenState
{
    public readonly AIBaseDigRules.Claims Claims = new AIBaseDigRules.Claims();
    readonly Dictionary<string, string> _worker = new Dictionary<string, string>(StringComparer.Ordinal);            // job → member
    readonly Dictionary<string, long> _active = new Dictionary<string, long>(StringComparer.Ordinal);                // job → last claim / work (unix)
    readonly Dictionary<string, long> _noWaiter = new Dictionary<string, long>(StringComparer.Ordinal);              // job → since no waiting member could take it
    readonly Dictionary<string, (int n, long until)> _tile = new Dictionary<string, (int n, long until)>(StringComparer.Ordinal);   // "job|x|y"
    readonly Dictionary<string, (string why, int n, long next, long rest)> _member = new Dictionary<string, (string why, int n, long next, long rest)>(StringComparer.Ordinal);

    public string Worker(string job) => _worker.TryGetValue(job ?? "", out var m) ? m : null;
    public string JobOf(string member) { foreach (var kv in _worker) if (kv.Value == member) return kv.Key; return null; }
    public long Active(string job) => _active.TryGetValue(job ?? "", out long a) ? a : 0;
    internal void SetWorker(string job, string member, long unix) { _worker[job] = member; _active[job] = unix; _noWaiter.Remove(job); }
    internal void Touch(string job, long unix) { _active[job] = unix; }
    internal bool DropWorker(string job) => _worker.Remove(job ?? "");
    internal long NoWaiterSince(string job, long unix) { if (!_noWaiter.TryGetValue(job, out long s)) _noWaiter[job] = s = unix; return s; }
    internal void Waiter(string job) => _noWaiter.Remove(job);
    /// <summary>고침1: since when no waiting member could take the job (0: not counting) — read only, for the nobody-picked line.</summary>
    public long NoWaiterAt(string job) => _noWaiter.TryGetValue(job ?? "", out long s) ? s : 0;
    static string TK(string job, (int x, int y) t) => job + "|" + t.x.ToString(CultureInfo.InvariantCulture) + "|" + t.y.ToString(CultureInfo.InvariantCulture);
    public bool TileOut(string job, (int x, int y) t, long unix) => _tile.TryGetValue(TK(job, t), out var v) && v.until > unix;
    internal int TileFail(string job, (int x, int y) t, long until) { _tile.TryGetValue(TK(job, t), out var v); _tile[TK(job, t)] = (v.n + 1, until); return v.n + 1; }
    internal void TileClear(string job, (int x, int y) t) => _tile.Remove(TK(job, t));
    public bool Resting(string member, long unix) => _member.TryGetValue(member ?? "", out var v) && (v.rest > unix || v.next > unix);
    internal (string why, int n, long next, long rest) MemberFails(string member) => _member.TryGetValue(member ?? "", out var v) ? v : ("", 0, 0, 0);
    internal void SetMemberFails(string member, (string why, int n, long next, long rest) v) => _member[member ?? ""] = v;
    internal void MemberOk(string member) => _member.Remove(member ?? "");
    // 1차 X1: the worker before (its turn ended or a fight let it go — plan-6 3.2-3 · 4), the Ctx null watch (3.1 no_facts), the edge plans
    readonly Dictionary<string, (string member, long unix)> _prev = new Dictionary<string, (string member, long unix)>(StringComparer.Ordinal);
    readonly Dictionary<string, long> _noFacts = new Dictionary<string, long>(StringComparer.Ordinal);
    public (string member, long unix) Prev(string job) => _prev.TryGetValue(job ?? "", out var v) ? v : (null, 0);
    internal void SetPrev(string job, string member, long unix) => _prev[job ?? ""] = (member, unix);
    /// <summary>고침2 (검수 중 1): the member is no job's worker before any more (the host's stop — not taken again by ② a second later).</summary>
    internal void DropPrev(string member) { var l = new List<string>(); foreach (var kv in _prev) if (kv.Value.member == member) l.Add(kv.Key); foreach (var j in l) _prev.Remove(j); }
    // 고침3: the nobody-picked line said last for each job (its key) — said again only when it changes; a pick made forgets it
    readonly Dictionary<string, string> _noPick = new Dictionary<string, string>(StringComparer.Ordinal);
    internal bool NoPickNew(string job, string key) { if (_noPick.TryGetValue(job ?? "", out var k) && k == key) return false; if (_noPick.Count > 64) _noPick.Clear(); _noPick[job ?? ""] = key; return true; }
    public void NoPickForget(string job) => _noPick.Remove(job ?? "");
    // 고침4 (⑨′ d7): the walls each job's seal put up (job → tiles) and when the job ended (absent: open) — a walk that fills takes them as dig-fill cells (closed way first, filled once opened)
    // (AIBasePlan → TunnelSkill.WidenSealWalls) while the job is open and SealWallKeepSeconds after it ended; the walled count of the notice
    readonly Dictionary<string, HashSet<(int x, int y)>> _sealWalls = new Dictionary<string, HashSet<(int x, int y)>>(StringComparer.Ordinal);
    readonly Dictionary<string, long> _sealEnd = new Dictionary<string, long>(StringComparer.Ordinal);
    readonly Dictionary<string, int> _sealProgress = new Dictionary<string, int>(StringComparer.Ordinal);
    public void SealWalled(string job, (int x, int y) t)
    {
        job = job ?? "";
        if (!_sealWalls.TryGetValue(job, out var walls)) _sealWalls[job] = walls = new HashSet<(int x, int y)>();
        if (walls.Add(t)) _sealProgress[job] = SealProgress(job) + 1;
        _sealEnd.Remove(job);
    }
    public int SealWallCount(string job) => _sealWalls.TryGetValue(job ?? "", out var h) ? h.Count : 0;
    // The pathfinding cache expires after the job ends. Keep its completed work in the queue's progress count.
    internal int SealProgress(string job) => _sealProgress.TryGetValue(job ?? "", out int count) ? count : 0;
    public List<(int x, int y)> SealWallTiles(string job) =>
        _sealWalls.TryGetValue(job ?? "", out var h) ? new List<(int x, int y)>(h) : new List<(int x, int y)>();
    // The actual wall targets across the seal counts — at the seal's end their live walls are recorded.
    public readonly Dictionary<string, HashSet<(int x, int y)>> SealTargets = new Dictionary<string, HashSet<(int x, int y)>>(StringComparer.Ordinal);
    public void SealEnded(string job, long unix) { if (_sealWalls.ContainsKey(job ?? "") && !_sealEnd.ContainsKey(job ?? "")) _sealEnd[job ?? ""] = unix; }
    /// <summary>고침4: the seal walls that are dig-fill cells of a walk now — the open jobs' and those of jobs ended less than SealWallKeepSeconds ago (older ones forgotten).</summary>
    /// 고침4 검수 하1: open — whether a job is still open (null: not asked); one closed by a way that told no end (the base moved, a look, Apply)
    /// starts its 30 min now.
    public HashSet<(int x, int y)> SealWallsNow(long unix, Func<string, bool> open = null)
    {
        var r = new HashSet<(int x, int y)>(); List<string> old = null;
        if (open != null) foreach (var j in _sealWalls.Keys) if (!_sealEnd.ContainsKey(j) && !open(j)) (old ?? (old = new List<string>())).Add(j);
        if (old != null) { foreach (var j in old) _sealEnd[j] = unix; old = null; }
        foreach (var kv in _sealWalls)
        {
            if (_sealEnd.TryGetValue(kv.Key, out long e) && unix - e >= AIBaseWiden.SealWallKeepSeconds) { if (old == null) old = new List<string>(); old.Add(kv.Key); continue; }
            r.UnionWith(kv.Value);
        }
        if (old != null) foreach (var j in old) { _sealWalls.Remove(j); _sealEnd.Remove(j); }
        return r;
    }
    internal long NoFactsSince(string job, long unix) { if (!_noFacts.TryGetValue(job ?? "", out long s)) _noFacts[job ?? ""] = s = unix; return s; }
    internal void FactsOk(string job) => _noFacts.Remove(job ?? "");
    /// <summary>A member has an edge plan (AIEdge) now — the door step goes on to edge (the game sets it each look).</summary>
    public bool EdgePlans;
    // 1차 X4 (plan-6 3.8 · 3.5 ⑥): the edge step's members still to repick (job → members) and the jobs whose door step tried its one craft
    public readonly Dictionary<string, HashSet<string>> EdgeTable = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    public readonly HashSet<string> CraftTried = new HashSet<string>(StringComparer.Ordinal);
    public readonly HashSet<string> StoreRan = new HashSet<string>(StringComparer.Ordinal);   // 1차 X5 (plan-6 3.9 결정 21): the store step's one turn ran
    // 1차 X3 (plan-6 3.12 · 3.9): each job's last seal count — its R (the placing hook) and the tiles still to wall (KeepFor)
    public readonly Dictionary<string, List<(int x, int y)>> LastR = new Dictionary<string, List<(int x, int y)>>(StringComparer.Ordinal);
    public readonly Dictionary<string, int> SealLeft = new Dictionary<string, int>(StringComparer.Ordinal);
    // X12 (review-impl1 꼭5): the store step's skill last waited for the host's open chest (job → unix) — the 10 min end is not counted meanwhile
    public readonly Dictionary<string, long> StoreWaitAt = new Dictionary<string, long>(StringComparer.Ordinal);
    // X13 (review-impl1 하3 · 하12): a far member's next edge repick ("job|member" → unix); when a restart's lost edge table was first missed
    public readonly Dictionary<string, long> EdgeNext = new Dictionary<string, long>(StringComparer.Ordinal), EdgeTableWait = new Dictionary<string, long>(StringComparer.Ordinal);
    public void Clear() { SealTargets.Clear(); _sealWalls.Clear(); _sealEnd.Clear(); _sealProgress.Clear(); _noPick.Clear(); StoreWaitAt.Clear(); EdgeNext.Clear(); EdgeTableWait.Clear(); _worker.Clear(); _active.Clear(); _noWaiter.Clear(); _tile.Clear(); _member.Clear(); _prev.Clear(); _noFacts.Clear(); EdgePlans = false; LastR.Clear(); SealLeft.Clear(); EdgeTable.Clear(); CraftTried.Clear(); StoreRan.Clear(); }
}

public static partial class AIBaseWiden
{
    public const long PauseSeconds = 120;          // 6A.6: no worker and nothing done for 2 min → paused
    public const long StopSeconds = 30 * 60;       // 6A.6: no tile dug for 30 min → stopped (no_worker)
    public const long WaiterSeconds = 120;         // H1: no waiting member could take it for 2 min → the nearest member in the base
    public const long TileOutSeconds = 180;        // 2.9: a tile that failed is left out 3 min (the second time: skipped)
    public const long RestSeconds = 30 * 60;       // 2.9: a worker that failed to start 3 times (after 1 · 3 · 10 min) rests 30 min
    public const int TurnTiles = 6;                // 2.2 (D1 6A.4): tiles dug in one turn, then back to the step boundary
    public const string StopCommand = "/ai base 캐기 멈춤";
    public const string FarmKey = SignalNow.FarmKey;   // the farm signal's key (its waiting member: a farm worker with no tile left)
    public static readonly long[] RetryGaps = AIBasePlanMove.RetryGaps;   // 2.9: ②'s 1 · 3 · 10 min

    // 1차 X1 (plan-6 3.1): the phases and the switch
    public const string PhDig = "dig", PhSeal = "seal", PhDoor = "door", PhEdge = "edge", PhStore = "store", Done = "done";
    /// <summary>plan-6 3.1 '전환 깃발': false until X6 — every way a dig ends is as before (put_back read and written as it is).</summary>
    public static bool SealFlow = true;   // X6: on
    /// <summary>plan-6 4.2 하4 '중간 빌드 임시 처리': the steps after dig this build carries out (X1 · X2: none — X3 seal, X4 door · edge, X5 store).</summary>
    public static readonly HashSet<string> Built = new HashSet<string>(StringComparer.Ordinal) { PhSeal, PhDoor, PhEdge, PhStore };   // X3: seal · X4: door · edge · X5: store (every step: the temporary table is no more)
    public const string DigOff = "dig_off", NoFacts = "no_facts", SealFail = "seal_fail";
    public const long SealNoticeSeconds = 30 * 60, DoorSeconds = 30 * 60, EdgeSeconds = 5 * 60, StoreSeconds = 10 * 60, FailSeconds = 30 * 60;
    public const long NoFactsSeconds = 120;                    // 3.1: Ctx null 2 min with tiles open to the outside → seal
    public const long TurnGapSeconds = 3, PrevSeconds = 120;   // 3.2-3 · 4: the worker before is not taken for 3 s after its turn, then first up to 2 min
    public const long SealWallKeepSeconds = 30 * 60;           // 고침4 (⑨′ d7): a seal wall stays a dig-fill cell of the walks 30 min after its job ended (then a plain wall unless the band or the edge watch has it)
    public static readonly long[] DoorWaitGaps = { 60, 3 * 60, 10 * 60, 30 * 60, 60 * 60 };   // 3.7: the full looks of a door spot left open

    // ------------------------------------------------------------------ the job and its tiles

    public static IEnumerable<(int x, int y)> Tiles(IEnumerable<(int y, int x0, int x1)> runs)
    {
        foreach (var r in runs) for (int x = Math.Min(r.x0, r.x1); x <= Math.Max(r.x0, r.x1); x++) yield return (x, r.y);
    }

    /// <summary>The job carried out now: the first open one (planned · doing · paused) of the record — one at a time (H2). null: none.</summary>
    public static BasePlanDig Job(BasePlanRecord r) => r?.Digs.Find(d => d.Open);

    /// <summary>A new planned job of the record (the next free d&lt;n&gt; id, the record's generation) — not added yet (the test command, H8).</summary>
    public static BasePlanDig NewJob(BasePlanRecord r, string forZone, long unix)
    {
        int n = 0;
        if (r != null) foreach (var x in r.Digs) if (x.Id.StartsWith("d", StringComparison.Ordinal) && int.TryParse(x.Id.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) && k > n) n = k;
        return new BasePlanDig { Id = "d" + (n + 1).ToString(CultureInfo.InvariantCulture), For = forZone ?? "", Gen = r?.Gen ?? 0, Unix = unix, State = BasePlanDig.Planned };
    }
    /// <summary>The job's todo as joined rows of these tiles.</summary>
    public static void SetTodo(BasePlanDig d, IEnumerable<(int x, int y)> tiles) { d.Todo.Clear(); d.Todo.AddRange(AIBasePlanRules.ToRuns(tiles)); }

    /// <summary>The job's tiles dug and in all (dug + todo): the progress words "n/m칸".</summary>
    public static (int dug, int all) Progress(BasePlanDig d)
    {
        if (d == null) return (0, 0);
        int dug = 0, todo = 0;
        foreach (var _ in Tiles(d.Dug)) dug++;
        foreach (var _ in Tiles(d.Todo)) todo++;
        return (dug, dug + todo);
    }

    /// <summary>The earliest queued job after which a fitting slot can open, and the physical progress up to it.</summary>
    public static (int dug, int all, int progress) SlotDigProgress(BasePlanRecord rec, WidenState state, IList<BasePlanSlot> slots, ICollection<BasePlanSlot> accessBlocked = null)
    {
        if (rec == null || slots == null || slots.Count == 0) return (0, 0, 0);
        var required = new int[slots.Count];
        for (int j = 0; j < rec.Digs.Count; j++)
        {
            var d = rec.Digs[j];
            if (!d.Open) continue;
            var blocked = new HashSet<(int x, int y)>(Tiles(d.Todo));
            AddNoPlaceTiles(d, state, blocked);
            for (int i = 0; i < slots.Count; i++)
                if (AIBasePlanSlots.Digging(slots[i], blocked) || accessBlocked?.Contains(slots[i]) == true && DiggingAccess(d, slots[i])) required[i] = j + 1;
        }
        int end = 0;
        foreach (int job in required)
            if (job > 0 && (end == 0 || job < end)) end = job;
        if (end == 0) return (0, 0, 0);
        int progress = 0;
        for (int i = 0; i < end; i++)
        {
            var d = rec.Digs[i];
            progress += Progress(d).dug + (state?.SealProgress(d.Id) ?? 0);
        }
        var p = Progress(rec.Digs[end - 1]);
        return (p.dug, p.all, progress);
    }

    public static bool DiggingAccess(BasePlanRecord rec, BasePlanSlot slot) =>
        rec != null && rec.Digs.Exists(d => DiggingAccess(d, slot));

    static bool DiggingAccess(BasePlanDig dig, BasePlanSlot slot)
    {
        if (!dig.Open || dig.Phase != PhDig || dig.Todo.Count == 0 || dig.Dug.Count == 0) return false;
        if (dig.For != AIBasePlanSlots.KindOf(slot.Item) && dig.For != "") return false;
        var dug = new HashSet<(int x, int y)>(Tiles(dig.Dug));
        return AIBasePlanSlots.Digging(slot, dug);
    }

    static void Remove(List<(int y, int x0, int x1)> runs, (int x, int y) t)
    {
        var l = new List<(int x, int y)>(Tiles(runs)); l.Remove(t);
        runs.Clear(); runs.AddRange(AIBasePlanRules.ToRuns(l));
    }

    // ------------------------------------------------------------------ the clock (6A.6)

    /// <summary>
    /// Each look: the job's state as time goes. Returns what changed ("" nothing): "paused", "stopped no_worker", "done",
    /// "stopped tools" / "stopped skipped". digOn false (HEAD H5): left open — paused at most, never stopped by the clock.
    /// since: when this session first looked (the game off for hours does not stop a job at its first look: D5 이어 가기).
    /// </summary>
    public static string Clock(BasePlanDig d, WidenState s, long unix, bool digOn = true, long since = 0, BasePlanRecord rec = null)
    {
        if (d == null || !d.Open) return "";
        if (d.Phase != PhDig) return ClockAfter(d, s, unix, since, rec);   // 1차 X1 (plan-6 3.1 하1): the steps after the dig never Finish
        if (d.Todo.Count == 0) { StepEnd(d, s, unix); return Finish(d, unix); }   // 고침4 검수 중1: the todo emptied by its failures — the worker before kept for the seal
        long last = Math.Max(Math.Max(d.Unix, d.LastDugUnix), since);
        if (digOn && unix - last >= StopSeconds)
        {
            if (SealFlow) return EndDig(d, s, BasePlanDig.NoWorker, unix);   // 3.1: dug tiles → seal (결정 6: '일꾼 없음' in its skips), none → stopped no_worker
            Release(d, s);
            d.State = BasePlanDig.Stopped; d.StopWhy = BasePlanDig.NoWorker;
            return "stopped " + BasePlanDig.NoWorker;
        }
        if (!digOn && SealFlow && d.Opened.Count > 0) return EndDig(d, s, DigOff, unix);   // 3.1 하2: dig.off with tiles open to the outside → seal
        // nothing done for 2 min (the worker's skill touches the job every second while it runs; a worker that went off lets it pause)
        if (d.State == BasePlanDig.Doing && unix - Math.Max(Math.Max(s.Active(d.Id), d.LastDugUnix), since) >= PauseSeconds)
        {
            StepEnd(d, s, unix);   // 고침4 (⑨′ d6): paused — its worker the worker before, taken up again by ② when it can (no 2 min wait after a tile left out)
            d.State = BasePlanDig.Paused;
            return "paused";
        }
        return "";
    }

    /// <summary>Todo empty: done when a tile was dug; else stopped — tools when every skip was for the pickaxe, skipped otherwise. "" when todo is not empty.</summary>
    /// 1차 X1 (plan-6 3.1 하1): only while the job digs (phase dig); with SealFlow a job with dug tiles goes on to seal ("seal"). unix: when (0: its last dug time).
    public static string Finish(BasePlanDig d, long unix = 0)
    {
        if (d == null || !d.Open || d.Todo.Count > 0 || d.Phase != PhDig) return "";
        if (SealFlow && d.Dug.Count > 0) return EndDig(d, null, "", unix != 0 ? unix : Math.Max(d.Unix, d.LastDugUnix));
        if (d.Dug.Count > 0) { d.State = BasePlanDig.Done; d.StopWhy = ""; return "done"; }
        bool tools = d.Skip.Count > 0 && d.Skip.TrueForAll(k => (k.Why ?? "").StartsWith("도구 부족", StringComparison.Ordinal));
        d.State = BasePlanDig.Stopped; d.StopWhy = tools ? BasePlanDig.Tools : BasePlanDig.AllSkipped;
        return "stopped " + d.StopWhy;
    }

    // ------------------------------------------------------------------ the worker (H1 · H2)

    static bool Can(WidenMember m, WidenState s, int minReduction, long unix) =>
        m != null && m.InWorld && m.InBase && !m.Combat && !m.Down && !m.Danger && !m.Busy && !m.Host && !m.Limit && m.Pick > minReduction && !s.Resting(m.Name, unix);   // 고침2: not while it works what the host asked
    // 1차 X1 (plan-6 3.4): after the dig no pickaxe is asked; seal short of blocks (P4) — only a member with them
    static bool CanStep(BasePlanDig d, WidenMember m, WidenState s, int minReduction, long unix) =>
        Can(m, s, d.Phase == PhDig ? minReduction : -1, unix) && (d.Phase != PhSeal || d.SealShort <= 0 || m.Blocks >= d.SealShort);

    /// <summary>
    /// Who digs the job now (one worker a job): its worker while that one is in the world; else a member waiting for the job's key
    /// that can take it (the nearest to at); none such for 2 min → the nearest member in the base that can. minReduction: the
    /// smallest wall reduction of the job's todo tiles (a pickaxe not above it breaks none). null: nobody now.
    /// </summary>
    /// 1차 X1 (plan-6 3.2-4): ① its worker ② the worker before — not for 3 s after its turn, then first up to 2 min when it can (after a fight
    /// too) ③ a waiting member ④ after 2 min the nearest. After the dig no pickaxe is asked; seal short of blocks (P4): only a member that
    /// has them (bag + base chests it knows ≥ short) — none: nobody (no failed start counted), one: taken without the 2 min wait.
    public static string Pick(BasePlanDig d, WidenState s, IList<WidenMember> members, int minReduction, long unix, float atX, float atY)
    {
        if (d == null || !d.Open || members == null) return null;
        bool shortOf = d.Phase == PhSeal && d.SealShort > 0;
        string w = s.Worker(d.Id);
        if (w != null)
        {
            var wm = Find(members, w);
            // 고침3 (검수 하1): the worker on the host's work (its skill gone, the record left) never starts again — its turn ends as the let go does
            if (wm != null && wm.InWorld && wm.Host) { TurnEnd(d, s, w, unix); return null; }
            if (wm != null && wm.InWorld && (!shortOf || wm.Blocks >= d.SealShort)) return w;
            Release(d, s);
        }
        var pv = s.Prev(d.Id);
        if (pv.member != null && unix - pv.unix < TurnGapSeconds) return null;
        if (pv.member != null && unix - pv.unix <= PrevSeconds) { var pm = Find(members, pv.member); if (pm != null && CanStep(d, pm, s, minReduction, unix)) { s.Waiter(d.Id); return pm.Name; } }
        WidenMember best = null; float bd = float.MaxValue;
        foreach (var m in members) if (m.Waiting && CanStep(d, m, s, minReduction, unix)) { float dd = Dist(m, atX, atY); if (dd < bd) { bd = dd; best = m; } }
        if (best != null) { s.Waiter(d.Id); return best.Name; }
        if (!shortOf && unix - s.NoWaiterSince(d.Id, unix) < WaiterSeconds) return null;
        foreach (var m in members) if (CanStep(d, m, s, minReduction, unix)) { float dd = Dist(m, atX, atY); if (dd < bd) { bd = dd; best = m; } }
        return best?.Name;
    }
    /// <summary>1차 (plan-6 3.2-3 · 4): the worker let go at its turn's end (or a fight): released, and it is the worker before (② of Pick).</summary>
    /// <summary>
    /// 고침4 (⑨′ 12-4, plan-6 3.2-4 ②): a step of the job ended (seal → door → …, a step's clock, the 2 min pause) with the job going on — its
    /// worker becomes the worker before, so ② takes it up again after the 3 s gap with no 2 min wait; no worker: released only, an earlier
    /// worker-before record kept.
    /// </summary>
    public static void StepEnd(BasePlanDig d, WidenState s, long unix)
    {
        if (d == null || s == null) return;
        string w = s.Worker(d.Id);
        if (w != null) TurnEnd(d, s, w, unix); else Release(d, s);
    }
    public static void TurnEnd(BasePlanDig d, WidenState s, string member, long unix)
    {
        if (d == null || s == null) return;
        Release(d, s);
        if (!string.IsNullOrEmpty(member)) s.SetPrev(d.Id, member, unix);
    }
    static WidenMember Find(IList<WidenMember> l, string name) { foreach (var m in l) if (m.Name == name) return m; return null; }

    /// <summary>
    /// 고침1 (조사 2026-11-20 4절 줄 A): why Pick named nobody for an open job — read after Pick, nothing changed. key: the same words without
    /// the clocks (said again only when it changes); line: with them. Each member: the first of Can's checks it fails (out of the world,
    /// stale look, out of the base, combat, down, danger, host work (고침2), limit, pickaxe, resting / retry wait), else seal short of blocks,
    /// else busy, else ok (busy · ok one code in the key). (null, null): no open job, or 고침3 (HEAD, 검수 중 1) the 3 s gap after a turn — a
    /// wait planned, not a why (a line every turn otherwise).
    /// </summary>
    public static (string key, string line) NoPickWhy(BasePlanDig d, WidenState s, IList<WidenMember> members, int minReduction, long unix)
    {
        if (d == null || !d.Open || s == null || members == null) return (null, null);
        var pv = s.Prev(d.Id);
        if (pv.member != null && unix - pv.unix < TurnGapSeconds) return (null, null);
        string head = $"{d.Phase} {d.Id}: nobody picked";
        bool shortOf = d.Phase == PhSeal && d.SealShort > 0;
        int minRed = d.Phase == PhDig ? minReduction : -1;
        long at = s.NoWaiterAt(d.Id);
        bool wait = !shortOf && at != 0 && unix - at < WaiterSeconds;
        var k = new System.Text.StringBuilder(); var l = new System.Text.StringBuilder();
        k.Append(d.Phase).Append('|').Append(d.Id).Append('|').Append(wait ? "wait" : "none");
        l.Append(head);
        string sep = " (";
        if (wait) { l.Append(sep).Append($"wait {WaiterSeconds / 60}min for a waiting member: {WaiterSeconds - (unix - at)}s left"); sep = " | "; }
        if (d.Phase == PhDig) { l.Append(sep).Append($"minRed {minReduction}"); sep = " | "; }
        if (shortOf) { l.Append(sep).Append($"seal short {d.SealShort}"); sep = " | "; }
        if (sep != " (") l.Append(')');
        l.Append(" —");
        if (members.Count == 0) { k.Append("|no member"); l.Append(" no member"); }
        bool first = true;
        for (int i = 0; i < members.Count; i++)
        {
            var m = members[i]; if (m == null) continue;
            string code, said;
            var f = s.MemberFails(m.Name);
            // 고침2 (검수 하1): busy last, and busy · ok one code in the key — a member's skill boundaries do not say the line again
            if (!m.InWorld) code = said = "out of world";
            else if (m.Stale) code = said = "stale(no look 3s)";
            else if (!m.InBase) code = said = "out of base";
            else if (m.Combat) code = said = "combat";
            else if (m.Down) code = said = "down";
            else if (m.Danger) code = said = "danger";
            else if (m.Host) code = said = "host";
            else if (m.Limit) code = said = "limit";
            else if (m.Pick <= minRed) { code = "pick"; said = $"pick {m.Pick}<={minRed}"; }
            else if (f.rest > unix) { code = "rest"; said = $"rest {(f.rest - unix + 59) / 60}m"; }
            else if (f.next > unix) { code = "retry"; said = $"retry {f.next - unix}s ({f.why})"; }
            else if (shortOf && m.Blocks < d.SealShort) { code = "blocks"; said = $"blocks {m.Blocks}<{d.SealShort}"; }
            else if (m.Busy) { code = "free"; said = "busy"; }
            else { code = "free"; said = m.Waiting ? "ok(waiting)" : "ok"; }
            k.Append('|').Append(m.Name).Append(':').Append(code);
            l.Append(first ? " " : " · ").Append(m.Name).Append(": ").Append(said);
            first = false;
        }
        return (k.ToString(), l.ToString());
    }
    /// <summary>고침3: the nobody-picked line to say now, or null — NoPickWhy's words, said again only when its key changes (a pick made forgets
    /// it: WidenState.NoPickForget). The game's one caller logs it.</summary>
    public static string NoPickSay(BasePlanDig d, WidenState s, IList<WidenMember> members, int minReduction, long unix)
    {
        var w = NoPickWhy(d, s, members, minReduction, unix);
        return w.key != null && s.NoPickNew(d.Id, w.key) ? w.line : null;
    }
    static float Dist(WidenMember m, float x, float y) => (m.X - x) * (m.X - x) + (m.Y - y) * (m.Y - y);

    /// <summary>The middle of the job's todo tiles (where Pick measures from; the base point when none).</summary>
    public static (float x, float y) Middle(BasePlanDig d, int bx, int by)
    {
        float sx = 0, sy = 0; int n = 0;
        foreach (var t in Tiles(d?.Todo ?? new List<(int y, int x0, int x1)>())) { sx += t.x; sy += t.y; n++; }
        return n == 0 ? (bx, by) : (sx / n, sy / n);
    }

    /// <summary>The smallest wall reduction of the todo tiles (reductionAt null or no tile known: 0 — bare hands break it).</summary>
    public static int MinReduction(BasePlanDig d, Func<int, int, int?> reductionAt)
    {
        int best = int.MaxValue;
        // R 고침 2 꼭1: a pending put-back needs no pickaxe — only the tiles still to dig count (none: bare hands do)
        if (d != null && reductionAt != null) foreach (var t in Tiles(d.Todo)) { var r = reductionAt(t.x, t.y); if (r.HasValue && r.Value < best) best = r.Value; }
        return best == int.MaxValue ? 0 : best;
    }

    /// <summary>The member takes the job: its worker, doing (planned · paused → doing).</summary>
    public static void Claim(BasePlanDig d, WidenState s, string member, long unix)
    {
        if (d == null || !d.Open) return;
        s.SetWorker(d.Id, member, unix);
        d.State = BasePlanDig.Doing;
    }
    /// <summary>The worker is at it (its skill runs): the 2 min pause counted from now.</summary>
    public static void Touch(BasePlanDig d, WidenState s, long unix) { if (d != null) s.Touch(d.Id, unix); }
    /// <summary>The worker let go (a fight, '/ai stop', the turn over, left): the job stays as it is, open for the next pick.</summary>
    public static void Release(BasePlanDig d, WidenState s)
    {
        if (d == null) return;
        string w = s.Worker(d.Id);
        if (w != null) foreach (var t in Tiles(d.Todo)) s.Claims.Release(t, w);
        s.DropWorker(d.Id);
    }

    // ------------------------------------------------------------------ the tiles (2.2 · 2.9)

    /// <summary>
    /// The worker's next tile: AIBaseDigRules.Next over the todo tiles not left out now and breakable by its pickaxe (reductionAt
    /// null or not known: taken as breakable — MineSkill's own check stops it). null: none for this worker now.
    /// </summary>
    public static (int x, int y)? NextFor(DigContext c, BasePlanDig d, WidenState s, string member, float px, float py, int pick, Func<int, int, int?> reductionAt, long unix, float now)
    {
        if (c == null || d == null || !d.Open) return null;
        var todo = new List<(int x, int y)>();
        foreach (var t in Tiles(d.Todo))
        {
            if (s.TileOut(d.Id, t, unix)) continue;
            var r = reductionAt?.Invoke(t.x, t.y);
            if (r.HasValue && pick <= r.Value) continue;
            todo.Add(t);
        }
        return AIBaseDigRules.Next(c, todo, new HashSet<(int x, int y)>(Tiles(d.Dug)), s.Claims, member, px, py, now);
    }

    // Classifies why NextFor returned null for an open dig job: waiting on 3-min hold or another member's claim vs tool/adjacency limits.
    public static string NoNextWhy(DigContext c, BasePlanDig d, WidenState s, string member, int pick, Func<int, int, int?> reductionAt, long unix, float now, out bool waitingOnly)
    {
        waitingOnly = false;
        if (c == null || d == null || !d.Open || s == null) return "지금 캘 칸 없음";
        var dug = new HashSet<(int x, int y)>(Tiles(d.Dug));
        bool hasWait = false, hasToolShort = false, hasNoAdj = false;
        foreach (var t in Tiles(d.Todo))
        {
            if (dug.Contains(t)) continue;
            var r = reductionAt?.Invoke(t.x, t.y);
            if (r.HasValue && pick <= r.Value) { hasToolShort = true; continue; }
            bool touches = false;
            for (int k = 0; k < 4; k++)
            {
                var n = (t.x + Dx[k], t.y + Dy[k]);
                if (dug.Contains(n) || (c.Base.Contains(n) && AIBaseDigRules.IsOpenCode(c.Code(n.Item1, n.Item2))))
                { touches = true; break; }
            }
            if (s.TileOut(d.Id, t, unix)) { if (touches) hasWait = true; else hasNoAdj = true; continue; }
            if (!touches) { hasNoAdj = true; continue; }
            string by = s.Claims.By(t, now);
            if (by != null && by != member) { hasWait = true; continue; }
        }
        waitingOnly = hasWait && !hasToolShort && !hasNoAdj;
        if (waitingOnly) return "지금 캘 칸 없음(보류·대기 중)";
        if (hasWait && hasToolShort && hasNoAdj) return "지금 캘 칸 없음(보류 중 · 일부 도구 부족 · 인접 칸 없음)";
        if (hasWait && hasToolShort) return "지금 캘 칸 없음(보류 중 · 일부 도구 부족)";
        if (hasWait && hasNoAdj) return "지금 캘 칸 없음(보류 중 · 일부 인접 칸 없음)";
        if (hasToolShort && hasNoAdj) return "지금 캘 칸 없음(도구 부족 · 인접 칸 없음)";
        if (hasToolShort) return "지금 캘 칸 없음(도구 부족)";
        if (hasNoAdj) return "지금 캘 칸 없음(열린 기지와 인접한 칸 없음)";
        return "지금 캘 칸 없음";
    }

    /// <summary>A tile skipped with its reason: out of todo, into skip.</summary>
    public static void Skip(BasePlanDig d, (int x, int y) t, string why)
    {
        Remove(d.Todo, t);
        d.Skip.Add(new BasePlanSkip { X = t.x, Y = t.y, Why = why ?? "" });
    }

    public enum TileOut { Out, Skip }
    /// <summary>6 s no progress, no stand, the walk not there in 60 s: the tile left out 3 min; the second time skipped.</summary>
    public static TileOut TileFailed(BasePlanDig d, WidenState s, (int x, int y) t, string why, long unix)
    {
        int n = s.TileFail(d.Id, t, unix + TileOutSeconds);
        if (n < 2) return TileOut.Out;
        s.TileClear(d.Id, t);
        Skip(d, t, why + " (두 번)");
        return TileOut.Skip;
    }

    /// <summary>The tile is gone (dug): out of todo into dug (rows joined), the member's count, the last dug time; doing.</summary>
    public static bool Dug(BasePlanDig d, WidenState s, (int x, int y) t, string member, long unix)
    {
        if (d == null) return false;
        bool was = false; foreach (var x in Tiles(d.Todo)) if (x == t) { was = true; break; }
        if (!was) return false;
        Remove(d.Todo, t);
        var dug = new List<(int x, int y)>(Tiles(d.Dug)) { t };
        d.Dug.Clear(); d.Dug.AddRange(AIBasePlanRules.ToRuns(dug));
        d.ByMember.TryGetValue(member ?? "", out int n); d.ByMember[member ?? ""] = n + 1;
        d.LastDugUnix = unix;
        if (d.State == BasePlanDig.Planned || d.State == BasePlanDig.Paused) d.State = BasePlanDig.Doing;
        s.Touch(d.Id, unix); s.TileClear(d.Id, t);
        if (member != null) s.Claims.Release(t, member);
        return true;
    }

    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };
    /// <summary>
    /// 2.3 · 2.9: the todo tiles no member can break (bestPick ≤ its reduction) skipped (도구 부족); then the ones no longer reached from
    /// the base through the job's tiles (their way skipped) skipped too. Returns the reasons of the skipped tiles (empty: none).
    /// </summary>
    public static List<string> Prune(DigContext c, BasePlanDig d, int bestPick, Func<int, int, int?> reductionAt)
    {
        var said = new List<string>();
        if (d == null || !d.Open) return said;
        foreach (var t in new List<(int x, int y)>(Tiles(d.Todo)))
        {
            var r = reductionAt?.Invoke(t.x, t.y);
            if (r.HasValue && bestPick > 0 && bestPick <= r.Value) { string why = $"도구 부족: 멤버 최고 피해 {bestPick} ≤ 감소 {r.Value}"; Skip(d, t, why); said.Add($"({t.x},{t.y}) {why}"); }
        }
        if (c == null) return said;
        var todo = new HashSet<(int x, int y)>(Tiles(d.Todo)); var dug = new HashSet<(int x, int y)>(Tiles(d.Dug));
        var seen = new HashSet<(int x, int y)>(); var q = new Queue<(int x, int y)>();
        foreach (var t in todo)
            for (int k = 0; k < 4; k++)
            {
                var n = (t.x + Dx[k], t.y + Dy[k]);
                char code = c.Code(n.Item1, n.Item2);
                if (dug.Contains(n) || c.Base.Contains(n) && code != '\0' && code != '?' && code != '#' && code != 'B' && code != 'S' && code != 'f') { if (seen.Add(t)) q.Enqueue(t); break; }
            }
        while (q.Count > 0) { var t = q.Dequeue(); for (int k = 0; k < 4; k++) { var n = (t.x + Dx[k], t.y + Dy[k]); if (todo.Contains(n) && seen.Add(n)) q.Enqueue(n); } }
        foreach (var t in todo) if (!seen.Contains(t)) { Skip(d, t, "기지 안 열린 칸에서 이어 닿지 않음"); said.Add($"({t.x},{t.y}) 이어 닿지 않음"); }
        return said;
    }

    public enum WorkerOut { Again, Rest }
    /// <summary>The worker could not start (why): the same reason again counts on — after 1 · 3 · 10 min it tries again, the fourth time it rests 30 min.</summary>
    public static WorkerOut WorkerFailed(WidenState s, string member, string why, long unix)
    {
        var v = s.MemberFails(member);
        int n = v.why == (why ?? "") ? v.n + 1 : 1;
        if (n <= RetryGaps.Length) { s.SetMemberFails(member, (why ?? "", n, unix + RetryGaps[n - 1], 0)); return WorkerOut.Again; }
        s.SetMemberFails(member, ("", 0, 0, unix + RestSeconds));
        return WorkerOut.Rest;
    }
    /// <summary>A member rests from widening 30 min (as after its third failed start). 고침1 (사용자 결정 2026-11-20): the host's '/ai &lt;멤버&gt; stop'
    /// no longer rests a member (MemberStop) — kept for the tests that need a resting member.</summary>
    public static void Rest(WidenState s, string member, long unix) => s.SetMemberFails(member, ("", 0, 0, unix + RestSeconds));
    /// <summary>
    /// 고침2 보강 (HEAD 2026-11-20): the host spoke to this member and its answer is not in yet — a host instruction 받음 (received) counts as the
    /// host's work while a report of this member is on its way (reportOut), however long its answer takes. With none on its way it counts for
    /// AIPlanRules.PauseMaxSeconds (180 s) after it came: an instruction no report carries never keeps the member out for good.
    /// now: the realtime clock HostOrder.At is on.
    /// 고침3 (HEAD): also no longer once an answer of this member's upper LLM came to a report that carried it (answeredSeq: the planner's
    /// AnsweredOrderSeq — an order in the answer or not). No new list (every look).
    /// </summary>
    public static bool HostAsked(AIHostOrders orders, float now, int answeredSeq = 0, bool reportOut = false)
    {
        if (orders == null) return false;
        var all = orders.All;
        for (int i = 0; i < all.Count; i++) { var o = all[i]; if (o.State == "받음" && o.Id > answeredSeq && (reportOut || now - o.At < AIPlanRules.PauseMaxSeconds)) return true; }
        return false;
    }
    /// <summary>
    /// 고침3 (검수 하5): the member works what the host asked now (사용자 결정 "호스트가 시킨 일을 하는 도중에는 안 끌어가게 해") — from values, so
    /// the rule is checked as a table: its goal is the host's own (source "host", as GoalSource.IsHost), its goal or running plan carries a host
    /// instruction it follows (따름, the order's Source = that source), or an instruction received and not answered yet (HostAsked). An upper-LLM
    /// goal of its own (no instruction carried), an instruction put off (미룸), stuck (막힘) or closed: not.
    /// </summary>
    public static bool HostWorkOf(bool goalReal, string goalSource, bool planActive, string planSource, AIHostOrders orders, float now, int answeredSeq, bool reportOut = false)
    {
        if (goalReal && goalSource == "host") return true;
        if (orders == null) return false;
        var all = orders.All;
        for (int i = 0; i < all.Count; i++)
        {
            var o = all[i];
            if (o.State != "따름" || string.IsNullOrEmpty(o.Source)) continue;
            if (goalReal && o.Source == goalSource || planActive && o.Source == planSource) return true;
        }
        return HostAsked(orders, now, answeredSeq, reportOut);
    }
    /// <summary>
    /// 고침1 (사용자 결정 2026-11-20 "기다려중인 멤버를 만들지 마"): the host's '/ai &lt;멤버&gt; stop' — the job this member works is let go (it stays
    /// open, the next pick takes a worker again); no rest from widening. Returns the job let go, null: it worked none.
    /// 고침2 (검수 중 1): it is no job's worker before any more either — Pick ② does not take it again a second after the stop (③ · ④ as any member).
    /// </summary>
    public static BasePlanDig MemberStop(WidenState s, BasePlanRecord rec, string member)
    {
        if (s == null || string.IsNullOrEmpty(member)) return null;
        s.DropPrev(member);
        string job = s.JobOf(member);
        var d = job != null ? rec?.Dig(job) : null;
        if (d == null) return null;
        Release(d, s);
        return d;
    }
    /// <summary>A tile dug: the worker's failures forgotten.</summary>
    public static void WorkerOk(WidenState s, string member) => s.MemberOk(member);

    /// <summary>2.8 '/ai base 캐기 멈춤': every open job of the record stopped (host: no try), its worker let go. Returns the ids.</summary>
    /// 1차 X1 (plan-6 3.1 P3): with SealFlow a job still digging with dug tiles ends its dig and goes on to seal (its id into sealedInto — the
    /// open places are sealed, a second stop stops that); a job after its dig, none dug, or any job with the flag off: stopped host.
    /// Returns the ids stopped.
    public static List<string> HostStop(BasePlanRecord r, WidenState s, long unix = 0, List<string> sealedInto = null)
    {
        var ids = new List<string>();
        if (r == null) return ids;
        foreach (var d in r.Digs)
        {
            if (!d.Open) continue;
            if (SealFlow && d.Phase == PhDig && d.Dug.Count > 0) { EndDig(d, s, BasePlanDig.ByHost, unix != 0 ? unix : Math.Max(d.Unix, d.LastDugUnix)); sealedInto?.Add(d.Id); continue; }
            Release(d, s); d.State = BasePlanDig.Stopped; d.StopWhy = BasePlanDig.ByHost; ids.Add(d.Id);
        }
        return ids;
    }
    /// <summary>The tiles every job of the record dug (the stop's words).</summary>
    public static int DugAll(BasePlanRecord r) { int n = 0; if (r != null) foreach (var d in r.Digs) foreach (var _ in Tiles(d.Dug)) n++; return n; }

    // ------------------------------------------------------------------ 1차 X1 (plan-6 3.1): the end of the dig and the steps after

    static string WhyWord(string why) => why == BasePlanDig.NoWorker ? "일꾼 없음" : why == DigOff ? "캐기 꺼짐" : why == NoFacts ? "판단 지도를 못 읽음" : why == BasePlanDig.ByHost ? "호스트가 멈춤" : why ?? "";

    /// <summary>
    /// plan-6 3.1 '캐기가 끝나는 길': the dig of the job ends (why: "" todo empty · no_worker · dig_off · no_facts · host). Dug tiles → the
    /// todo left moves to skip (why) and the phase is seal — the state stays open (doing · paused). None dug → stopped why ("": tools /
    /// skipped as Finish). Phase ≠ dig → nothing, "" (called twice the same). s: the worker let go (null: none to let go).
    /// </summary>
    public static string EndDig(BasePlanDig d, WidenState s, string why, long unix)
    {
        if (d == null || !d.Open || d.Phase != PhDig) return "";
        if (s != null) Release(d, s);
        if (d.Dug.Count == 0)
        {
            if (string.IsNullOrEmpty(why))
            {
                bool tools = d.Skip.Count > 0 && d.Skip.TrueForAll(k => (k.Why ?? "").StartsWith("도구 부족", StringComparison.Ordinal));
                d.State = BasePlanDig.Stopped; d.StopWhy = tools ? BasePlanDig.Tools : BasePlanDig.AllSkipped;
                return "stopped " + d.StopWhy;
            }
            d.State = BasePlanDig.Stopped; d.StopWhy = why;
            return "stopped " + why;
        }
        foreach (var t in new List<(int x, int y)>(Tiles(d.Todo))) Skip(d, t, "캐기 끝 — " + WhyWord(why));
        d.Phase = PhSeal; d.PhaseUnix = unix; d.PhaseSaid = false;
        return PhSeal;
    }

    /// <summary>3.1: Ctx (the dig facts) not read now for the job's worker — 2 min of it with tiles open to the outside (and SealFlow) ends the dig (no_facts). "" else.</summary>
    public static string FactsMissing(BasePlanDig d, WidenState s, long unix)
    {
        if (d == null || s == null || !d.Open || d.Phase != PhDig) return "";
        long since = s.NoFactsSince(d.Id, unix);
        if (!SealFlow || d.Opened.Count == 0 || unix - since < NoFactsSeconds) return "";
        s.FactsOk(d.Id);
        return EndDig(d, s, NoFacts, unix);
    }
    /// <summary>3.1: the dig facts read again — the 2 min of FactsMissing counted from the next miss.</summary>
    public static void FactsSeen(BasePlanDig d, WidenState s) { if (d != null) s?.FactsOk(d.Id); }

    /// <summary>
    /// 3.1 table '다음': the phase after from (seal → door, a reseal's seal → store; door → edge when a member has an edge plan, else store;
    /// edge → seal once when it found new gaps (reseal, not resealed yet), else store; store → done).
    /// </summary>
    public static string After(BasePlanDig d, string from, bool edgePlans)
    {
        switch (from)
        {
            case PhSeal: return d.Resealed ? PhStore : PhDoor;
            case PhDoor: return edgePlans ? PhEdge : PhStore;
            case PhEdge: return d.Reseal.Count > 0 && !d.Resealed ? PhSeal : PhStore;
            default: return Done;
        }
    }

    /// <summary>The job goes on to phase to (done: the state done). Its clock begins now; door: door_start now, door_tried emptied; a seal after edge: resealed.</summary>
    public static void Advance(BasePlanDig d, string to, long unix)
    {
        if (d == null) return;
        if (to == Done) { d.State = BasePlanDig.Done; d.StopWhy = ""; return; }
        if (to == PhSeal && d.Phase == PhEdge) d.Resealed = true;
        d.Phase = to; d.PhaseUnix = unix; d.PhaseSaid = false;
        if (to == PhDoor) { d.DoorStart = unix; d.DoorTried.Clear(); }
    }

    /// <summary>The item of the exit door e of the job (exits0; "" not known).</summary>
    public static string ExitItem(BasePlanDig d, int ex, int ey) { var e = d?.Exits0.Find(x => x.X == ex && x.Y == ey); return e?.Item ?? ""; }

    /// <summary>
    /// 3.1 꼭1: the door step's 30 min are over — every exit not hung · kept · shared · open is left open: its spot (when it has one) handed to
    /// the record's door_wait (its door's holder with it, first full look in 1 min); every partition door still pending is left. Returns
    /// (exits left open, partition doors left).
    /// </summary>
    public static (int open, int left) DoorTimeUp(BasePlanDig d, BasePlanRecord rec, long unix)
    {
        int open = 0, left = 0;
        if (d == null) return (0, 0);
        foreach (var e in d.LostDoors)
        {
            if (e.Ended) continue;
            e.State = WidenLostDoor.Open; open++;
            if (rec != null && e.HasSpot && !rec.DoorWait.Exists(w => w.X == e.SX && w.Y == e.SY))
                rec.DoorWait.Add(new WidenDoorWait { X = e.SX, Y = e.SY, EW = e.SpotEW, AX = e.AX, AY = e.AY, OX = e.OX, OY = e.OY, Item = ExitItem(d, e.EX, e.EY), Dig = d.Id, Unix = unix, NextUnix = unix + DoorWaitGaps[0], Holder = e.Holder });
            e.Holder = "";
        }
        foreach (var p in d.PartDoors) if (p.State == WidenPartDoor.Pending) { p.State = WidenPartDoor.Left; left++; }
        return (open, left);
    }

    /// <summary>
    /// 3.9 하1: the store step's 10 min are over — the leftover doors still held (an exit's door got but not hung, a partition door picked
    /// and not stored) go to the record's door_store by holder and item (the member puts them in later). Returns how many doors.
    /// </summary>
    public static int StoreTimeUp(BasePlanDig d, BasePlanRecord rec, long unix)
    {
        int n = 0;
        if (d == null) return 0;
        void Put(string member, string item)
        {
            n++;
            if (rec == null) return;
            var had = rec.DoorStore.Find(x => x.Member == member && x.Item == item && x.Dig == d.Id);
            if (had != null) had.N++; else rec.DoorStore.Add(new WidenDoorStore { Member = member, Item = item, N = 1, Dig = d.Id, Unix = unix });
        }
        foreach (var e in d.LostDoors) if (e.Holder != "" && e.State != WidenLostDoor.Hung) { Put(e.Holder, ExitItem(d, e.EX, e.EY)); e.Holder = ""; }
        foreach (var p in d.PartDoors) if (p.State == WidenPartDoor.Picked && p.Holder != "") { Put(p.Holder, p.Item); p.Holder = ""; }
        return n;
    }

    public const long StoreWaitFresh = 10;   // X12: a wait mark this old still counts (the skill marks it every tick it waits)
    /// <summary>
    /// X12 (review-impl1 꼭5, A8 · plan-6 3.10 · D19): the store step's 10 min end is held while its skill waits for the chest the host has open (a
    /// mark of the last StoreWaitFresh s) — the skill puts in after 30 min of the host using it (StoreHostWait); a hard cap of 10 min + 30 min + 2 min
    /// after the step's start ends it anyway.
    /// </summary>
    public static bool StoreHostHeld(WidenState s, BasePlanDig d, long unix) =>
        s != null && d != null && s.StoreWaitAt.TryGetValue(d.Id, out long at) && unix - at <= StoreWaitFresh && unix - d.PhaseUnix < StoreSeconds + AIHostUse.UseWaitSeconds + PauseSeconds;
    /// <summary>
    /// X12 (review-impl1 꼭5, A8): the host using the chest to put in (key: the job and the chest) — false: wait (since written the first time);
    /// true: put in now (not using: since forgotten, so a later use counts from its own start; using 30 min: put in anyway).
    /// </summary>
    public static bool StoreHostWait(IDictionary<string, long> since, string key, bool usingNow, long unix)
    {
        if (since == null) return true;
        if (!usingNow) { since.Remove(key ?? ""); return true; }
        if (!since.TryGetValue(key ?? "", out long at)) since[key ?? ""] = at = unix;
        return AIHostUse.UseWait(at, unix);
    }

    // the clock after the dig (plan-6 3.1 'seal 이후의 Clock'): returns "" · "paused" · "seal 30min" · "door timeout" · "edge timeout" · "done"
    static string ClockAfter(BasePlanDig d, WidenState s, long unix, long since, BasePlanRecord rec)
    {
        // the time limits of the steps first (saved times: they go on over a restart), then the 2 min pause
        switch (d.Phase)
        {
            case PhSeal:   // never stopped by the clock (3.4: the fail count always ends it); one notice at 30 min
                if (!d.PhaseSaid && d.PhaseUnix != 0 && unix - d.PhaseUnix >= SealNoticeSeconds) { d.PhaseSaid = true; return "seal 30min"; }
                break;
            case PhDoor:
                if (d.DoorStart == 0 || unix - d.DoorStart < DoorSeconds) break;
                DoorTimeUp(d, rec, unix); StepEnd(d, s, unix); Advance(d, After(d, PhDoor, s.EdgePlans), unix);   // 고침4: the worker before kept
                return "door timeout";
            case PhEdge:
                if (unix - d.PhaseUnix < EdgeSeconds) break;
                StepEnd(d, s, unix); Advance(d, After(d, PhEdge, s.EdgePlans), unix);   // 고침4
                return "edge timeout";
            case PhStore:
                if (unix - d.PhaseUnix < StoreSeconds) break;
                if (StoreHostHeld(s, d, unix)) break;   // X12 (review-impl1 꼭5): the host's chest waited for — A8's 30 min comes first
                StoreTimeUp(d, rec, unix); Release(d, s); Advance(d, Done, unix);
                return "done";
        }
        if (d.State == BasePlanDig.Doing && unix - Math.Max(Math.Max(s.Active(d.Id), d.PhaseUnix), since) >= PauseSeconds)
        {
            StepEnd(d, s, unix);   // 고침4 검수 중1 (⑨′ d6, the seal step): paused — its worker the worker before (② takes it up again)
            d.State = BasePlanDig.Paused;
            return "paused";
        }
        return "";
    }

    /// <summary>
    /// 3.1 'seal 이후 단계는 Ctx를 쓰지 않는다': the step a worker would carry out now for a job after its dig — "" none (digging, not open,
    /// or its count failed: computed false or a field broken — after 30 min of that: stopped seal_fail, "stopped seal_fail"; once
    /// counted again fail_unix is cleared). 4.2 하4: a step this build does not carry out yet goes on to the next one it does, or done ("done").
    /// </summary>
    public static string NextStep(BasePlanDig d, WidenState s, bool computed, long unix)
    {
        if (d == null || !d.Open || d.Phase == PhDig) return "";
        string ph = d.Phase;
        for (int i = 0; i < 6 && ph != Done && !Built.Contains(ph); i++) ph = After(d, ph, s?.EdgePlans ?? false);
        if (!Built.Contains(ph)) ph = Done;
        if (ph != d.Phase)
        {
            if (ph == Done) { if (s != null) Release(d, s); Advance(d, Done, unix); return Done; }
            Advance(d, ph, unix);
        }
        if (d.Broken || !computed)
        {
            if (d.FailUnix == 0) d.FailUnix = unix;
            if (unix - d.FailUnix < FailSeconds) return "";
            if (s != null) Release(d, s);
            d.State = BasePlanDig.Stopped; d.StopWhy = SealFail;
            return "stopped " + SealFail;
        }
        d.FailUnix = 0;
        return d.Phase;
    }

    // ------------------------------------------------------------------ 1차 X1 (plan-6 3.1 새 필드): the job's snapshot

    static readonly int[] Ax = { 1, -1, 0, 0 }, Ay = { 0, 0, 1, -1 };

    /// <summary>T: the job's tiles when made (area); an old job (no snapshot): dug ∪ todo ∪ skip ∪ put_back.</summary>
    public static HashSet<(int x, int y)> AreaOf(BasePlanDig d)
    {
        var t = new HashSet<(int x, int y)>();
        if (d == null) return t;
        if (d.Snap) { foreach (var x in Tiles(d.Area)) t.Add(x); return t; }
        foreach (var x in Tiles(d.Dug)) t.Add(x);
        foreach (var x in Tiles(d.Todo)) t.Add(x);
        foreach (var k in d.Skip) t.Add((k.X, k.Y));
        foreach (var p in d.PutBack) t.Add((p.X, p.Y));
        return t;
    }
    /// <summary>B0: the base when the job was made; an old job: the base now (S4 inside ∪ every job's dug tiles) − its area.</summary>
    public static HashSet<(int x, int y)> Base0Of(BasePlanDig d, IEnumerable<(int x, int y)> baseNow)
    {
        var b = new HashSet<(int x, int y)>();
        if (d == null) return b;
        if (d.Snap) { foreach (var x in Tiles(d.Base0)) b.Add(x); return b; }
        var area = AreaOf(d);
        if (baseNow != null) foreach (var x in baseNow) if (!area.Contains(x)) b.Add(x);
        return b;
    }

    /// <summary>
    /// plan-6 3.1: what the job keeps of the base when made (a new job: its todo is T) — area = T, base0 = the base now (baseNow: the S4 range
    /// ∪ the dug tiles) − T, the doors (SnapDoors) and rim0: the open or door tiles out of J = B0 ∪ T that touch (4-next) a tile of T or an exit
    /// door — the only rim tiles the seal reads (R is 4-next to T ∪ E; an exit's outside tile). a null: nothing kept (Snap stays false).
    /// </summary>
    public static void Snapshot(BasePlanDig d, AreaInput a, IEnumerable<(int x, int y)> baseNow)
    {
        if (d == null || a == null) return;
        var t = new HashSet<(int x, int y)>(Tiles(d.Todo));
        var b0 = new HashSet<(int x, int y)>();
        if (baseNow != null) foreach (var x in baseNow) if (!t.Contains(x)) b0.Add(x);
        d.Area.Clear(); d.Area.AddRange(AIBasePlanRules.ToRuns(t));
        d.Base0.Clear(); d.Base0.AddRange(AIBasePlanRules.ToRuns(b0));
        SnapDoors(d, a, b0, t);
        var rim = new HashSet<(int x, int y)>();
        var from = new List<(int x, int y)>(t); foreach (var e in d.Exits0) from.Add((e.X, e.Y));
        foreach (var q in from)
            for (int k = 0; k < 4; k++)
            {
                var n = (q.x + Ax[k], q.y + Ay[k]);
                if (t.Contains(n) || b0.Contains(n)) continue;
                char c = a.At(n.Item1, n.Item2);
                if (AIBaseAreaMap.IsOpen(c) || c == 'D') rim.Add(n);
            }
        d.Rim0.Clear(); d.Rim0.AddRange(AIBasePlanRules.ToRuns(rim));
        d.Snap = true;
    }

    /// <summary>
    /// plan-6 3.1 · 3.5 · 3.6: the doors standing now — exits0 (E): a door whose passage has one side an open tile of B0 (a) and the other an
    /// open tile out of B0 (o), east-west tried first; parts0: a door inside B0 (its two passage tiles open tiles of B0) whose side wall (a
    /// tile across the passage) is in T. Owner: "ai" (a member's own door, owndoor) · "host"; item: the door's ObjectID. An old dig job takes
    /// them at its first read (b0 · t its stand-ins). DoorsSnap set.
    /// </summary>
    public static void SnapDoors(BasePlanDig d, AreaInput a, ICollection<(int x, int y)> b0, ICollection<(int x, int y)> t)
    {
        if (d == null || a == null) return;
        d.Exits0.Clear(); d.Parts0.Clear();
        bool Open((int x, int y) q) => AIBaseAreaMap.IsOpen(a.At(q.x, q.y));
        foreach (var o in a.objects)
        {
            if ((o.kind != "door" && o.kind != "owndoor") || o.tiles.Count == 0) continue;
            var e = o.tiles[0];
            string owner = o.kind == "owndoor" ? "ai" : "host";
            bool done = false;
            for (int axis = 0; axis < 2 && !done; axis++)   // 0: east-west passage, 1: north-south
            {
                var p1 = axis == 0 ? (e.x - 1, e.y) : (e.x, e.y - 1);
                var p2 = axis == 0 ? (e.x + 1, e.y) : (e.x, e.y + 1);
                if (!Open(p1) || !Open(p2)) continue;
                bool in1 = b0.Contains(p1), in2 = b0.Contains(p2);
                if (in1 != in2)
                {
                    var ai = in1 ? p1 : p2; var oo = in1 ? p2 : p1;
                    d.Exits0.Add(new WidenDoor { X = e.x, Y = e.y, EW = axis == 0, AX = ai.Item1, AY = ai.Item2, OX = oo.Item1, OY = oo.Item2, Owner = owner, Item = o.id ?? "" });
                    done = true;
                }
                else if (in1 && in2)
                {
                    var s1 = axis == 0 ? (e.x, e.y - 1) : (e.x - 1, e.y);
                    var s2 = axis == 0 ? (e.x, e.y + 1) : (e.x + 1, e.y);
                    if (t.Contains(s1) || t.Contains(s2))
                        d.Parts0.Add(new WidenDoor { X = e.x, Y = e.y, EW = axis == 0, AX = p1.Item1, AY = p1.Item2, OX = p2.Item1, OY = p2.Item2, Owner = owner, Item = o.id ?? "" });
                    done = true;
                }
            }
        }
        d.DoorsSnap = true;
    }

    /// <summary>
    /// plan-6 3.1 exits0 · parts0 '옛 파일일 때': a job still digging (todo left) with no doors seen takes the doors standing now on the input it
    /// is dug on (base0 · area: its stand-ins — the base now − its area). true: taken (the caller saves).
    /// </summary>
    public static bool OldDoors(BasePlanDig d, BasePlanInput input)
    {
        if (d == null || input?.Area == null || d.Phase != PhDig || d.Todo.Count == 0 || d.DoorsSnap) return false;
        SnapDoors(d, input.Area, Base0Of(d, AIBaseDigRules.Context(input, null).Base), AreaOf(d));
        return true;
    }

    // ------------------------------------------------------------------ 1차 X2a (plan-6 3.5 · 3.6 · 3.7): the pure door rules X0 does not change

    /// <summary>plan-6 3.6: the partition doors of parts0 with no door standing now (doorThere false) — pending items (the seal's start judges them once).</summary>
    public static List<WidenPartDoor> PartDoors(BasePlanDig d, Func<int, int, bool> doorThere)
    {
        var l = new List<WidenPartDoor>();
        if (d == null || doorThere == null) return l;
        foreach (var p in d.Parts0) if (!doorThere(p.X, p.Y)) l.Add(new WidenPartDoor { X = p.X, Y = p.Y, Item = p.Item, State = WidenPartDoor.Pending });
        return l;
    }

    /// <summary>
    /// plan-6 3.5 ⑤ (꼭1): the base chests to open next — the ones not tried in this round (tried: the job's door_tried, or a door_wait full
    /// look's tried; a chest remembered or not), nearest to (fx, fy) first (ties by x then y), at most max. Each picked is put into tried at
    /// once (whatever comes of it: a walk failed, the host's share, the host using it — never picked again in this round).
    /// </summary>
    public static List<(int x, int y)> DoorLookOrder(IEnumerable<(int x, int y)> chests, List<(int x, int y)> tried, float fx, float fy, int max = 6)
    {
        var l = new List<(int x, int y)>();
        if (chests == null || tried == null) return l;
        var seen = new HashSet<(int x, int y)>(tried);
        foreach (var c in chests) if (seen.Add(c)) l.Add(c);
        l.Sort((p, q) =>
        {
            double dp = (p.x - fx) * (p.x - fx) + (p.y - fy) * (p.y - fy), dq = (q.x - fx) * (q.x - fx) + (q.y - fy) * (q.y - fy);
            return dp != dq ? dp.CompareTo(dq) : p.x != q.x ? p.x.CompareTo(q.x) : p.y.CompareTo(q.y);
        });
        if (l.Count > max) l.RemoveRange(max, l.Count - max);
        return l;
    }
    /// <summary>3.5 ⑤: the next chest of DoorLookOrder, put into tried as it is picked (null: none left this round).</summary>
    public static (int x, int y)? DoorLookNext(IEnumerable<(int x, int y)> chests, List<(int x, int y)> tried, float fx, float fy)
    {
        var l = DoorLookOrder(chests, tried, fx, fy, 1);
        if (l.Count == 0) return null;
        tried.Add(l[0]);
        return l[0];
    }

    public enum WaitSpot { Ok, Unknown, Blocked, DoorThere, Widened, Cut }
    /// <summary>
    /// plan-6 3.7 DoorWaitOk (no R0, 하4): a door spot left open is still one door's place — its inside tile along the axis an open tile of
    /// the base now (inBase: S4 inside ∪ the job's dug tiles), its outside tile an open tile out of the base, its two tiles across the axis a
    /// wall or a door. Blocked: a wall or an object on the spot (the host closed it: log only) · DoorThere: a door on it (log only) ·
    /// Widened: a tile across opened (the hole grew: told once) · Cut: the inside or outside closed (no exit: log only) · Unknown: a tile not
    /// read (kept). Every way but Ok and Unknown drops the item (its holder's door to door_store).
    /// </summary>
    public static WaitSpot DoorWaitOk(WidenDoorWait w, Func<int, int, char> code, Func<(int x, int y), bool> inBase)
    {
        if (w == null || code == null || inBase == null) return WaitSpot.Unknown;
        bool Wall(char c) => c == '#' || c == 'B' || c == 'S' || c == 'f';
        char sc = code(w.X, w.Y);
        if (sc == '\0' || sc == '?') return WaitSpot.Unknown;
        if (sc == 'D') return WaitSpot.DoorThere;
        if (Wall(sc) || sc == 'O') return WaitSpot.Blocked;
        var s1 = w.EW ? (w.X, w.Y - 1) : (w.X - 1, w.Y);
        var s2 = w.EW ? (w.X, w.Y + 1) : (w.X + 1, w.Y);
        char c1 = code(s1.Item1, s1.Item2), c2 = code(s2.Item1, s2.Item2), ca = code(w.AX, w.AY), co = code(w.OX, w.OY);
        foreach (var c in new[] { c1, c2, ca, co }) if (c == '\0' || c == '?') return WaitSpot.Unknown;
        if (!(Wall(c1) || c1 == 'D') || !(Wall(c2) || c2 == 'D')) return WaitSpot.Widened;
        if (!AIBaseAreaMap.IsOpen(ca) || !inBase((w.AX, w.AY)) || !AIBaseAreaMap.IsOpen(co) || inBase((w.OX, w.OY))) return WaitSpot.Cut;
        return WaitSpot.Ok;
    }

    /// <summary>plan-6 3.7: a door_wait full look is due (next_unix reached).</summary>
    public static bool DoorWaitDue(WidenDoorWait w, long unix) => w != null && unix >= w.NextUnix;
    /// <summary>3.7: a full look begins — skip and tried emptied, its start written.</summary>
    public static void DoorWaitLook(WidenDoorWait w, long unix) { if (w == null) return; w.Skip.Clear(); w.Tried.Clear(); w.LookStart = unix; }
    /// <summary>3.7: a full look running 30 min is over (it ends as one that hung no door).</summary>
    public static bool DoorWaitLookOver(WidenDoorWait w, long unix) => w != null && w.LookStart != 0 && unix - w.LookStart >= DoorSeconds;
    /// <summary>
    /// plan-6 3.7 DoorWaitNext: a full look ended without a door hung, for any reason — step up, next_unix = now + [1, 3, 10, 30, 60] min
    /// [min(step, 4)] (then every 60 min); the look's start cleared. Returns next_unix.
    /// </summary>
    public static long DoorWaitNext(WidenDoorWait w, long unix)
    {
        if (w == null) return 0;
        w.Step++; w.LookStart = 0;
        w.NextUnix = unix + DoorWaitGaps[Math.Min(w.Step, DoorWaitGaps.Length - 1)];
        return w.NextUnix;
    }
    /// <summary>
    /// plan-6 3.7 '싼 확인' (review-plan6 꼭2): the sources the cheap check found (the same filter as the real turn — the caller's) that are not
    /// in the item's skip: the short turn runs only when one is left. Source keys: SourceBag(member) · SourceChest(x, y) · SourceCraft.
    /// </summary>
    public static List<string> DoorWaitFresh(WidenDoorWait w, IEnumerable<string> sources)
    {
        var l = new List<string>();
        if (w == null || sources == null) return l;
        foreach (var s in sources) if (!string.IsNullOrEmpty(s) && !w.Skip.Contains(s) && !l.Contains(s)) l.Add(s);
        return l;
    }
    /// <summary>3.7 꼭2: a short turn on that source ended without a door hung, for any reason — the source into skip (emptied by the next full look; a bag also when the craft count ends — review-impl3 꼭E).</summary>
    public static void DoorWaitSkip(WidenDoorWait w, string source) { if (w != null && !string.IsNullOrEmpty(source) && !w.Skip.Contains(source)) w.Skip.Add(source); }
    public const string SourceCraft = "craft";
    public static string SourceBag(string member) => "bag:" + (member ?? "");
    public static string SourceChest(int x, int y) => "chest:" + x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture);

    // R 꼭1 · R 고침 2 (the put-back of a breach and its pending tiles) are gone with X6 (plan-6 3.13): a tile open to the outside is opened
    // (OpenedTile) and the seal after the dig closes the widened range; an older put_back is read into opened (PutBackToOpened)

    // ------------------------------------------------------------------ R 꼭2 (review-1): an S-slot key nobody waits on

    /// <summary>
    /// R 꼭2: the S-slot keys the placing hook last saw standing (slotNow: key → stands) that no member waits on now (waited(key) false:
    /// the member that waited went off — its step blocked, its goal ended or changed, it left) are taken out of the count (removed from
    /// slotNow, never passed as gone: the record's signal and its tries stay). Keys seen gone stay (the count drops them as before).
    /// Returns the keys taken out.
    /// </summary>
    public static List<string> Unwaited(IDictionary<string, bool> slotNow, Func<string, bool> waited)
    {
        var l = new List<string>();
        if (slotNow == null || waited == null) return l;
        foreach (var kv in slotNow) if (kv.Value && !waited(kv.Key)) l.Add(kv.Key);
        foreach (var k in l) slotNow.Remove(k);
        return l;
    }

    // ------------------------------------------------------------------ W4 (3.2): the edge plan's breach scan

    /// <summary>
    /// W4 (plan 3.2): a member's edge plan (AIEdge) sees a tile the widening dug as its edge opened — "기지 둘레 뚫림" to the upper LLM. The
    /// tiles S4's FillExempt leaves out of the edge fill (a dug tile; a doing job's tiles and their 8 neighbours) are taken out of the scan's
    /// list too: a dug tile is no breach, an edge tile opened beside it still is. exempt null or never true: the list as it was. Returns how
    /// many were taken out.
    /// </summary>
    public static int DugOut(BreachScan scan, Func<(int x, int y), bool> exempt)
    {
        if (scan == null || exempt == null || scan.list.Count == 0) return 0;
        return scan.list.RemoveAll(b => exempt(b.tile));
    }

    // ------------------------------------------------------------------ the words (2.7 · W4)

    /// <summary>The direction of the tiles' middle from the base point: 북 · 북동 · 동 · 남동 · 남 · 남서 · 서 · 북서 (+y north); "가운데" on it.</summary>
    public static string Dir(int bx, int by, IEnumerable<(int x, int y)> tiles)
    {
        double sx = 0, sy = 0; int n = 0;
        foreach (var t in tiles) { sx += t.x; sy += t.y; n++; }
        if (n == 0) return "가운데";
        double dx = sx / n - bx, dy = sy / n - by;
        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) return "가운데";
        double a = Math.Atan2(dy, dx) * 180.0 / Math.PI;   // 0 east, 90 north
        string[] names = { "동", "북동", "북", "북서", "서", "남서", "남", "남동" };
        int i = (int)Math.Round(((a % 360) + 360) % 360 / 45.0) % 8;
        return names[i];
    }

    /// <summary>2.7: the host line when a job is made (no consent waited for: Q-B) — what for, the direction, the tiles, the stop command.</summary>
    /// 고침1 (2026-11-20): more — StartMore's words, put before the stop command (they ran on after '…캐기 멈춤' before).
    public static string StartText(string key, string dir, int tiles, string more = "")
    {
        string what = key == SignalNow.FirstFarmKey ? "첫 밭을 만들려고" :
            key == SignalNow.FarmKey ? "밭을 넓히려고" : string.IsNullOrEmpty(key) ? "기지를 넓히려고" : AIBasePlanFlow.What(key) + "를 내려고";
        return $"[기지 설계] {what} {dir}쪽 벽 {tiles.ToString(CultureInfo.InvariantCulture)}칸을 캐낼게.{more ?? ""} 멈추려면 {StopCommand}";
    }

    /// <summary>W4: the worker's report line ("기지 넓히기 캐는 중 n/m칸").</summary>
    public static string Line(BasePlanDig d) { var p = Progress(d); return $"기지 넓히기 캐는 중 {p.dug.ToString(CultureInfo.InvariantCulture)}/{p.all.ToString(CultureInfo.InvariantCulture)}칸"; }
}
