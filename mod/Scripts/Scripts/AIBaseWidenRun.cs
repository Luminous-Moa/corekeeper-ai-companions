// AIBaseWidenRun — 기지 넓히기 W2 (계획 2026-11-17-기지넓히기 plan.md 2.1 · 2.2 · 2.3 · 2.8 · 2.9; the name keeps clear of the word the move rules' test
// forbids, as ②'s AIBaseTidyRun did): the game side of a widen dig job — the worker taken at its step boundary, the skill that
// digs the job's tiles one by one (MineSkill wrapped directly), each dug tile into the job and into
// S4's range at once (PinTiles), a breach put back. The rules are Core's (AIBaseWiden, AIBaseDigRules); this only acts.
//   Owns(server, player, now)   AIBrain.Tick, right after AIBaseTidyRun.Owns (after the self-defence, down, emergency, goal end and combat
//                               script lines): its skill runs → hold (a fight, down or danger: let go, the job kept, taken up after); else
//                               once a second for this member at its step boundary, digging on (baseplan-dig.off: no new claim, H5), the
//                               design's open job: Core's Pick names the worker (H1 · H2) — this member → its next tile → claim → skill
//   BaseDigSkill                up to 6 tiles a turn (2.2): the next tile (Core NextFor) claimed → the tile read again (open already: dug;
//                               Recheck on the live codes with the job's user_walls: skipped) → a stand beside it → walk there (the
//                               navigator, no wall broken) → MineSkill(tile, false) → gone: a breach (an open tile out of the base 8-next)
//                               → the same block put back within 10 s, else the job stopped (breach) and told; no breach: dug, PinTiles,
//                               saved, the wait tick. Every tick reads the job first: ended (the host's stop, the base moved) → stops now;
//                               digging off → stops after this tile. Failures: Core's table (6 s no progress, no stand, 60 s walk)
//   HostStop                    AIBody's '/ai stop': this member's hold on the job let go (the job stays open for the next worker); no
//                               rest from widening (고침1, 사용자 결정 2026-11-20: Core MemberStop)
//   NoPick                      Pick named nobody for an open job: each member's why, one line, said again only when it changes
//   TestJob                     '/ai baseplan dig x1 y1 x2 y2' (testcmds.on, H8): a job made by Check on the last judged map, no LLM
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIBaseWidenRun
{
    const float LookSeconds = 1f, SelfFresh = 3f, CtxRetry = 30f;
    static readonly Dictionary<string, float> _nextLook = new Dictionary<string, float>(StringComparer.Ordinal);
    // each member's own look of itself (its fight, danger, skill, pickaxe, place): what the others' picks read for 3 s
    static readonly Dictionary<string, (float at, WidenMember m)> _self = new Dictionary<string, (float at, WidenMember m)>(StringComparer.Ordinal);
    static DigContext _ctx; static string _ctxJob; static float _ctxAt;
    static readonly HashSet<string> _said = new HashSet<string>(StringComparer.Ordinal);
    static readonly HashSet<string> _hostLetGo = new HashSet<string>(StringComparer.Ordinal);   // 고침3 (검수 하3): the members whose host-work let go was said (until their widen skill is gone)
    static string Me => AIAgent.Cur?.Name ?? "";
    static void Log(string s) => AIPlayerSpikeMod.Log("BASEWIDEN " + s);
    static void LogOnce(string key, string s) { if (_said.Count > 256) _said.Clear(); if (_said.Add(key)) Log(s); }

    /// <summary>AIBrain.Tick, right after AIBaseTidyRun.Owns: true — this member's dig skill runs (or was started now); the brain waits this
    /// frame. In a fight, down or danger the skill lets go (the job kept, taken up again after) and false.</summary>
    public static bool Owns(World server, Entity player, float now)
    {
        try
        {
            var cur = AIBody.Current;
            bool running = cur != null && cur.Status == SkillStatus.Running, mine = running && (cur is BaseDigSkill || cur is BaseStepSkill);   // 1차 X3: the skills after the dig too
            if (!mine) _hostLetGo.Remove(Me);   // 고침3: its widen skill is no longer running — the next let go says its line again
            var rec = AIBasePlan.WidenRecord();
            AIEdge.WidenMigrate();   // review-impl2 하H: once after a memory read — an older build's widen places out of the edge doors
            var d = AIBaseWiden.Job(rec);
            if (!mine && d == null && (rec == null || rec.DoorWait.Count == 0 && rec.DoorStore.Count == 0)) return false;   // 1차 X4: door_wait · door_store with no open job too
            var em = server.EntityManager;
            int hp = em.Exists(player) && em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : 1;
            bool down = hp <= 0, combat = AIBrain.InCombatNow || AIBrain.CombatModeOn, danger = AIBaseTidyRun.Danger(server, player, now);
            var ws = AIBasePlan.Widen;
            bool host = HostWork();   // 고침2: what the host asked, now (보강: its turn let go at once too)
            if (mine)
            {
                if (!down && !combat && !danger && !host) return true;
                bool myJob = d != null && ws.Worker(d.Id) == Me;   // X7 (review 하5): a door_wait / door_store skill holds no job — another member's worker stays
                if (!down && !combat && !danger)   // 고침2 보강 (HEAD): the host's work came during the turn — let go now
                {
                    // 고침3 (HEAD, 검수 하2): every phase as a turn's end — the worker before kept, so when the host's work is gone (an answer with no
                    // order) ② takes it up again within 2 min with no new wait; 하3: one line a let go (a deferred Stop says it no more)
                    if (myJob) AIBaseWiden.TurnEnd(d, ws, Me, AIBasePlan.Unix);
                    if (_hostLetGo.Add(Me)) Log($"skill let go (host work) {Me}{(myJob ? $" — job {d.Id} {d.Phase} open (the worker before)" : "")}; the host's work first");
                    AIBody.Stop(server, player, now, "기지 넓히기 놓음(호스트가 시킨 일 먼저)");
                    return false;
                }
                if (myJob) AIBaseWiden.TurnEnd(d, ws, Me, AIBasePlan.Unix);   // 1차 X3 (3.2-4 "싸움 뒤도 ②"): after the fight the worker before takes it up first — 고침4 (⑨′ d10): the dig too
                Log($"skill let go ({(down ? "down" : combat ? "combat" : "danger")}) {Me} — taken up again after");
                AIBody.Stop(server, player, now, "기지 넓히기 잠시 멈춤(" + (down ? "쓰러짐" : combat ? "전투" : "위험") + ") — 끝나면 이어 감");
                return false;
            }
            float3 pos = AIBody.Pos(server, player); int2 tile = AIBody.TileOf(pos);
            bool moving = rec.Moves.Exists(m => AIBasePlanMove.Going(m) && (m.Carrier == Me || m.Carrier == "" && m.Worker == Me));
            int pick = PickNow(server, player, now);
            _self[Me] = (now, new WidenMember
            {
                Name = Me, InBase = AIBasePlanPlace.InMain(tile), Combat = combat, Down = down, Danger = danger, Busy = running || moving, Host = host,
                Limit = AIExpedition.ActiveLimits().Count > 0, Pick = pick, X = pos.x, Y = pos.z,
                Blocks = d?.Phase == AIBaseWiden.PhSeal ? AIBaseWidenSteps.BlocksOf(server, player) : 0,   // 1차 X3 (3.2-4 · P4): seal short of blocks
                Doors = d?.Phase == AIBaseWiden.PhDoor || rec.DoorWait.Count > 0 ? DoorsNow(server, player, now) : 0,   // 1차 X4 (3.5 ③): another member with a door takes the work
                EdgePlan = AIEdge.PlanActive,                                                                            // 1차 X4 (3.8)
                Idle = (AIBrain.Goal == null || AIBrain.Goal.kind == GoalKind.None) && !AIPlanner.PlanKeeps,                // X15: a door_wait craft goal only to a member with none; review-impl2 꼭C 답3: nor a plan running (never cut: given when its work ends)
                Stations = rec.DoorWait.Exists(x => x.Craft == "judge" || x.Craft == "never") ? StationsNow(server, player, now) : null,   // review-impl2 하C: a never judged on every member's memory
            });
            ws.EdgePlans = Members(now, "").Exists(m => m.EdgePlan);
            // 1차 X3 (plan-6 3.1 결정 7): baseplan-dig.off stops the digging only — the seal and the steps after go on
            if (down || combat || danger || running || moving) return false;
            if (_nextLook.TryGetValue(Me, out float at) && now < at) return false;
            _nextLook[Me] = now + LookSeconds;
            long unix = AIBasePlan.Unix;
            // X7 (review 꼭3, plan-6 3.8 하7): a member still in an edge table repicks whenever its look comes (after the edge step too)
            foreach (var kv in ws.EdgeTable) if (kv.Value.Contains(Me)) { var ej = rec.Dig(kv.Key); if (ej == null) kv.Value.Remove(Me); else if (ej.Phase != AIBaseWiden.PhEdge) AIBaseWidenSteps.EdgeTurn(server, player, ej); break; }
            // X7 (review 꼭4): door_wait · door_store only for a member that could take a job (not resting after 3 failed starts, in the base, no expedition limit)
            bool waitOk = !ws.Resting(Me, unix) && !host && AIBasePlanPlace.InMain(tile) && AIExpedition.ActiveLimits().Count == 0;   // 고침2: nor while it works what the host asked
            // 1차 X4 (plan-6 3.7 하2): door_wait · door_store when no open job takes this member now (the job first), with dig.off too
            if (d == null) return waitOk && AIBaseWidenDoorRun.WaitLook(server, player, rec, now);
            if (d.Phase == AIBaseWiden.PhDig && !AIBasePlan.DigOn) return waitOk && AIBaseWidenDoorRun.WaitLook(server, player, rec, now);
            if (d.Phase != AIBaseWiden.PhDig) return After(server, player, rec, d, now, unix) || ws.Worker(d.Id) != Me && waitOk && AIBaseWidenDoorRun.WaitLook(server, player, rec, now);   // 1차 X3 (3.1): after the dig no Ctx — NextStep on the saved fields
            var c = Ctx(server, player, d, now);
            // 1차 X6 (plan-6 3.1 no_facts): the dig facts not read 2 min with tiles open to the outside → the dig ends, the seal goes on
            if (c == null) { if (AIBaseWiden.FactsMissing(d, ws, unix) == AIBaseWiden.PhSeal) { DigEnded(d, AIBaseWiden.NoFacts); return false; } }
            else AIBaseWiden.FactsSeen(d, ws);
            var red = Reduction(c);
            var mid = AIBaseWiden.Middle(d, rec.BaseX, rec.BaseY);
            var members = Members(now, KeyOf(rec, d)); int minRed = AIBaseWiden.MinReduction(d, red);
            string who = AIBaseWiden.Pick(d, ws, members, minRed, unix, mid.x, mid.y);
            if (who == null) NoPick(d, ws, members, minRed, unix); else ws.NoPickForget(d.Id);   // 고침2 (검수 하2): a pick made — the same why later is said again
            if (who != Me) return waitOk && AIBaseWidenDoorRun.WaitLook(server, player, rec, now);
            if (c == null) { LogOnce("noctx|" + d.Id, $"dig {d.Id}: no dig facts (the judged map or its facts not read) — not dug now"); return false; }
            var t = AIBaseWiden.NextFor(c, d, ws, Me, pos.x, pos.z, pick, red, unix, now);
            if (t == null)
            {
                var said = AIBaseWiden.Prune(c, d, AIBasePlan.BestPickNow(server), red);
                string end = AIBaseWiden.Finish(d, unix);
                if (said.Count > 0 || end != "") AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} prune {said.Count}: {string.Join("; ", said)}{(end != "" ? " → " + end : "")}");
                Ended(d);
                return false;
            }
            AIBaseWiden.Claim(d, ws, Me, unix);
            AIBasePlan.WidenChanged($"BASEWIDEN claim {d.Id} {Me} ({AIBaseWiden.Line(d)}) next ({t.Value.x},{t.Value.y})");
            return StartSkill(server, player, d, now);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basewiden: hook failed (the brain goes on)", e); return false; }
    }

    /// <summary>1차 X6 (plan-6 3.1 하1): after Finish — a job that ended (done · stopped) told to S4; one that went on to seal stays open.</summary>
    internal static void Ended(BasePlanDig d) { if (d != null && !d.Open) AIBasePlan.WidenEnded(d); }
    /// <summary>1차 X6 (plan-6 3.11 '캐기가 중간에 끝남'): the dig ended midway (no_worker · no_facts · dig_off), the seal goes on — said once.</summary>
    internal static void DigEnded(BasePlanDig d, string why)
    {
        var p = AIBaseWiden.Progress(d);
        AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} ended ({why}) with {p.dug} tile(s) dug → seal");
        if (AIBaseWidenSteps.SayOnce("digend|" + d.Id)) AIBaseTidyRun.Tell(AIBaseWiden.DigEndText(why, p.dug));
    }

    // 1차 X3 (plan-6 3.1 'seal 이후 단계는 Ctx를 쓰지 않는다'): the look of the job's step (doors judged at the seal's start, NextStep, the
    // seal's count and end), then Core's Pick (no pickaxe asked; seal short of blocks: only a member with them) → this member → its step's skill
    static bool After(World server, Entity player, BasePlanRecord rec, BasePlanDig d, float now, long unix)
    {
        string step = AIBaseWidenSteps.Look(server, player, rec, d, now, unix);
        if (step == "" || !d.Open) return false;
        if (step == AIBaseWiden.PhEdge) return AIBaseWidenSteps.EdgeTurn(server, player, d);   // 1차 X4 (3.8): each member repicks its own edge
        float sx = 0, sy = 0; int n = 0;
        foreach (var t in AIBaseWiden.AreaOf(d)) { sx += t.x; sy += t.y; n++; }
        float mx = n > 0 ? sx / n : rec.BaseX, my = n > 0 ? sy / n : rec.BaseY;
        var members = Members(now, KeyOf(rec, d));
        if (step == AIBaseWiden.PhDoor)   // 1차 X4 (3.5 '맡는 멤버'): the member that has the door carries it (no one else meanwhile)
        {
            string want = AIBaseWidenSteps.DoorWant(d, members);
            if (want != "") { members = members.FindAll(m => m.Name == want); if (AIBasePlan.Widen.Worker(d.Id) is string w && w != want) AIBaseWiden.Release(d, AIBasePlan.Widen); }
        }
        string who = AIBaseWiden.Pick(d, AIBasePlan.Widen, members, 0, unix, mx, my);
        if (who == null) NoPick(d, AIBasePlan.Widen, members, 0, unix); else AIBasePlan.Widen.NoPickForget(d.Id);
        if (who != Me) return false;
        return AIBaseWidenSteps.StartStep(server, player, d, step, now);
    }

    static bool StartSkill(World server, Entity player, BasePlanDig d, float now)
    {
        var ws = AIBasePlan.Widen; long unix = AIBasePlan.Unix;
        var c = new AICandidate { kind = "basedig", key = "basedig:" + d.Id, tile = new int2(d.Todo.Count > 0 ? d.Todo[0].x0 : 0, d.Todo.Count > 0 ? d.Todo[0].y : 0) };
        var s = AIActions.Make(c);
        if (s == null) return false;
        AIBody.StartSkill(server, player, s, now);
        if (AIBody.Current == s && s.Status == SkillStatus.Running) return true;
        AIBaseWiden.Release(d, ws);
        if (s.Status == SkillStatus.Done) { Log($"dig {d.Id} {Me} finished on start: {s.Reason}"); return false; }
        var o = AIBaseWiden.WorkerFailed(ws, Me, s.Reason, unix);
        Log($"dig {d.Id} {Me} could not start: {s.Reason} → {(o == AIBaseWiden.WorkerOut.Rest ? "rests 30 min" : "tried again later")}");
        return false;
    }

    /// <summary>AIBody's '/ai stop' (this member's scope): its hold on the job let go — the job stays open (the next pick takes a worker; 고침2: not this
    /// member as the worker before, Core MemberStop). 고침1 (사용자 결정 2026-11-20): no rest from widening.</summary>
    public static void HostStop()
    {
        try
        {
            string me = Me;
            var d = AIBaseWiden.MemberStop(AIBasePlan.Widen, AIBasePlan.WidenRecord(), me);
            if (d == null) return;
            Log($"dig {d.Id}: {me} let go by the host (/ai stop) — the job stays open for another member");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basewiden: stop failed", e); }
    }

    /// <summary>
    /// 고침2 (사용자 결정 2026-11-20 "호스트가 시킨 일을 하는 도중에는 안 끌어가게 해"): this member works what the host asked now — its goal is the
    /// host's own (/ai goal: source "host"), or its goal or running plan carries a host instruction it follows (AIHostOrders 따름, the order's
    /// Source = that goal / plan source). An upper-LLM goal of its own (no instruction carried) is not: D15 as before. The instruction ended,
    /// put off, stuck or closed (not 따름) or the goal / plan gone → false again.
    /// </summary>
    // 고침3 (HEAD, 검수 하2): each member's upper-LLM answer marks the host instructions its report carried (the report's _reqOrderSeq) as
    // answered — a 받음 one is no longer the host's work to widening, an order in the answer or not (AIPlanner.Apply → AIExpedition.UpperAnswered)
    // (kept with the planner state it was read from: a new state, its order ids from 1 again, reads 0)
    static readonly Dictionary<string, (object st, int seq)> _answered = new Dictionary<string, (object st, int seq)>(StringComparer.Ordinal);
    static int AnsweredSeq(object st) => _answered.TryGetValue(Me, out var v) && ReferenceEquals(v.st, st) ? v.seq : 0;
    internal static void UpperAnswered()
    {
        try { var p = AIPlanner.Cur; if (p != null && p._reqOrderSeq > AnsweredSeq(p)) _answered[Me] = (p, p._reqOrderSeq); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basewiden: answer mark failed", e); }
    }
    internal static bool HostWork()
    {
        var g = AIBrain.Goal; var p = AIPlanner.Cur; bool real = g != null && g.IsReal;
        if (real && GoalSource.IsHost(g.source)) return true;
        if (p == null) return false;
        return AIBaseWiden.HostWorkOf(real, g?.source, p.Plan.Active, p.Plan.Source, p.Orders, Time.realtimeSinceStartup, AnsweredSeq(p), p.Delivery != null);   // 고침3: the rule in Core (검수 하5), 받음 ends with the answer too
    }

    // 고침1 (조사 2026-11-20 4절 줄 A): Pick named nobody for an open job — each member's why (Core NoPickSay: said again only when the words
    // change, the clocks left out; a pick made forgets them; 고침3: never in the 3 s turn gap); built only on a null pick, at most once a second a member
    static void NoPick(BasePlanDig d, WidenState ws, List<WidenMember> members, int minRed, long unix)
    {
        string line = AIBaseWiden.NoPickSay(d, ws, members, minRed, unix);
        if (line != null) Log(line);
    }

    /// <summary>1차 X4: the members as the pick sees them now (each one's own look of the last 3 s).</summary>
    internal static List<WidenMember> MembersNow(float now) => Members(now, "");
    // review-impl2 하C: the station kinds this member knows (its view and memory), read once in 10 s
    static readonly Dictionary<string, (float at, HashSet<string> s)> _stations = new Dictionary<string, (float at, HashSet<string> s)>(StringComparer.Ordinal);
    static HashSet<string> StationsNow(World server, Entity player, float now)
    {
        if (_stations.TryGetValue(Me, out var v) && now - v.at < 10f) return v.s;
        var s = new HashSet<string>(StringComparer.Ordinal);
        try { foreach (var k in AISmelt.KnownStations(server, player)) s.Add(k.id.ToString()); } catch { }
        _stations[Me] = (now, s); return s;
    }
    // the doors in this member's bag, read once in 2 s
    static readonly Dictionary<string, (float at, int n)> _doors = new Dictionary<string, (float at, int n)>(StringComparer.Ordinal);
    static int DoorsNow(World server, Entity player, float now)
    {
        if (_doors.TryGetValue(Me, out var v) && now - v.at < 2f) return v.n;
        AIBaseWidenDoorRun.BagDoor(server, player, out int n); _doors[Me] = (now, n); return n;
    }

    // the members for the pick: each one's own look of the last 3 s (an older one: in the world, not free now); waiting — on the job's key
    static List<WidenMember> Members(float now, string key)
    {
        var l = new List<WidenMember>();
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            WidenMember m;
            if (_self.TryGetValue(a.Name, out var s) && now - s.at <= SelfFresh) m = s.m;
            else m = new WidenMember { Name = a.Name, Busy = true, Stale = true };
            m.Waiting = key != "" && (key == AIBaseWiden.FarmKey || key == SignalNow.FirstFarmKey
                ? AIBasePlan.FarmWaiting(a.Name) : AIBasePlanPlace.WaitKey(a.Name) == key || AIBasePlanPlace.DefersKey(a.Name, key));   // 3판 2.4-4: a no-slot deferral of the key too
            l.Add(m);
        }
        return l;
    }

    // the signal key the job widens for (its signal waits on it); "" none (a design's own digs: P4 · P5 · the test command)
    static string KeyOf(BasePlanRecord rec, BasePlanDig d) => rec?.Signals.Find(s => s.Wait == d.Id)?.Key ?? "";

    // a member's mining damage read once in 2 s (the bag read is not made every frame of every member)
    static readonly Dictionary<string, (float at, int pick)> _pick = new Dictionary<string, (float at, int pick)>(StringComparer.Ordinal);
    internal static int PickNow(World server, Entity player, float now)
    {
        if (_pick.TryGetValue(Me, out var p) && now - p.at < 2f) return p.pick;
        int v = AIBasePlan.PickOf(server, player); _pick[Me] = (now, v); return v;
    }

    /// <summary>The area code of a tile as it is now (S4's live read) — Recheck's and the breach look's one reader.</summary>
    internal static char Live(AITileReader tr, int x, int y) => AIBaseAreaRead.LiveCode(tr, x, y);

    /// <summary>The job's dig context: the input it was judged on (or the last judged map with the facts of now), dug tiles open, its user_walls.</summary>
    internal static DigContext Ctx(World server, Entity player, BasePlanDig d, float now)
    {
        if (d == null) return null;
        if (_ctxJob == d.Id && _ctx != null) return _ctx;
        if (_ctxJob == d.Id && now < _ctxAt) return null;
        _ctxJob = d.Id; _ctxAt = now + CtxRetry; _ctx = null;
        var input = AIBasePlan.DigInput(server, player, d);
        if (input?.DigFacts == null) return null;
        var c = AIBaseDigRules.Context(input, input.DigFacts);
        var code = c.Code; var dug = new HashSet<(int x, int y)>(input.Dug);
        c.Code = (x, y) => dug.Contains((x, y)) ? '.' : code(x, y);   // the tiles dug before the map was read: open now
        c.UserWalls = AIBaseDigRules.JobUserWalls(d);                // B7: a person's wall dug unless the answer said user_walls false there
        _ctx = c;
        return c;
    }

    /// <summary>A tile's wall reduction from the map's tileset and the wall data (null: not known — MineSkill's own check decides).</summary>
    internal static Func<int, int, int?> Reduction(DigContext c)
    {
        if (c?.F?.WallData == null) return null;
        return (x, y) => { string ts = c.A.Tileset(x, y); if (ts == "") return null; var wd = c.F.WallData(ts); return wd?.reduction; };
    }

    /// <summary>
    /// H8: '/ai baseplan dig x1 y1 x2 y2' (testcmds.on) — the rect's tiles through Check on the last judged map (no LLM): a planned job of
    /// the kept tiles and the start line. "" made (why: the reply); else why not.
    /// </summary>
    public static string TestJob(World server, Entity player, BasePlanRecord rec, int x1, int y1, int x2, int y2, out BasePlanDig made)
    {
        made = null;
        if (rec == null) return "기지 설계가 먼저 있어야 함";
        var open = AIBaseWiden.Job(rec);
        if (open != null) return $"열린 캐기 일감 {open.Id}({open.State})이 이미 있음 — /ai base 캐기 멈춤 뒤에";
        var d = AIBaseWiden.NewJob(rec, "test", AIBasePlan.Unix);
        _ctxJob = null;
        var input = AIBasePlan.DigInput(server, player, d);
        if (input?.DigFacts == null) return "판단한 지도나 캐기 사실을 읽지 못함(먼저 /ai baseplan judge)";
        var c = AIBaseDigRules.Context(input, input.DigFacts);
        var tiles = new List<(int x, int y)>();
        for (int x = Math.Min(x1, x2); x <= Math.Max(x1, x2); x++) for (int y = Math.Min(y1, y2); y <= Math.Max(y1, y2); y++) tiles.Add((x, y));
        var skipped = new List<BasePlanSkip>();
        var keep = AIBaseDigRules.Check(c, tiles, skipped);
        if (keep.Count == 0) { AIBasePlan.DigInputDrop(d.Id); return $"캘 칸 없음({tiles.Count}칸 모두 빠짐: {string.Join("; ", skipped.ConvertAll(s => $"({s.X},{s.Y}) {s.Why}").GetRange(0, Math.Min(4, skipped.Count)))})"; }
        AIBaseWiden.SetTodo(d, keep);
        AIBaseWiden.Snapshot(d, input.Area, c.Base);   // 1차 X1 (plan-6 3.1): area · base0 · rim0 · exits0 · parts0 (nothing acts on them before X6)
        rec.Digs.Add(d);
        made = d;
        return "";
    }
}

/// <summary>
/// 기지 넓히기 W2 (2.2 · 2.9) · 1차 X6 (plan-6 3.2): one turn of a widen dig job by this member — up to 6 tiles: the next tile claimed, read
/// again, walked to (no wall broken on the way), dug by MineSkill, dug into the job and S4's range; a tile open to the outside goes into
/// opened (no put-back: the seal after the dig closes the widened range, told once). After 6 tiles the turn ends (the worker before: 3 s).
/// Every tick reads the job first. The Core rules decide; this only acts.
/// </summary>
public class BaseDigSkill : AISkill
{
    enum Ph { Walk, Mine }
    const float WalkSeconds = 60f, NoProgressSeconds = 6f, TouchEvery = 1f, Reach = 1.7f;
    static readonly StallPolicy WalkPolicy = StallPolicy.HardSeconds(WalkSeconds);
    readonly string _id;
    Ph _ph; int _done, _dugByMe; (int x, int y) _t; int2 _stand;
    readonly AIWalkStep _walk = new AIWalkStep(); float _touchAt;
    MineSkill _mine; int _hpLast = -2; float _hpAt = -1f;
    bool _hadWalkFail, _loopEntered, _reportedTileFailure;
    WalkFailWords _lastWalk; SkillEnd _lastEnd;
    public override bool SuppressFailureReport => _reportedTileFailure;
    string Me => AIAgent.Cur?.Name ?? "";
    static void Log(string s) => AIPlayerSpikeMod.Log("BASEWIDEN " + s);

    public BaseDigSkill(string jobId) { _id = jobId; Name = "기지 넓히기"; string rawKey = "basedig:" + jobId; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, "basedig:d#")); }
    BasePlanDig D => AIBasePlan.WidenRecord()?.Dig(_id);

    bool Fail(string why) { Status = SkillStatus.Failed; Reason = why; return false; }
    void Subs(World server)
    {
        if (_mine != null) { _mine.Status = SkillStatus.Cancelled; _mine.Cleanup(server); _mine = null; }
        _walk.Stop();
    }

    public override bool Start(World server, Entity player, float now)
    {
        _touchAt = now;
        if (Next(server, player, now, out string why)) return true;
        if (!_loopEntered) return Fail(why);
        FinishTurn(D, why);
        return false;
    }

    static BaseDigJobEnd JobEndOf(BasePlanDig d)
        => d == null ? BaseDigJobEnd.StoppedOther : AIWalkStepRules.JobEndOf(d.Open, d.Phase, d.State, d.StopWhy);

    BodyInput FinishTurn(BasePlanDig d, string nextWhy)
    {
        var res = AIWalkStepRules.BaseDigOutcome(_dugByMe, _hadWalkFail, JobEndOf(d), nextWhy, _lastWalk?.Reason, waitingOnly: false);
        if (res.CarryWalk && _lastWalk != null) { NoteWalk(_lastWalk); return Finish(SkillStatus.Failed, _lastWalk.Reason, _lastEnd); }
        return Finish(res.Failed ? SkillStatus.Failed : SkillStatus.Done, res.Reason);
    }

    // the next tile of this turn (a few tried in one frame: skipped ones, open ones); false with why when none now
    bool Next(World server, Entity player, float now, out string why)
    {
        why = "";
        _loopEntered = false;
        var d = D; var ws = AIBasePlan.Widen; long unix = AIBasePlan.Unix;
        if (d == null || !d.Open || d.Phase != AIBaseWiden.PhDig) { why = "캐기 일감이 끝남"; return false; }
        if (!AIBasePlan.DigOn) { why = "캐기 꺼짐(baseplan-dig.off) — 일감은 열어 둠"; return false; }
        if (_done >= AIBaseWiden.TurnTiles)
        {
            AIBaseWiden.TurnEnd(d, ws, Me, unix);   // 1차 X6 (plan-6 3.2-3, 결정 8): the turn ends — the worker before, taken again after 3 s unless the brain moved on
            why = AIWalkStepRules.TurnLimitText(_dugByMe, _done);
            return false;
        }
        var c = AIBaseWidenRun.Ctx(server, player, d, now);
        if (c == null) { why = "캐기 사실 없음"; return false; }
        _loopEntered = true;
        var red = AIBaseWidenRun.Reduction(c);
        int pick = AIBaseWidenRun.PickNow(server, player, now);
        var tr = new AITileReader(server);
        for (int i = 0; i < 4; i++)
        {
            var pos = AIBody.Pos(server, player);
            var nt = AIBaseWiden.NextFor(c, d, ws, Me, pos.x, pos.z, pick, red, unix, now);
            if (nt == null) { why = AIBaseWiden.NoNextWhy(c, d, ws, Me, pick, red, unix, now, out _); return false; }
            var t = nt.Value; var p = new int2(t.x, t.y);
            ws.Claims.Claim(t, Me, now);
            if (!tr.HasWall(p, out _, out _, out _))
            {
                // open already (another dug it, it fell): dug, pinned — open to the outside: into opened as well
                if (Breach(server, tr, c, d, t, out var bt)) Opened(d, t, bt);
                DugTile(server, d, t, "이미 열림", false);
                if (!d.Open || d.Phase != AIBaseWiden.PhDig) { why = "일감 끝"; return false; }
                if (_done >= AIBaseWiden.TurnTiles)
                {
                    AIBaseWiden.TurnEnd(d, ws, Me, unix);
                    why = AIWalkStepRules.TurnLimitText(_dugByMe, _done);
                    return false;
                }
                continue;
            }
            var jobTiles = new HashSet<(int x, int y)>(AIBaseWiden.Tiles(d.Todo)); foreach (var x in AIBaseWiden.Tiles(d.Dug)) jobTiles.Add(x);
            string bad = AIBaseDigRules.Recheck(c, (x, y) => AIBaseWidenRun.Live(tr, x, y), t.x, t.y, jobTiles);
            if (bad == null) bad = AIEdge.OtherMemberWidenRefusal(p);
            if (bad != null)
            {
                ws.Claims.Release(t, Me);
                AIBaseWiden.Skip(d, t, bad);
                AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} ({t.x},{t.y}) skipped: {bad}");
                if (AIBaseWiden.Finish(d, unix) != "") { AIBaseWidenRun.Ended(d); why = "일감 끝"; return false; }
                continue;
            }
            if (!StandFor(server, player, tr, p, pos, out _stand))
            {
                Failed(d, t, "설 칸 없음", now);
                if (!d.Open || d.Phase != AIBaseWiden.PhDig) { why = "일감 끝"; return false; }
                continue;
            }
            _t = t; _ph = Ph.Walk; _hpAt = -1f; _hpLast = -2;
            _walk.Start(server, player, _stand, 0.45f, now, WalkPolicy);
            Facts.Add($"dig {d.Id} ({t.x},{t.y}) stand ({_stand.x},{_stand.y})");
            return true;
        }
        why = "네 칸을 건너뜀 — 다음 차례에";
        return false;
    }

    // a stand beside the wall: a 4-next tile one can stand on (not a shut door, not an object), the nearest to the member
    static bool StandFor(World server, Entity player, AITileReader tr, int2 wall, float3 pos, out int2 stand)
    {
        stand = default; float best = float.MaxValue; bool ok = false;
        var shut = AIEdge.ShutDoorsNear(server, wall, 8);
        HashSet<int2> blocked; try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = null; }
        foreach (var dv in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) })
        {
            var n = wall + dv;
            if (!AIEdge.StandOk(tr, n, blocked, shut)) continue;
            float dd = math.distance(pos.xz, (float2)n);
            if (dd < best) { best = dd; stand = n; ok = true; }
        }
        return ok;
    }

    // Core's failure table: 3 min out, the second time skipped
    // whyKey: why as the failure keys read it (a walk's no-way facts as their stable key, AIWalkStep.FailKey); null: why itself
    void Failed(BasePlanDig d, (int x, int y) t, string why, float now, string whyShape = null)
    {
        string text = $"({t.x},{t.y}) {why}";
        AIPlanner.RecordFailure(Name, "basedig:#,#", $"(#,#) {whyShape ?? why}", text, new[] { $"({t.x},{t.y})" }, AIBrain.Goal.IsReal ? AIBrain.Goal.Text : "", now);
        _reportedTileFailure = true;
        var ws = AIBasePlan.Widen;
        ws.Claims.Release(t, Me);
        var o = AIBaseWiden.TileFailed(d, ws, t, why, AIBasePlan.Unix);
        AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} ({t.x},{t.y}) {why} → {(o == AIBaseWiden.TileOut.Skip ? "skipped" : "left out 3 min")}");
        if (AIBaseWiden.Finish(d, AIBasePlan.Unix) != "") AIBaseWidenRun.Ended(d);
    }

    // the tile gone: into the job's dug and S4's range at once (2.2 5), saved, the wait tick (progress for the craft step's clock)
    void DugTile(World server, BasePlanDig d, (int x, int y) t, string how, bool directDig)
    {
        var ws = AIBasePlan.Widen;
        if (!AIBaseWiden.Dug(d, ws, t, Me, AIBasePlan.Unix)) return;
        AIBaseWiden.WorkerOk(ws, Me);
        AIBasePlan.PinDug(d, new List<(int y, int x0, int x1)> { (t.y, t.x, t.x) });
        _done++;
        if (directDig) _dugByMe++;
        AIBasePlan.WidenChanged($"BASEWIDEN dug {d.Id} ({t.x},{t.y}) {Me} {how} — {AIBaseWiden.Line(d)}", progress: true);
        if (AIBaseWiden.Finish(d, AIBasePlan.Unix) != "") AIBaseWidenRun.Ended(d);
    }

    // 1차 X6 (plan-6 3.2-1): a dug tile open to the outside — into opened (no put-back), the first one told
    void Opened(BasePlanDig d, (int x, int y) t, (int x, int y) at)
    {
        bool first = AIBaseWiden.OpenedTile(d, t);
        AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} ({t.x},{t.y}) open to the outside at ({at.x},{at.y}) — opened (sealed after the dig)");
        if (first) AIBaseTidyRun.Tell(AIBaseWiden.OpenedText(at));
    }

    // 2.2 6: an open tile out of the base 8-next to the dug tile, not seen open before
    static bool Breach(World server, AITileReader tr, DigContext c, BasePlanDig d, (int x, int y) t, out (int x, int y) at)
    {
        at = default;
        var dug = new HashSet<(int x, int y)>(AIBaseWiden.Tiles(d.Dug));
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                var n = (t.x + dx, t.y + dy);
                if (c.Base.Contains(n) || dug.Contains(n) || AIBasePlan.Covers(n.Item1, n.Item2) == true) continue;
                char code = AIBaseWidenRun.Live(tr, n.Item1, n.Item2);
                if (code == '\0' || code == '?' || code == '#' || code == 'B' || code == 'S' || code == 'f') continue;
                at = n; return true;
            }
        return false;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var d = D; var ws = AIBasePlan.Widen; long unix = AIBasePlan.Unix;
        // the job first: ended (the host's stop, the base moved, the clock) or past its dig → stop now (D3: the swing stops at once)
        if (d == null || !d.Open || d.Phase != AIBaseWiden.PhDig) { Subs(server); return Finish(SkillStatus.Cancelled, "캐기 일감이 멈춤"); }
        if (now >= _touchAt) { _touchAt = now + TouchEvery; AIBaseWiden.Touch(d, ws, unix); ws.Claims.Claim(_t, Me, now); }
        var tr = new AITileReader(server);
        switch (_ph)
        {
            case Ph.Walk:
            {
                if (!AIBasePlan.DigOn) { Subs(server); ws.Claims.Release(_t, Me); return Finish(SkillStatus.Done, "캐기 꺼짐 — 일감은 열어 둠"); }
                var me = AIBody.Pos(server, player);
                float2 dir = AIBody.DirTo(me, new float2(_stand.x, _stand.y));
                var ns = _walk.Step(server, player, now, out var walkIn, arriveNow: math.distance(me.xz, new float2(_stand.x, _stand.y)) <= 0.6f, holdSlot: 0, directOk: () => AIEdge.DirectStepOk(server, me, dir), directDir: dir);
                if (ns == WalkStatus.Arrived)
                {
                    _walk.Stop();
                    if (!tr.HasWall(new int2(_t.x, _t.y), out _, out _, out _))
                    {
                        var c = AIBaseWidenRun.Ctx(server, player, d, now);
                        if (c != null && Breach(server, tr, c, d, _t, out var at)) Opened(d, _t, at);
                        DugTile(server, d, _t, "이미 열림", false);
                        if (!d.Open || d.Phase != AIBaseWiden.PhDig) return FinishTurn(d, "일감 끝");
                        return Next(server, player, now, out string wOpen) ? BodyInput.Idle : FinishTurn(d, wOpen);
                    }
                    string protectBad = AIEdge.OtherMemberWidenRefusal(new int2(_t.x, _t.y));
                    if (protectBad != null)
                    {
                        ws.Claims.Release(_t, Me);
                        AIBaseWiden.Skip(d, _t, protectBad);
                        AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} ({_t.x},{_t.y}) skipped before mine: {protectBad}");
                        if (AIBaseWiden.Finish(d, unix) != "") { AIBaseWidenRun.Ended(d); return FinishTurn(d, "일감 끝"); }
                        return Next(server, player, now, out string wSkip) ? BodyInput.Idle : FinishTurn(d, wSkip);
                    }
                    _mine = new MineSkill(new int2(_t.x, _t.y), false) { StartTime = now, StartPos = me };
                    if (!_mine.Start(server, player, now))
                    {
                        var mine = _mine; _mine = null;
                        if (mine.End == SkillEnd.TargetGone || !tr.HasWall(new int2(_t.x, _t.y), out _, out _, out _))
                        {
                            var c = AIBaseWidenRun.Ctx(server, player, d, now);
                            if (c != null && Breach(server, tr, c, d, _t, out var at)) Opened(d, _t, at);
                            DugTile(server, d, _t, "이미 열림", false);
                            if (!d.Open || d.Phase != AIBaseWiden.PhDig) return FinishTurn(d, "일감 끝");
                            return Next(server, player, now, out string wGone) ? BodyInput.Idle : FinishTurn(d, wGone);
                        }
                        string why = mine.Reason; var mf = mine.ResolveFailure();
                        if (mine.Walk != null && mine.Walk.Owns(why))
                        {
                            _lastWalk = WalkFailWords.Carry(mine.Walk, why, "캐기 시작 못 함: ", "", null, null, null, null, mf.Shape, mf.ReasonTarget);
                            _lastEnd = mine.End;
                            _hadWalkFail = true;
                        }
                        if (why.StartsWith("도구 부족", StringComparison.Ordinal)) { ws.Claims.Release(_t, Me); AIBaseWiden.Skip(d, _t, why); string skipText = $"({_t.x},{_t.y}) {why}"; AIPlanner.RecordFailure(Name, "basedig:#,#", $"(#,#) {mf.Shape}", skipText, new[] { $"({_t.x},{_t.y})" }, AIBrain.Goal.IsReal ? AIBrain.Goal.Text : "", now); _reportedTileFailure = true; AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} ({_t.x},{_t.y}) skipped: {why}"); if (AIBaseWiden.Finish(d, unix) != "") AIBaseWidenRun.Ended(d); }
                        else Failed(d, _t, "캐기 시작 못 함: " + why, now, "캐기 시작 못 함: " + mf.Shape);
                        return Next(server, player, now, out string w2) ? BodyInput.Idle : FinishTurn(d, w2);
                    }
                    _ph = Ph.Mine;
                    return BodyInput.Idle;
                }
                if (ns == WalkStatus.Failed)
                {
                    _lastWalk = _walk.Words("설 칸까지 못 감: ");
                    _lastEnd = _walk.FailCode;
                    _hadWalkFail = true;
                    Subs(server); Failed(d, _t, "설 칸까지 못 감: " + _walk.FailReason, now, "설 칸까지 못 감: " + _walk.FailReasonShape);
                    return Next(server, player, now, out string w2) ? BodyInput.Idle : FinishTurn(d, w2);
                }
                return walkIn;
            }
            default:
            {
                // 2.9: 6 s with no change of the wall's health while in reach — the tile left out (MineSkill only observes it)
                var me = AIBody.Pos(server, player);
                if (math.distance(me.xz, new float2(_t.x, _t.y)) <= Reach)
                {
                    int hp = AIWallData.TileEntityHealth(server, new int2(_t.x, _t.y));
                    if (_hpAt < 0f || hp != _hpLast) { _hpLast = hp; _hpAt = now; }
                    else if (now - _hpAt > NoProgressSeconds && tr.HasWall(new int2(_t.x, _t.y), out _, out _, out _))
                    {
                        Subs(server); Failed(d, _t, $"{NoProgressSeconds:0}초 무진척", now, "#초 무진척");
                        return Next(server, player, now, out string w2) ? BodyInput.Idle : FinishTurn(d, w2);
                    }
                }
                var bi = _mine.Tick(server, player, now);
                if (_mine.Status == SkillStatus.Running) return bi;
                var mine = _mine; _mine = null;
                bool ok = mine.Status == SkillStatus.Done;
                bool dugByMe = mine.DugByMe;
                string why = mine.Reason; var mf = mine.ResolveFailure();
                bool mineWalkFail = mine.Status == SkillStatus.Failed && mine.Walk != null && mine.Walk.Owns(why);
                WalkFailWords mineWalk = mineWalkFail ? WalkFailWords.Carry(mine.Walk, why, "캐기 실패: ", "", null, null, null, null, mf.Shape, mf.ReasonTarget) : null;
                SkillEnd mineEnd = mineWalkFail ? mine.End : SkillEnd.None;
                mine.Cleanup(server);
                if (tr.HasWall(new int2(_t.x, _t.y), out _, out _, out _))
                {
                    if (mineWalkFail) { _lastWalk = mineWalk; _lastEnd = mineEnd; _hadWalkFail = true; }
                    if (why.StartsWith("도구 부족", StringComparison.Ordinal)) { ws.Claims.Release(_t, Me); AIBaseWiden.Skip(d, _t, why); string skipText = $"({_t.x},{_t.y}) {why}"; AIPlanner.RecordFailure(Name, "basedig:#,#", $"(#,#) {mf.Shape}", skipText, new[] { $"({_t.x},{_t.y})" }, AIBrain.Goal.IsReal ? AIBrain.Goal.Text : "", now); _reportedTileFailure = true; AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} ({_t.x},{_t.y}) skipped: {why}"); if (AIBaseWiden.Finish(d, unix) != "") AIBaseWidenRun.Ended(d); }
                    else Failed(d, _t, "캐기 실패: " + why, now, "캐기 실패: " + mf.Shape);
                }
                else
                {
                    var c = AIBaseWidenRun.Ctx(server, player, d, now);
                    if (c != null && Breach(server, tr, c, d, _t, out var at)) Opened(d, _t, at);   // 1차 X6: opened, never put back
                    DugTile(server, d, _t, dugByMe ? (ok ? "" : "(" + why + ")") : "이미 열림", dugByMe);
                }
                // H5: digging off — the tile in hand finished, no next one (the job left open)
                return Next(server, player, now, out string w) ? BodyInput.Idle : FinishTurn(d, w);
            }
        }
    }

    public override void Cleanup(World server)
    {
        Subs(server);
        try { AIBasePlan.Widen.Claims.Release(_t, Me); } catch { }
    }

    public override string Progress(World server, Entity player)
    {
        var d = D;
        return d == null ? "기지 넓히기" : $"{AIBaseWiden.Line(d)}, 지금 ({_t.x},{_t.y}) {(_ph == Ph.Walk ? "로 가는 중" : "캐는 중")}";
    }
}
