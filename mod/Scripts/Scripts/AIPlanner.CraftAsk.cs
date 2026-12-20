// AIPlanner — K1 '제련 기다리는 동안 뒤 단계 먼저 하기' wired into the game (제작 Celeris 설계 design.md 3장; 구현 C). Only with
// AITestSwitches.CraftScript (TickSmeltWait runs only then). It replaces the take step's upper LLM call (TakeText, 5-7 2): standing
// at a take with processing left, every 2 s the facts are gathered (K1Collect), the code screens them (Core/AICraftAsk.cs K1Rule).
// 손 규칙 (사용자 결정 2026-11-13): Celeris is not asked any more — a later step whose time is not known gets a round trip guessed from
// the distance to its place (K1Guess: farm → the nearest own plot, gather → the nearest known source); none → wait. Every decision is
// still one record line (AIYesNo.NoteCode, no call) and its outcome a Note of the same key.
// and only a later step whose round trip is not known is asked to Celeris (AIYesNo, the P7b words). Yes → that step goes right
// before the take (Core/AIPlanInterleave.cs) and runs; it ends well → the take (moved, never twice); blocked or running too long →
// put back to its place and the take again (no hold, no report). The upper LLM sees it in its next report: an event
// and the plan's 'now' mark. Every decision is one record line (the asked ones by AIYesNo; the code's NoteCode), the outcome a Note
// of the same key. The words of the take's wait when a plan is received (SmeltWaitNote) stay.
using System;
using System.Collections.Generic;
using System.Globalization;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    // the steps done first: a step is noted once as it ends; the open wait as the take goes on; the round goes up after a step done first
    private static void K1Ended(World server, Entity player, float now)
    {
        var e = S.Plan.TakeEnded();
        if (e == null) return;
        float? left = null; string proc = "모름";
        try
        {
            if (e.Take != null && AISmelt.WaitFacts(server, player, e.TakeStation ?? e.Take.Where, e.TakeOutput ?? e.Take.Item, out _, out float l, out _, out _)) { left = l; proc = l <= 0f ? "끼운 동안" : "돌아와서"; }
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("planner: K1 note facts failed", ex); }
        AIYesNo.Note(AIAgent.Cur, e.AskKey, K1Json.Outcome(e.Step?.Text, e.End, now - e.At, e.Why, proc, left));
        AIPlayerSpikeMod.Log($"CRAFT-ASK q=K1 note key={KeyText(e.AskKey)} step='{e.Step?.Text}' end={e.End} took={now - e.At:F1}s processing={(left.HasValue ? $"{left.Value:F0}s left" : "?")}{(e.Why == "" ? "" : $" why='{Trim(e.Why, 80)}'")}");
        if (e.End == "done" || e.End == "blocked" || e.End == "budget") S.K1.AdvanceRound();
        else AISmelt.DropK1Held();   // 검수 B1: set / stop / clear — the held take progress is not given back to another plan
    }
    private static string KeyText(string k) => (k ?? "").Replace(' ', '_');

    // K1 실기 결함 8: the plan's take step ended done (OnGoalEnded) — an open K1 wait at it ends '가공 끝' now, before the plan moves on
    private static void K1TakeDone(float now)
    {
        var cur = S.Plan.Current;
        string k = K1Flow.TakeDone(S.K1, cur != null && cur.Do == "smelt" && cur.Mode == "take", now, out float waited);
        // 제련 겹침 안전망 A (N5): a take ended as deferred closes its open wait once, as '미룸' (its decision is K1Defer's NoteCode)
        if (k != null) AIYesNo.Note(AIAgent.Cur, k, K1Json.WaitOutcome(waited, S.SmeltOv.DeferEnd != null ? DeferWaitEnd : K1Rule.WaitEnd(true)));
    }

    private static void K1CloseWaitOnPlanSet(float now)
    {
        string k = S.K1.CloseWait(now, out float waited);
        if (k != null) AIYesNo.Note(AIAgent.Cur, k, K1Json.WaitOutcome(waited, "계획 바뀜"));
    }

    // the step done first could not go on (blocked, cannot start, its goal lost, too long): back to its place, the take again
    private static bool K1PutBack(
        World server,
        Entity player,
        float now,
        string end,
        K1PutBackKind kind,
        double elapsedSec = 0d,
        double leftAtStartSec = 0d,
        string trigger = "",
        string detail = "",
        bool orphaned = false)
    {
        var it = S.Plan.Interleave; if (it == null) return false;
        int newCount = -1;
        try
        {
            var x0 = it.Step;
            if (S.Plan.IsFirst(S.Plan.Current) && AIBrain.Goal.IsReal && S.Plan.Owns(AIBrain.Goal.source) && x0.Count > 0 && AIGoalCount.Resolve(x0.CountIs, false) == AIGoalCount.More
                && AIGoals.StepProgress(server, player, out _, out long got, out _, out _) && got > 0)
                newCount = K1Rule.MoreLeft(x0.Count, got);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K1 more progress failed", e); }
        var draft = new CraftK1PutBackPayload(StepRefFact.Of(it.Step), kind, elapsedSec, leftAtStartSec, trigger, detail, orphaned);
        string fullWhy = draft.FormatFullWhy();
        var x = S.Plan.MoveBack(end, fullWhy, newCount);
        if (x == null) return false;
        var payload = x.Text == draft.StepRef.Text ? draft : new CraftK1PutBackPayload(StepRefFact.Of(x), kind, elapsedSec, leftAtStartSec, trigger, detail, orphaned);
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K1 step '{x.Text}' put back to its place ({end}: {Trim(fullWhy, 120)}){(it.CountWas > 0 ? $" with {x.Count} of {it.CountWas} left (count_is=more)" : "")}; step {S.Plan.Index + 1}/{S.Plan.Count} '{S.Plan.Current?.Text}' again");
        AddEventRecord(EventRecord.CraftK1PutBack(payload, S.Plan.Source), force: true);
        if (AIBrain.Goal.IsReal)
        {
            AIGoals.ClearGoal(new GoalEnd("먼저 하던 뒤 단계를 원래 차례로 되돌림", "cancelled") { By = EndBy.Code });
            AIBrain.CancelPendingChoices("K1 put back");
            AIBody.Stop(server, player, now, "먼저 하던 뒤 단계를 되돌림", true);
        }
        S._shareWalkDirty = true;
        StartMovedStep(server, player, now);   // the take (or a code step before it), checked like a step that starts
        return true;
    }

    // the moved step starts: StartNextStep without Advance (its ShareBeforeStep — the 공용 side's deposit / T2 before a step that
    // leaves the base — is only called, as for any step); a step done first that cannot start goes back at once
    private static void StartMovedStep(World server, Entity player, float now)
    {
        var st = S.Plan.Current; if (st == null) return;
        var (outcome, bad) = PreparePlannedStep(server, player, now, ref st);
        if (outcome == StepStart.Handled) return;
        if (outcome == StepStart.Rejected)
        {
            if (S.Plan.IsFirst(st) && K1PutBack(server, player, now, "blocked", K1PutBackKind.CannotStart, detail: bad)) return;
            StepCannotStart(server, player, now, st, bad, false);
            return;
        }
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}' starts{(S.Plan.IsFirst(st) ? " (done first while the smelting runs)" : "")}");
        SetGoalFrom(server, player, st, st.GoalCount, S.Plan.Source);
        ApplyStepExtras(st);
        if (S.Plan.IsFirst(st)) S.Plan.Interleave.Budget(true, now);   // 검수 G5: X's own clock starts now
    }

    // the step done first is still running max(left at start, 30) + 60 s on: back (a fight changes nothing: the clock runs)
    private static void K1Budget(World server, Entity player, float now)
    {
        var it = S.Plan.Interleave;
        if (it == null || !it.Budget(S.Plan.IsFirst(S.Plan.Current), now)) return;   // 검수 G5: from X's own start
        K1PutBack(server, player, now, "budget", K1PutBackKind.BudgetExceeded, elapsedSec: now - it.StartedAt, leftAtStartSec: it.LeftAtStart);
    }

    // ---- the facts of the take the member waits at
    private static K1Facts K1Collect(World server, Entity player, PlanStep take, string takeKey, string station, string output, float left, float now0, out Dictionary<string, int> bag)
    {
        var o = AIObservation.Take(server, player, false);
        float3 me = AIBody.Pos(server, player);
        var inv = AIBody.InventoryCounts(server, player);
        bag = new Dictionary<string, int>(StringComparer.Ordinal);
        var bagList = new List<KeyValuePair<string, int>>();
        foreach (var kv in inv) { if (kv.Key == ObjectID.None) continue; string n = kv.Key.ToString(); if (bag.ContainsKey(n)) bag[n] += kv.Value; else { bag[n] = kv.Value; } }
        foreach (var kv in bag) bagList.Add(new KeyValuePair<string, int>(kv.Key, kv.Value));
        float now = Time.realtimeSinceStartup;
        int downs = 0;
        try { foreach (var t in AIVitals.TrackedGraves()) if (t.loss != null && now - t.loss.At < 300f) downs++; } catch { }
        var f = K1Rule.Base(take, station, output, left, S.K1.Round);   // 검수 B2: the station the take works
        f.Name = AIAgent.Cur.Name; f.Hp = o.health; f.HpMax = o.maxHealth; f.Hunger = o.hunger; f.HungerAgeS = 0; f.Downs5m = downs; f.Enemies = o.enemies.Count; f.EnemiesAgeS = null;
        // 제련 겹침 K-1 (design 4-4): what the other members put into this station for this result in the last 5 minutes (was the constant 0)
        f.X = me.x; f.Y = me.z; f.BagOutput = bag.TryGetValue(output, out int bo) ? bo : 0; f.OthersPut = AISmelt.OthersPutRecent(f.Station, f.Output, AISmelt.OthersPutWindowSec);
        f.StepNow = $"{S.Plan.Index + 1}/{S.Plan.Count}"; f.HostOrder = S.Orders.Carried(S.Plan.Source).Count > 0; f.Bag = bagList; f.BagAgeS = 0;
        if (AISmelt.WaitFacts(server, player, f.Station, output, out float perSec, out _, out int coming, out _)) { f.Coming = coming; if (perSec > 0f) f.PerItemS = Math.Round(perSec); }
        // 검수 G3: the rows (recipes, stations, ores, teammates) only when the take, round, plan, bag or tile changed, or CacheSeconds passed
        var tile = AIBody.TileOf(me);
        if (S._k1Cache.Use(K1Cache.Signature(takeKey, S.K1.Round, S.Plan.Steps(), S.Plan.Index, bag, tile.x, tile.y, S.Plan.Source, S._k1Ways.Version), now0)) { f.Later = S._k1Cache.Later; return f; }
        var mates = AITeammates.Visible(server, player, o.enemies);
        var sb0 = AIShare.SharedBase();
        var w = new K1LaterWorld
        {
            Bag = bag, Output = output, Station = f.Station, MeX = me.x, MeY = me.z,
            Recipe = (item, n) => K1Recipe(server, player, item, n),
            Mines = id => Enum.TryParse(id, out ObjectID o) && AIMiningData.IsMiningItem(o),
            Base = sb0.host ? ((int, int)?)(sb0.x, sb0.y) : null,
            // 손 규칙: a gather's nearest known source — the ore walls seen or remembered (AIMemory keeps both); other items: none yet
            // (→ wait). The straight distance stays for the words; the guess goes by Way below.
            NearestSource = item => K1NearestSource(me, item),
            // K1 채집 어림 (2026-11-13): the gather side's way cost to the nearest remembered ore (K1Ways, read one plan per tick in
            // K1WayTick), or an ore in view's straight tiles when nearer; reading → wait this tick; no way → wait. Ores only (the read
            // reads ore walls): other items are not read (the straight guess as before — none known: wait)
            Way = item =>
            {
                if (!K1Rule.IsOre(item) || !Enum.TryParse(item, out ObjectID id)) return null;
                double seen = double.MaxValue;
                foreach (var (p, ore) in AIMemory.AllOres()) if (ore.ore == id && AIVision.CanSee(me, p)) seen = Math.Min(seen, math.distance(me.xz, (float2)p));
                var last = S._k1Ways.Last(item, K1Ways.CellOf(me.x, me.z), now); bool found = last != null && last.Found;   // 검수 G2: read here and lately, else reading
                if (seen < double.MaxValue && (!found || seen <= last.Cost)) return new K1Way { State = K1Way.Seen, Cost = seen, Label = $"보이는 {item} 광맥" };
                if (found) return new K1Way { State = K1Way.Found, Cost = last.Cost, Label = $"기억한 {item} 광맥 ({last.TileX},{last.TileY}) 길 {last.Walk}칸·벽 {last.Walls}" };
                if (last != null) return new K1Way { State = K1Way.None, Label = last.Why };
                return new K1Way { State = K1Way.Reading };
            },
            // 손 규칙: a farm step's place — the nearest plot of the field
            FarmAt = st =>
            {
                int2? bestT = null; float bd = float.MaxValue;
                foreach (var t in AIFarm.FieldTiles(me)) { float d = math.distance(me.xz, (float2)t); if (d < bd) { bd = d; bestT = t; } }
                return bestT.HasValue ? ((int, int)?)(bestT.Value.x, bestT.Value.y) : null;
            },
            Recipient = who =>
            {
                var p = mates.Find(m => who == "host" ? !m.isAi : string.Equals(m.name, who, StringComparison.OrdinalIgnoreCase));
                return p == null ? ((bool?)false, (double?)null) : ((bool?)true, (double?)Math.Round(p.dist));
            },
            SmeltInput = item =>
            {
                if (!Enum.TryParse(item, out ObjectID id)) return null;
                try { var c = AISmelt.PlanSmelt(server, player, id, null, out _, out _, out _); return c?.Input; } catch { return null; }
            },
            Total = st => AIGoalCount.Resolve(st.CountIs, false) == AIGoalCount.Total,
        };
        f.Later = K1Later.Rows(S.Plan.Rest(), w);
        S._k1Cache.Later = f.Later;
        return f;
    }

    // K1 채집 어림 (2026-11-13): the later steps' ore gathers get the gather side's remembered-way read, ONE plan per K1 tick (2 s) —
    // AIBrain.BeginRememberedWay / StepRememberedWay in this member's planner tick (AIAgent.Cur), as the read's contract asks
    private static void K1WayTick(World server, Entity player, float now)
    {
        var items = new List<string>();
        foreach (var s in S.Plan.Rest()) if (s != null && s.Do == "gather" && K1Rule.IsOre(s.Item) && !items.Contains(s.Item)) items.Add(s.Item);
        if (items.Count == 0) return;
        float3 me = AIBody.Pos(server, player);
        S._k1Ways.Tick(items, now, it => Enum.TryParse(it, out ObjectID id) ? AIBrain.BeginRememberedWay(server, player, id) : null, j => AIBrain.StepRememberedWay(server, player, j), K1Ways.CellOf(me.x, me.z));   // 검수 G2: another cell reads again
    }

    // 손 규칙: a gather item's nearest known source — the ore walls seen or remembered (AIMemory keeps both); other items: none yet.
    // K1's later gather and the 공용 side's trip guess (ShareLeave) alike
    private static (double dist, string label)? K1NearestSource(float3 me, string item)
    {
        if (!Enum.TryParse(item, out ObjectID id)) return null;
        double best = double.MaxValue;
        foreach (var (p, ore) in AIMemory.AllOres()) if (ore.ore == id) best = Math.Min(best, math.distance(me.xz, (float2)p));
        return best == double.MaxValue ? ((double, string)?)null : (best, $"기억한 {item} 광맥(보고 0초 전 기준)");
    }

    // a craft step's recipe as the words say it: by hand, the station in view that makes it, the remembered one, or its kind only
    private static K1Recipe K1Recipe(World server, Entity player, string item, int n)
    {
        try
        {
            if (!Enum.TryParse(item ?? "", out ObjectID id) || id == ObjectID.None) return null;
            var m = AICraft.Materials(server, player, id, n);
            if (m.Count == 0) return null;
            var r = new K1Recipe();
            foreach (var x in m) r.Mats.Add((x.id.ToString(), x.need));
            if (AICraft.HandRecipes(server, player).Contains(id)) { r.Station = "손"; return r; }
            var v = AICraft.StationsInView(server, player).Find(s => s.recipes.Contains(id) && AICraft.PrefabManual(server, s.id));
            if (v != null) { var t = AIBody.TileOf(v.pos); r.Station = v.id.ToString(); r.X = t.x; r.Y = t.y; return r; }
            var mem = AICraft.RememberedStationFor(server, player, id);
            if (mem.HasValue) { r.Station = mem.Value.id.ToString(); r.X = mem.Value.tile.x; r.Y = mem.Value.tile.y; return r; }
            var bag = AICraft.BagStationFor(server, player, id);
            r.Station = bag != ObjectID.None ? bag.ToString() : "제작대";
            return r;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K1 recipe failed", e); return null; }
    }

    // the take step's wait (every 2 s, craftscript on): ended steps noted, the budget, then — standing at a take with processing left —
    // the screen and Celeris; yes → the later step goes first
    private static void TickSmeltWait(World server, Entity player, float now)
    {
        if (now < S._smeltWaitAt) return;
        S._smeltWaitAt = now + K1Params.TickSeconds;
        using (AIFrameProf.S("planner.k1"))   // 검수 G3: its own PERF section
        try
        {
            K1Ended(server, player, now);
            K1Budget(server, player, now);
            var st = S.K1;
            var take = S.Plan.Current;
            bool atTake = S.Plan.Active && S.Plan.Paused == null && !S._planNext && !S._startCurrent && take != null && take.Do == "smelt" && take.Mode == "take"
                && AIBrain.Goal.IsReal && S.Plan.Owns(AIBrain.Goal.source);
            string takeKey = null, station = null; float left = 0f; string output = null;
            if (atTake && !AISmelt.TakeWaitNow(server, player, out takeKey, out left, out output, out station, S.Plan.Source)) atTake = false;
            if (!atTake)
            {
                string k = st.CloseWait(now, out float waited);
                // 검수 R3: '가공 끝' only when the take is still the step running (else the plan moved on, waits after a step or is held)
                bool stillTake = S.Plan.Active && S.Plan.Paused == null && !S._planNext && take != null && take.Do == "smelt" && take.Mode == "take" && AIBrain.Goal.IsReal && S.Plan.Owns(AIBrain.Goal.source);
                if (k != null) AIYesNo.Note(AIAgent.Cur, k, K1Json.WaitOutcome(waited, K1Rule.WaitEnd(stillTake)));
                return;
            }
            // later: a fight, or a report on the way (its answer would be stale after the goal changes, 3-7)
            if (AIBrain.InCombatNow || _req != null) return;
            K1WayTick(server, player, now);   // K1 채집 어림: one plan of the gather way read (before the facts, which use the last result)
            if (st.TakeKey != takeKey)
            {
                // another take (another put batch): its rounds and questions start again; an open wait of the one before ends
                string k0 = st.CloseWait(now, out float w0);
                if (k0 != null) AIYesNo.Note(AIAgent.Cur, k0, K1Json.WaitOutcome(w0, "다른 꺼내기"));
                st.Reset(takeKey);
            }
            var f = K1Collect(server, player, take, takeKey, station, output, left, now, out _);
            PlanWorld walkWorld = null; List<PlanStep> fromTake = null; string orderWhy = null;
            // 검수 G1 · G2: the candidate whatever the screen says (no code step, none put back or refused here), the order check always
            var cand = K1Flow.Candidate(f, S.Plan, take, st, x =>
            {
                bool ok = S._k1Cache.Order(x, y =>
                {
                    if (fromTake == null) { var all = S.Plan.Steps(); int i = all.IndexOf(take); fromTake = WalkSteps(all.GetRange(i, all.Count - i)); walkWorld = PlanWorldNow(server, player, fromTake.FindAll(s => s != null)); }
                    bool o = K1Order.Ok(fromTake, y, walkWorld, out string w0);
                    return (o, w0);
                }, out string why);   // 검수 G3: the walks once per candidate while the cache holds
                if (!ok && orderWhy == null) orderWhy = $"'{x.Text}' {why}";
                return ok;
            });
            K1Rule.Target(f, cand);
            var sc = K1Rule.Screen(f, cand);
            if (orderWhy != null && sc.Verdict == K1Verdict.Wait && cand == null) sc.Why += $" (순서 검사로 뺌: {orderWhy})";
            string key = K1Rule.Key(takeKey, st.Round, cand, f.TargetNo);
            if (K1Flow.ShouldCloseWait(st, key, sc, S.Plan.Interleaves(take)))
            {
                string kw = st.CloseWait(now, out float waited);
                if (kw != null) AIYesNo.Note(AIAgent.Cur, kw, K1Json.WaitOutcome(waited, "판단 바뀜"));
                f.Trigger = K1Text.Trigger(st.Round > 0, f.Left);
                key = K1Rule.Key(takeKey, st.Round, cand, f.TargetNo);
            }
            string src = $"\"멤버\":{AIYesNoBody.Q(AIAgent.Cur.Id)},\"t\":{now.ToString("F1", CultureInfo.InvariantCulture)},\"계획source\":{AIYesNoBody.Q(S.Plan.Source)},\"목표rev\":{AIGoals.GoalRevision},\"꺼내기key\":{AIYesNoBody.Q(takeKey)},\"차례\":{st.Round}";
            var act = K1Flow.Next(st, takeKey, sc, key, S.Plan.Interleaves(take), now,
                (yes, why) =>
                {
                    var noted = new K1Screen { Verdict = yes ? K1Verdict.Do : K1Verdict.Wait, Why = why, Cand = cand };
                    AIYesNo.NoteCode(AIAgent.Cur, key, K1Params.QuestionId, K1Json.Facts(f, noted, src), yes);
                    AIPlayerSpikeMod.Log($"CRAFT-ASK q=K1 key={KeyText(key)} cand='{cand?.Step}' screen={noted.Screen} why='{why}' left={f.Left}s");
                },
                (k, waited) => AIYesNo.Note(AIAgent.Cur, k, K1Json.WaitOutcome(waited, "판단 바뀜")),
                out string flowWhy);
            // 제련 겹침 안전망 A (design 4-3; smeltdefer.on): nothing to put before and the code waits — a take whose result no later step
            // uses, 60 s or more left, is deferred (ends '끝남(미룸)') instead of stood beside
            if (act == K1Act.Wait && cand == null && sc.Verdict == K1Verdict.Wait && K1Defer(server, player, now, take, takeKey, station, output, f)) return;
            if (act != K1Act.Do || cand?.Ref == null) return;
            K1Apply(server, player, now, take, takeKey, station, output, key, cand, f.Left, flowWhy);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K1 at the take failed", e); }
    }

    private static void K1Apply(World server, Entity player, float now, PlanStep take, string takeKey, string station, string output, string key, K1Row cand, int left, string how)
    {
        var x = cand.Ref;
        if (!S.Plan.MoveToCurrent(x, takeKey, key, now, left, station, output))
        {
            S.K1.Refused.Add(x);   // 검수 G2: not tried again at this take (the next candidate is looked at)
            AIYesNo.Note(AIAgent.Cur, key, K1Json.Outcome(x.Text, "stale", 0f, "계획에서 옮기지 못함", "모름", left));
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K1 step '{x.Text}' could not be moved before the take (stale)");
            return;
        }
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K1 step '{x.Text}' moved before the take '{take.Text}' (wait ~{left}s, {how}); step {S.Plan.Index + 1}/{S.Plan.Count}, the take is next");
        AddEventRecord(EventRecord.CraftK1MovedAhead(left, StepRefFact.Of(x), S.Plan.Source), force: true);
        AISmelt.HoldForK1();   // 검수 B1: the take's progress (took, owed) comes back when the take is set again
        AIGoals.ClearGoal(new GoalEnd("제련 기다리는 동안 뒤 단계 먼저", "cancelled") { By = EndBy.Code });
        AIBrain.CancelPendingChoices("K1 step first");
        AIBody.Stop(server, player, now, "제련 기다리는 동안 뒤 단계 먼저", true);
        StartMovedStep(server, player, now);
    }

    // AISmelt (3-7): the station of the take a step is done first for (no smelt_ready while it runs) and the steps done first before
    // the running take (the 'unused result' check counts them with the steps after the take)
    internal static string FirstTakeStation() => S.Plan.FirstTakeStation;   // 검수 B2: the station found, not the step's where
    internal static List<PlanStep> PlanRestWithEarly()
    {
        var r = PlanRest();
        if (S.Plan.Owns(AIGoals.Goal?.source)) r.AddRange(S.Plan.EarlyDone(S.Plan.Current));
        return r;
    }
}
