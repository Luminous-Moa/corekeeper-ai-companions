// AIPlanner — the plan queue's side of 공용생활 (shared base life; 실행층 정비 share-design-craft-review R1 · R3 · G1 · G2 · G5,
// 공용생활 design.md 5-2 · 5-3 · 10절 · 11절; the decisions are Core/AIPlanShare.cs). The 공용 side (AIShare) owns the claims,
// the owed ledger and what the deposit / tidy steps are; this file puts them in the plan and fails them softly.
//  - deposit / tidy steps (kind marked by the queue, AIPlanQueue.InsertBefore(…, kind)): one that cannot start or ends not
//    done is passed over with one event line (R1) — never C5; a tidy that was the last step ends the
//    plan as done (plan_done). Whatever the switches (G8).
//  - The plan may gain owed deposits at any base. Bag tidy steps come from an explicit store.
//  - the public AIShare API does not catch inside (검수 impl-1): every call here is wrapped.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    // §11 여러 기지: in any shared base (the main base or an outpost, TidyRadius = BaseChestRadius) — the deposits
    private static bool AtAnyBase(World server, Entity player)
    {
        try { float3 p = AIBody.Pos(server, player); return AIShare.BaseAt(p.x, p.z, out _); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: shared base check failed", e); return false; }
    }
    // in the main base (AIShare.SharedBase: the host's base, else the core) — gear reports and T1
    private static bool AtMainBase(World server, Entity player)
    {
        try { float3 p = AIBody.Pos(server, player); return AIShare.InMainBase(p.x, p.z); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: main base check failed", e); return false; }
    }
    // inside the main base or within the main base tidy margin (excluding outposts) — explicit store tidy
    private static bool AtMainBaseForTidy(World server, Entity player)
    {
        try { float3 p = AIBody.Pos(server, player); return AIShare.CanTidyAt(p.x, p.z); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: main base tidy check failed", e); return false; }
    }

    // R1: a deposit / tidy step code put in that cannot start or lost its goal — passed over (never C5, never held): its result (막힘 ·
    // 건너뜀) goes through Settle, which goes on to the next step or ends the plan as done (T1 is never put after a tidy)
    private static void SoftSkip(World server, Entity player, PlanStep st, string kind, string why, StepWhy stepWhy = StepWhy.None)
    {
        var errandFail = stepWhy == StepWhy.NoChestRoom ? ErrandFailKind.ChestFull
            : stepWhy == StepWhy.ChestNoWay ? ErrandFailKind.WalkBlocked
            : ErrandFailKind.Other;
        var r = DecideNow(new StepEndIn { Path = StepPath.SoftFail, Why = stepWhy, ErrandFail = errandFail, Step = (st?.Text ?? "") + AIPlanShare.ReportMark(kind), Source = S.Plan.Source, GoalDo = st?.Do, Detail = $"{AIPlanShare.Label(kind)} 건너뜀 — {why}" });
        Settle(server, player, r);
    }

    // A skipped store takes the steps right after it for the same item and chest with it. A skipped tidy records its failure, clears any
    // tracked gear-move step mapping, and invalidates the share walk.
    private static void SoftSide(StepResult r)
    {
        var st = S.Plan.Current; string kind = S.Plan.KindOf(st);
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: code step {S.Plan.Index + 1}/{S.Plan.Count} '{st?.Text}' ({kind}) passed over: {r.What}");
        int same = S.Plan.DropSameStores();
        if (same > 0) AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: {same} more '{st.Item}' into {st.Where} passed over with it");
        if (kind == AIPlanShare.Tidy && st != null)
        {
            UMove.Steps.Remove(st);
            try { AIShare.TidyFailed(S.Plan.Source, st.Item, r.ErrandFail); } catch (Exception e) { AIPlayerSpikeMod.LogError("planner: tidy failed note failed", e); }
        }
        // a deposit that could not go: its owed entries stay in the 공용 ledger (they are taken out only by a confirmed store)
        S._shareWalkDirty = true;
    }

    // DepositSteps(false) returns the excess taken in this step. Away from a base the ledger holds it.
    // R6 (G1): what the step moved out beyond my share is said with the step's end (AISmelt.OwedAfterStep, read once).
    private static void ShareAfterDone(World server, Entity player, string goalText, string source, bool confirmedMove)
    {
        try
        {
            var cur = S.Plan.Current; string kind = S.Plan.KindOf(cur);
            if (confirmedMove && AITestSwitches.ChestSortActive && kind == AIPlanShare.Tidy && cur != null)
            {
                AIShare.TidyPut(cur.Item, cur.Where);
                if (cur.Slot >= 0) UnusedStepDone(server, player, cur);
            }
            bool atBase = AtAnyBase(server, player);
            var owed = AISmelt.OwedAfterStep(source, goalText);
            if (owed != null && owed.Count > 0) AddEventRecord(EventRecord.StorageDepositOwedPending(owed, atBase, source), force: true);
            if (atBase && AIPlanShare.DepositAfter(true, kind))
            {
                var dep = AIShare.DepositSteps(false);
                if (dep != null && dep.Count > 0)
                {
                    S.Plan.InsertBefore(S.Plan.Index + 1, dep, AIPlanShare.Deposit); S._shareWalkDirty = true;
                    AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: inserted by=code:deposit after '{cur?.Text}': {string.Join(" → ", dep.ConvertAll(x => x.Text))}");
                }
            }
            PickupAfterDone(server, player, goalText, source);
            if (AIPlanShare.T1(true, S.Plan.HasNext, AtMainBase(server, player), kind))
                BagTidyT1Held();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: deposit / tidy after a step failed", e); }
    }

    // Before leaving a base, return owed items once per step (separate turns for done-first steps).
    private static PlanStep ShareBeforeStep(World server, Entity player, PlanStep st, bool doneFirst = false)
    {
        try
        {
            PickupAtStart(st);   // 공용 용광로 순서 6-3: a pickup step starting — its chests looked at again (off: none)
            if (!AIPlanShare.BeforeStep(st, S.Plan.KindOf(st), AIPlanRules.IsHostTrigger(S.PlanTrigger), AIPlanShare.SeenFor(doneFirst, S._shareBefore, S._shareBeforeFirst))) return st;
            float3 me = AIBody.Pos(server, player); var (mx, my, _) = AIShare.SharedBase();
            bool leavesHere = AIShare.BaseAt(me.x, me.z, out var sb) && AIPlanShare.LeavesBase(st, sb.X, sb.Y, AIShareRules.TidyRadius);
            bool leavesMain = AIShare.InMainBase(me.x, me.z) && AIPlanShare.LeavesBase(st, mx, my, AIShareRules.TidyRadius);
            if (!leavesHere && !leavesMain) return st;
            var dep = AIShare.DepositSteps(true, true);   // 상자분류정리 D-S1 (review-ds1 C3): leaving the base — the carried items too
            if (dep != null && dep.Count > 0) S.Plan.InsertBefore(S.Plan.Index, dep, AIPlanShare.Deposit);
            if (!ReferenceEquals(S.Plan.Current, st))
            {
                S._shareWalkDirty = true;
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: inserted by=code before '{st.Text}' (leaves the base): {string.Join(" → ", S.Plan.Steps().GetRange(S.Plan.Index, S.Plan.IndexOf(st) - S.Plan.Index).ConvertAll(x => x.Text + "[" + S.Plan.KindOf(x) + "]"))}");
            }
            return S.Plan.Current;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: deposit before a step failed", e); return S.Plan.Current ?? st; }
    }

    // R3 2a (Apply, right after Set and P1 · P2): a new plan at the base starts with the owed deposit — only the steps that
    // can start now (a received plan's first step that cannot start holds the plan, so none is put in that would)
    // G6: not in a plan answering the host's own words (the host waits for it); Apply calls this only after step 1 was checked
    private static void ShareSetFront(World server, Entity player)
    {
        try
        {
            if (IsInvalidUseStep(S.Plan.Current)) return;
            if (AIPlanRules.IsHostTrigger(S.PlanTrigger) || !AtAnyBase(server, player)) return;
            var dep = AIShare.DepositSteps(true);
            if (dep == null || dep.Count == 0) return;
            var ok = dep.FindAll(x => CheckGoal(server, player, x, x.Count) == null);
            if (ok.Count == 0) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: owed deposit not put at the plan's front: none can start now"); return; }
            S.Plan.InsertBefore(0, ok, AIPlanShare.Deposit); S._shareWalkDirty = true;
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: inserted by=code:deposit at the plan's front: {string.Join(" → ", ok.ConvertAll(x => x.Text))}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: deposit at the plan's front failed", e); }
    }

    // 공용 검수 impl-2 B-2 (impl-3 'dev-3a가 할 것' 2, impl-6): a press site (the craft button AICraft.DepositFirstCalls, the smelt put
    // AISmelt.DepositFirstCap) did not press because the bag holds another's share it would use (AIShare.DepositFirst). While that
    // is wanted (AIShare.DepositFirstWanted, 10 s) the running plan step gets the owed deposit in front of it (DepositSteps(true),
    // kind deposit: the soft failure and the report marks as any code deposit) — only the steps that can start now; the running
    // step is put down (not ended) and starts again after them. None (outside the shared base the 공용 side gives none, no chest,
    // none can start) → the step's own block path as before. Once per step object (AIPlanShare.DepositFirstBefore), every 2 s at
    // most. Called from the planner tick and the ① rules' blocked branch (before R5 and C5). true: put in.
    internal static bool DepositFirstRecheck(World server, Entity player, float now, string from)
    {
        try
        {
            if (!DepositFirstStep(out var st)) return false;
            if (!AIShare.DepositFirstWanted(out string item)) return false;
            if (AIPlanShare.DepositFirstDefer(from, AIBrain.InCombatNow)) return false;   // 검수 7-5: not in a fight (the next tick looks again; nothing used up)
            if (now - S._depFirstAt < 2f) return false;
            S._depFirstAt = now;
            if (!AtAnyBase(server, player)) return false;
            var dep = AIShare.DepositSteps(true);
            if (dep == null || dep.Count == 0) return false;
            S._depFirstUsed.Add(st);
            var ok = dep.FindAll(x => CheckGoal(server, player, x, x.Count) == null);
            if (ok.Count == 0) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: deposit first ({item}) not put before '{st.Text}': none can start now"); return false; }
            S.Plan.InsertBefore(S.Plan.Index, ok, AIPlanShare.Deposit); S._shareWalkDirty = true;
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: inserted by=code:deposit before the running '{st.Text}' (deposit first: {item}, {from}): {string.Join(" → ", ok.ConvertAll(x => x.Text))}");
            AIGoals.ClearGoal(new GoalEnd("공용: 가방의 남의 몫을 먼저 맡김 — 맡기기 단계를 앞에 넣어 다시 시작", "cancelled") { By = EndBy.Code });
            AIBrain.CancelPendingChoices("deposit first");
            AIBody.Stop(server, player, now, "가방의 남의 몫을 먼저 맡김", true);
            StartCurrentStep(server, player, now);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: deposit first before the running step failed", e); return false; }
    }

    // The running plan step a deposit may still go before (st); false: no plan step runs, or this one had its deposit.
    private static bool DepositFirstStep(out PlanStep st)
    {
        st = S.Plan.Current;
        return S.Plan.Active && AIBrain.Goal.IsReal && S.Plan.Owns(AIBrain.Goal.source) && !S._planNext && !S._startCurrent
            && AIPlanShare.DepositFirstBefore(true, st, S.Plan.KindOf(st), S.Plan.Paused != null, S._depFirstUsed);
    }
    // Whether DepositFirstRecheck may put a deposit before the running step here and now; looks only.
    internal static bool CanDepositFirst(World server, Entity player) => DepositFirstStep(out _) && AtAnyBase(server, player);

    // ---- the share walk (R7 · R8 · R4 · R3 3, design.md 10절 1~4): the plan walk is the one count of what this plan draws of shared stock

    // PlanWorldNow's share part: the budget of the walked items (AIShare.Budget, the running plan's place in the order — B6), the
    // items another member holds (only those are limited: no one else holding anything, every count as before) and what I owe
    // impl-5-share-review S1 · K8 (공용 커밋 7 API): the shares are only in the shared base's board-known places — NearShared (the
    // chests beside a station), SharedPlace (a chest / a station); HeldByOthers is the 공용 side's (AIShare.HeldByOthers). 실기 s7: a
    // chest P2 / C5 take from must have a known way (AIChestWay.Check: a no-way record, else a search that records no way; asked once per world).
    private static void ShareWorld(World server, Entity player, PlanWorld w, ICollection<string> items, HashSet<string> baseKeys, AITunnel.MaterialPlans materialPlans)
    {
        try
        {
            var names = new HashSet<string>(StringComparer.Ordinal); foreach (var it in items) if (!string.IsNullOrEmpty(it)) names.Add(it);
            w.Share = AIShare.Budget(names, S.Plan.KeepsSource);
            var held = new Dictionary<string, bool>(StringComparer.Ordinal);
            w.ShareHeld = it => it != null && names.Contains(it) && (held.TryGetValue(it, out bool h) ? h : held[it] = AIShare.HeldByOthers(it));
            foreach (var it in names) { int o = AIShare.OwedCount(it); if (o > 0) w.Owed[it] = o; }   // K6: another's share only (surplus I carry stays mine)
            w.NearShared = (it, where, n) => AIPlanCode.TileOf(where, out int sx, out int sy) ? AIShare.NearShared(it, sx, sy, n) : n;
            w.SharedPlace = SharedPlace;
        }
        catch (Exception e) { w.Share = null; w.ShareHeld = _ => false; w.Owed.Clear(); w.NearShared = null; w.SharedPlace = null; AIPlayerSpikeMod.LogError("planner: share budget failed (walked as before)", e); }
        var member = materialPlans == null ? null : AIAgent.InScope;
        int frame = 0, mapRev = 0;
        object area = null, bases = null;
        if (materialPlans != null)
        {
            if (member == null) materialPlans.Dispose();
            else
            {
                try { frame = Time.frameCount; mapRev = AITravel.MapRev; area = AIBaseArea.ShareNow; bases = AIShare.SharedBases(); }
                catch { materialPlans.Dispose(); }
            }
        }
        var routes = new Dictionary<string, bool>(StringComparer.Ordinal);
        w.ChestRoute = c =>
        {
            if (c == null) return false;
            if (routes.TryGetValue(c.Key, out bool ok)) return ok;
            ok = true;
            try
            {
                var mem = AIBase.KnownChests().Find(m => m.tile.x == c.X && m.tile.y == c.Y);   // 기지 자원 동기화 #6
                if (materialPlans != null && !materialPlans.Closed &&
                    (!ReferenceEquals(member, AIAgent.InScope) || frame != Time.frameCount || mapRev != AITravel.MapRev ||
                     !ReferenceEquals(area, AIBaseArea.ShareNow) || !ReferenceEquals(bases, AIShare.SharedBases())))
                    materialPlans.Dispose();
                if (mem != null)
                {
                    var plans = materialPlans != null && !materialPlans.Closed && baseKeys.Contains(c.Key) ? materialPlans : null;
                    ok = !AIChestWay.Check(server, player, mem, plans).NoWay;
                }
            }
            catch (Exception e) { materialPlans?.Dispose(); AIPlayerSpikeMod.LogError("planner: chest route check failed (taken as known)", e); }
            routes[c.Key] = ok;
            return ok;
        };
    }
    // a shared place: a board-known (opened) chest inside a shared base (any), or a station inside one (AIShare.InSharedPlace's rule)
    private static bool SharedPlace(string place)
    {
        if (!AIPlanCode.TileOf(place, out int x, out int y) || !AIShare.InSharedBase(x, y)) return false;
        if (!(place ?? "").StartsWith("chest:", StringComparison.Ordinal)) return true;
        foreach (var c in AIShare.Board.Chests.Values) if (c.Opened && c.X == x && c.Y == y) return true;
        return false;
    }

    // R3 3 · N3: what of item in my bag is owed to others (0 on any error)
    private static int OwedOf(string item) { try { return AIShare.OwedCount(item); } catch { return 0; } }

    // B② (G7): a smelt the plan walk counts with no station named (P2's put / take pairs too) goes to the station the team's
    // ranking puts first (not blocked, not busy, fewest plans waiting, soonest out, nearest) when I know it; alone (no other AI
    // member), or the nearest known one ranks first: the nearest as before. Its share / time left / chests are that station's.
    private static readonly HashSet<string> _rankLogged = new HashSet<string>(StringComparer.Ordinal);
    private static PlanSmeltCost SmeltRanked(World server, Entity player, ObjectID oid, string output, PlanSmeltCost c, ref int near, ref int share, ref float left)
    {
        try
        {
            if (!AIPlanShare.TeamOn(AIShare.Registry, AIAgent.Cur.Name)) return c;
            // 검수 G3: the nearest known one already holds or makes the result (out + still to come) — its take is counted there
            if (share > 0) return c;
            // impl-5-share-review R-a: the nearest known station is outside the shared bases (I work out there) — it stays (no round
            // trip to a base furnace; the ranking below has only base stations)
            if (!AIPlanShare.RankFromNearest(c.Station, AIShare.InSharedBase)) return c;
            // §11 여러 기지: only the stations of the base the nearest known one is in (no idle furnace of another base far away); its
            // tile not known: the base I work in (AIShare.StandingBase)
            float3 me = AIBody.Pos(server, player);
            if (!AIPlanCode.TileOf(c.Station, out int nx, out int ny)) { var sb = AIShare.StandingBase(me.x, me.z); nx = sb.X; ny = sb.Y; }
            var kinds = new HashSet<string>(StringComparer.Ordinal); foreach (var k in AISmelt.StationKindsFor(server, oid)) kinds.Add(k.ToString());
            // 검수 G3: only the shared base's stations, ranked by the distance from me (not the base's centre) — no empty furnace far
            // outside the base
            var cands = new List<BoardStation>();
            foreach (var b in AIShare.Board.Stations.Values) if (b.Process && (kinds.Count == 0 || kinds.Contains(b.Kind)) && AIShare.SameBase(b.X, b.Y, nx, ny)) cands.Add(b);
            var ranked = AIShareBoard.RankForSmelt(output, c.Input, cands, key => AIShare.Board.WaitingFor(key).Count, me.x, me.z);
            var mine = AIShare.MyKeys();
            string pick = AIPlanShare.PickSmeltStation(ranked.ConvertAll(b => b.Key), c.Station, mine.Contains);
            if (pick == null) return c;
            var c2 = AISmelt.PlanSmelt(server, player, oid, pick, out int n2, out int s2, out float l2);
            if (c2 == null) return c;
            string lk = AIAgent.Cur.Name + "|" + output + "|" + c.Station + "|" + pick;
            if (_rankLogged.Add(lk)) { if (_rankLogged.Count > 256) _rankLogged.Clear(); AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: smelt {output} at {pick} (the team's ranking; nearest known {c.Station})"); }
            near = n2; share = s2; left = l2;
            return c2;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt ranking failed (the nearest as before)", e); return c; }
    }

    // R8 (§11 N-1): what the running step has done (its received / moved / put / acquired count); 0 when the goal is not this plan's step
    private static long RunningDone(World server, Entity player, PlanStep st)
    {
        try
        {
            var g = AIGoals.Goal;
            if (st == null || g == null || !g.IsReal || !S.Plan.Owns(g.source) || !ReferenceEquals(st, S.Plan.Current)) return 0;
            if (g.kind == GoalKind.Smelt) { AISmelt.StepProgress(out int put, out int got); return g.mode == "take" ? got : put; }
            if (AIInventory.OwnsGoal(g)) return AIInventory.MovedForGoal(g);
            if ((g.kind == GoalKind.Gather || g.kind == GoalKind.Craft) && AIGoals.StepAcquired(server, player, out long acq, out _)) return acq;
            if (g.kind == GoalKind.Place && !AIPlaces.IsShapeWhere(st.Where)) return AIPlaceGoal.PlacedSinceStart(g.item);
            return 0;
        }
        catch { return 0; }
    }

    // the walk of the plan from the running step (its remainder, R8), stamped with the plan as it is (검수 impl-1 A4) and handed
    // to the 공용 side (AIShare.PublishWalk: its claims while the record fits the plan). w: a world already read (after Fill / C5).
    private static void PublishShareWalk(World server, Entity player, PlanWorld w = null)
    {
        if (!S.Plan.Active) return;
        try
        {
            var steps = S.Plan.Steps(); int at = Math.Max(0, S.Plan.Index);
            PlanWalkResult r;
            using (var materialPlans = w == null ? new AITunnel.MaterialPlans() : null)
            {
                var rest = PlanFrom(server, player, at, ref w, materialPlans);
                r = AIPlanMaterials.Walk(rest, w, at);
            }
            r.ShareWalk.Stamp(S.Plan.Source, steps, S.Plan.Index);
            AIShare.PublishWalk(r.ShareWalk); S._shareWalkFailed = false; S._shareWalkErr = null;
            string line = ShareWalkText(r.ShareWalk);
            if (line != S._shareWalkLine) { S._shareWalkLine = line; AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: share walk {S.Plan.Source} from step {at + 1}/{steps.Count}: {line}"); }
        }
        catch (Exception e)
        {
            // G1: a walk that fails is not tried again every frame (the tick waits RepublishSeconds); the same error is logged once
            string k = e.GetType().Name + ":" + e.Message;
            S._shareWalkFailed = true; if (k != S._shareWalkErr) { S._shareWalkErr = k; AIPlayerSpikeMod.LogError("planner: share walk failed (tried again only when the plan changes or after 2 s)", e); }
        }
        finally { S._shareWalkDirty = false; S._shareWalkAt = Time.realtimeSinceStartup; }
    }
    // the plan from step i as every walk counts it (the one place: the plan check P1 · P2, C5, the share walk, K3, the empty take): a
    // code deposit as what it stores beyond the owed (WalkSteps), and the running step as its rest — what it has not moved / put / made
    // yet (AIPlanShare.Remaining: a copy standing for it, PlanStep.Of). w: a world already read, or null to read one for these steps
    private static List<PlanStep> PlanFrom(World server, Entity player, int i, ref PlanWorld w, AITunnel.MaterialPlans materialPlans = null)
    {
        var steps = S.Plan.Steps();
        var rest = WalkSteps(steps.GetRange(i, steps.Count - i));
        if (w == null) w = PlanWorldNow(server, player, rest.FindAll(x => x != null), materialPlans);
        var cur = rest.Count > 0 ? rest[0] : null;
        if (cur != null)
        {
            long done = RunningDone(server, player, steps[i]);
            // G2: a smelt put's progress is in material units (the ore put), its count in results — the results put
            if (cur.Do == "smelt" && cur.Mode == "put" && done > 0) done /= Math.Max(1, w.Smelt(cur.Item, cur.Where)?.Per ?? 1);
            rest[0] = AIPlanShare.Remaining(cur, done, AIGoalCount.Resolve(cur.CountIs, false) == AIGoalCount.Total);
        }
        return rest;
    }
    // K3: the steps a walk counts — a deposit step code put in stores only what is not owed to others already (the walk's bag is
    // less that owed: AIShare.OwedCount); nothing left of it → no step (null keeps the plan's step numbers)
    private static List<PlanStep> WalkSteps(List<PlanStep> steps)
    {
        var l = new List<PlanStep>(steps.Count);
        bool chestSort = AITestSwitches.ChestSortActive;
        foreach (var st in steps)
        {
            if (AIChestSortPlan.OutOfWalk(st, chestSort)) { l.Add(null); continue; }   // 상자분류정리 K3 (재검수 B'10): a chest step passed over is not walked
            if (st == null || S.Plan.KindOf(st) != AIPlanShare.Deposit || st.Do != "store" || st.Count <= 0) { l.Add(st); continue; }
            int rest = st.Count - OwedOf(st.Item);
            l.Add(rest > 0 ? AIPlanShare.Copy(st, rest) : null);
        }
        return l;
    }
    private static string ShareWalkText(ShareWalk sw)
    {
        var parts = new List<string>();
        foreach (var d in sw.Draws) parts.Add($"{d.Step + 1}:{d.Item} {d.N} {d.Source}{(d.PlanAdded ? "(plan)" : "")}");
        var bag = new List<string>(); foreach (var kv in sw.LaterBagUse) bag.Add($"{kv.Key} {kv.Value}");
        return $"draws [{string.Join(", ", parts)}] bag use [{string.Join(", ", bag)}]{(sw.UnknownNeed.Count > 0 ? " unknown [" + string.Join(", ", sw.UnknownNeed) + "]" : "")}";
    }

    // each planner tick: the walk again when the plan changed (source, step, steps, an insert / a start — dirty), or the running
    // step's progress changed (at most every AIShareRules.RepublishSeconds; only a step that draws shared stock itself — a gather's
    // progress moves the bag and its remainder by the same, the walk's draws do not change)
    private static void ShareWalkTick(World server, Entity player, float now)
    {
        if (S.Plan.IsHeld) return;   // a held plan keeps its walk record (its claims stay; the walk is redone when the plan runs again)
        if (!S.Plan.Active)
        {
            if (S._shareWalkSig.Length > 0 || S._shareWalkIndex >= 0)
            {
                S._shareWalkSig = "";
                S._shareWalkSource = "";
                S._shareWalkIndex = -1;
                S._shareWalkCount = -1;
            }
            return;
        }
        // G5: alone (no other AI member in the registry) the walk is redone only when the plan changes, not on progress; a member
        // coming in walks once at once
        bool team = false; try { team = AIPlanShare.TeamOn(AIShare.Registry, AIAgent.Cur.Name); } catch { }
        if (team && !S._shareTeam) S._shareWalkDirty = true;
        S._shareTeam = team;
        string src = S.Plan.Source ?? "";
        int idx = S.Plan.Index, cnt = S.Plan.Count;
        bool sameSig = S._shareWalkIndex == idx && S._shareWalkCount == cnt && string.Equals(S._shareWalkSource, src, StringComparison.Ordinal);
        bool due = S._shareWalkDirty || !sameSig;
        if (due && now - S._shareWalkAt < AIShareRules.RepublishSeconds && S._shareWalkFailed && sameSig) due = false;   // retry cooldown after a failed publish
        long prog = S._shareWalkProg;
        if (!due && team && AIPlanShare.DrawsShared(S.Plan.Current) && now - S._shareWalkAt >= AIShareRules.RepublishSeconds) { prog = RunningDone(server, player, S.Plan.Current); due = prog != S._shareWalkProg; if (!due) S._shareWalkAt = now; }
        if (!due) return;
        if (!sameSig || S._shareWalkDirty) prog = RunningDone(server, player, S.Plan.Current);
        S._shareWalkSource = src; S._shareWalkIndex = idx; S._shareWalkCount = cnt;
        S._shareWalkSig = $"{src}|{idx}|{cnt}"; S._shareWalkProg = prog; S._shareWalkAt = now;
        using (AIFrameProf.S("share.walk")) PublishShareWalk(server, player);
    }

    // ---- R5 (share-design-craft-review R5, design.md 2-5; only with share.empty on): a smelt take that ended empty-handed
    // (AISmelt.TakeEmptyNow: nothing here for me, nothing received) — what lacks is the later step that uses its result, not the
    // take. Once per take step (its own once, not the consumer's C5): the plan is walked from the step after the take; enough
    // (bag, the chests beside the station, the budget) → the take is passed over empty (not done); short → P2 fills before the
    // step that uses it and the take is passed over; nothing fills it → false with the empty words (the caller ends it blocked: the plan is held).
    // emptyText: the empty words when the step is an empty take (also when false), else null.
    internal static bool EmptyTakeRecheck(World server, Entity player, float now, out string emptyText)
    {
        emptyText = null;
        if (!AITestSwitches.ShareEmpty || !S.Plan.Active || !S.Plan.Owns(AIBrain.Goal.source)) return false;
        string text;
        try { if (!AISmelt.TakeEmptyNow(out text)) return false; } catch (Exception e) { AIPlayerSpikeMod.LogError("planner: empty take read failed", e); return false; }
        emptyText = text ?? "";
        var st = S.Plan.Current;
        if (st == null || st.Do != "smelt" || st.Mode != "take" || !S._emptyUsed.Add(st)) return false;
        try
        {
            var plan = S.Plan.Steps(); int i = plan.IndexOf(st); if (i < 0) return false;
            PlanWorld w = null; var rest = PlanFrom(server, player, i + 1, ref w);
            // K1: the station this take found empty for me holds nothing for the later steps either (its output / coming are another's)
            foreach (var where in new[] { st.Where, AIBrain.Goal.where })
                if (!string.IsNullOrEmpty(where)) w.StationShare[where + "|" + st.Item] = 0;
            var walk = AIPlanMaterials.Walk(rest, w, i + 1);
            var d = AIPlanShare.EmptyTake(st.Item, walk);
            if (d == AIPlanShare.EmptyNext.NoUse) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: empty take '{st.Text}': no later step uses {st.Item} — blocked as it is"); return false; }
            string how;
            bool hasInserted = false;
            List<StepRefFact> insSteps = null; List<PlanInsertWhy> insWhys = null;
            if (d == AIPlanShare.EmptyNext.Enough) how = $"뒤 단계 재료는 가방·{AIStockScope.NearCraftLabel}로 충분해 넘어감";
            else
            {
                // K1: once per consumer step too (a take R5 put in that is empty again does not put in another and another)
                var consumer = AIPlanShare.FirstShortStep(st.Item, walk, rest);
                if (consumer != null && !S._emptyConsumer.Add(consumer)) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: empty take '{st.Text}': '{consumer.Text}' was filled once already — blocked"); return false; }
                var f = AIPlanMaterials.Fill(rest, w, 0, i + 1, st.Item);   // G7: only the rows of this result
                if (f.NoRoute.Count > 0) emptyText += " · 길을 모르는 상자: " + PlanNoWayChest.Join(f.NoRoute);
                if (!AIPlanShare.EmptyFilled(st.Item, f)) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: empty take '{st.Text}': the later steps stay short of {st.Item} — {AIPlanMaterials.LogLine(f)}"); return false; }
                foreach (var ins in f.Inserts) S.Plan.InsertFill(f, ins.before, ins.steps, AIPlanShare.Prep);
                S._lastShortRaw.Clear(); foreach (var r in f.ShortRaw) S._lastShortRaw.Add(r);
                AIPlanMaterials.ExtractInserted(f.Inserts, out insSteps, out insWhys);
                hasInserted = true;
                how = AIPlanMaterials.FormatInserted(insSteps, insWhys) + "(그 결과물을 쓰는 단계 앞)";
            }
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: empty take '{st.Text}' passed over (not done): {how}");
            // the result (빈손 꺼내기, the empty words its reason) through the one place: the goal ends, the plan goes on (Settle)
            AddEventRecord(EventRecord.CraftSmeltTakeEmpty(StepRefFact.Of(st), hasInserted, insSteps, insWhys, S.Plan.Source), force: true);
            AIGoals.EndGoal(server, player, now, AIGoals.EndIn(StepPath.EmptyPass, emptyText, "빈손 꺼내기 — 완료 아님: " + emptyText), EndOrder.ClearStopReport, "빈손 꺼내기를 넘김");
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: empty take recheck failed", e); return false; }
    }

    // §11 팀 현황 대기 작업: AIShare.IdleWorkNow — this member's idle work in words ("" when none runs); AIShare calls it in the member's scope
    private static string IdleNowText() { try { return S.Idle.Active ? S.Idle.NowText() : ""; } catch { return ""; } }

    // R3 2b: the owed deposit the idle work may do at a base (AIBrain's idle pick; §11 여러 기지: the one it is in); empty when none or
    // not at a base
    internal static List<PlanStep> IdleDeposits(World server, Entity player)
    {
        try { return AtAnyBase(server, player) ? AIShare.DepositSteps(true, true) ?? new List<PlanStep>() : new List<PlanStep>(); }   // 상자분류정리 D-S1 (review-ds1 C3): the carried items too
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: idle deposit list failed", e); return new List<PlanStep>(); }
    }
}
