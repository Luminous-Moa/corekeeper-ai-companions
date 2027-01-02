// AIPlanner — 제련 겹침 (2026-11-15 제련겹침계획 design.md, session 코어키퍼-AI-캐릭터). Only with AITestSwitches.CraftScript and each part's
// switch (3-6: off by default; off = nothing of it runs). The rules are Unity-free in Core/AISmeltDefer.cs and Core/AISmeltOverlap.cs.
//  - the smelt batches (2-5 묶음 키): this member's batches, every 2 s (TickSmeltBatches)
//  - 안전망 A (4-3, smeltdefer.on): at a take K1 found nothing to put before, a take whose result no later step uses is deferred
//    (K1Defer, from TickSmeltWait) — the take ends '끝남(미룸)' through OnGoalEnded's done branch as it is; the event, the report's
//    smelt_deferred line (SmeltDeferredText) and smelt_ready's later time and words (S2, SmeltReadyText) tell the upper LLM, which
//    may set the take again (동료 원칙: not stopped by code)
//  - 겹침 셈 (2-1 · 2-3, smeltoverlap.on): every member puts its plan's smelt steps on a small board (SmeltBoard, Core/AISmeltPlanBoard.cs)
//    — at a plan, at a step change and every 10 s; a take's wait is counted on the line of what is in the station and every plan's
//    puts when this member gets a plan (OverlapOwnPlan) and when another member's row changed (TickOverlap)
//  - 겹침 호출 (3-1, smeltoverlap.on without .dry): a wait of 90 s or more (within the limits, 2-5) is queued as smelt_overlap — its words
//    in OverlapAlert, the trigger waiting (M5: never sent inside Apply); the tick counts it again as it goes (OverlapSendNow: under →
//    not sent, its words dropped; changed → its words replaced; that station's put running → later, 30 s at most). An answer whose
//    report carried the words is an overlap answer (InFlight, M4): G2 takes the puts this plan did off its steps before Set
using System;
using System.Collections.Generic;
using System.Globalization;
using Unity.Entities;
using UnityEngine;

public static partial class AIPlanner
{
    public const string DeferWaitEnd = "미룸";   // the K1 wait's end word when its take was deferred (N5)
    private static double UnixNowF => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    private static SmeltOverlapState Ov => S.SmeltOv;
    private static bool SmeltDeferOn => AITestSwitches.SmeltDefer;     // 안전망 A, S2, smelt_deferred
    private static bool OverlapOn => AITestSwitches.SmeltOverlap;     // the board and the wait count
    private static bool SmeltBatchesOn => SmeltDeferOn || OverlapOn;                                  // the smelt batches (both use the key)
    // the plans' smelt steps, one row per member (each puts its own in its own tick; all on the one main thread)
    internal static readonly SmeltPlanBoard SmeltBoard = new SmeltPlanBoard();

    // ---- the smelt batches (2-5): closed when my put record there ends, or after 300 s out of my plan (not a deferred one, not one with
    // my put record); a new confirmed put after a deferred batch opens the next one (N2)
    private static void TickSmeltBatches(World server, Entity player, float now)
    {
        if (!SmeltBatchesOn || now < Ov.BatchAt) return;
        Ov.BatchAt = now + 2f;
        try
        {
            var said = Ov.Batches.Tick(UnixNowF, (st, o) => { var l = AISmelt.LoadAt(st); return l != null && l.Output == o && l.Expected > 0 ? (true, l.PutUnix) : (false, 0L); }, PlanNamesSmelt,
                (st, o) => AIShare.Board.Stations.TryGetValue(st, out var bs) && DeferRule.BoardEmpty(bs, o, null));
            foreach (var x in said) AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: smelt batch {x}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt batches failed", e); }
    }
    // my plan (running or held) names a smelt step of output at station (or one naming neither)
    private static bool PlanNamesSmelt(string station, string output) => PlanSmeltStep(station, output, null, 0, null);
    // a smelt take of output at station (or naming neither) is still ahead in my plan (running or held), but the step 'but' (the
    // deferred take the plan holds until it moves on)
    internal static bool PlanTakesSmelt(string station, string output, PlanStep but = null) => PlanSmeltStep(station, output, "take", S.Plan.KeepsIndex, but);
    private static bool PlanSmeltStep(string station, string output, string mode, int from, PlanStep but)
    {
        if (!S.Plan.Keeps) return false;
        var steps = S.Plan.KeepsSteps();
        for (int i = Math.Max(0, from); i < steps.Count; i++)
        {
            var s = steps[i];
            if (s == null || ReferenceEquals(s, but) || s.Do != "smelt" || mode != null && s.Mode != mode) continue;
            string item = AILifeGoalForm.Text(s.Item), where = AILifeGoalForm.Text(s.Where);
            if ((item == null || item == output) && (where == null || where == station)) return true;
        }
        return false;
    }

    // ---- one station's line now (2-1 (나)): every member's put record of output there (who, when, results not taken yet) and the
    // station's content as last seen (mine; out of my memory: the board's) as a lower bound of the line's end
    private static List<SmeltPut> SmeltLineNow(World server, Entity player, string station, string output, double nowU, out float per)
    {
        var line = new List<SmeltPut>(); per = 0f;
        foreach (var l in AISmelt.LoadsAt(station))
        {
            if (l.output != output) continue;
            if (per <= 0f && l.sec > 0f) per = l.sec;
            int n = Math.Max(0, l.expected - l.taken);
            if (n > 0 && !AIShare.SmeltOrderOn) line.Add(new SmeltPut { Who = l.who, At = l.putUnix, N = n, Done = true });
        }
        // 공용 용광로 순서 #14: on — the book's lines (each put in its order, its Left); another's line its plan holds is Owned (WaitModel's queue end
        // leaves it out: the results are split by the order, not shared out to the line's end)
        if (AIShare.SmeltOrderOn)
            foreach (var e in AIShare.Order.Lines(station, output))
                if (e.Left > 0) line.Add(new SmeltPut { Who = e.Member, At = e.PutMs / 1000.0, N = e.Left, Done = true, Owned = e.Member != AIAgent.Cur.Name && AIShare.OrderStateOf(e) != SmeltLineState.Public });
        if (AISmelt.WaitFacts(server, player, station, output, out float sec, out float left, out _, out _))
        {
            if (sec > 0f) per = sec;
            if (left > 0f) line.Add(new SmeltPut { Who = "", At = nowU, Done = true, FixedEnd = nowU + left });
        }
        else if (AIShare.Board.Stations.TryGetValue(station, out var bs) && bs != null && bs.StateKnown && bs.Left > 0f)
            line.Add(new SmeltPut { Who = "", At = nowU, Done = true, FixedEnd = nowU + bs.Left });   // 재검수 재하1: the board's Left is already 'now' as its member publishes it (RemainingNow, every 2 s) — not cut again
        return line;
    }
    // the wait of a take of output at station by this member from takeAt (count 0: none; received: what that step has already)
    private static SmeltWaitEst WaitAt(World server, Entity player, string station, string output, int count, int received, double takeAt, out List<SmeltPut> line)
    {
        double nowU = UnixNowF;
        var puts = SmeltLineNow(server, player, station, output, nowU, out float per);
        // 2-1 (가): the puts the plans still make — the others' (검수 하6: my own later puts are behind my next take, not before this one)
        if (OverlapOn) puts.AddRange(SmeltBoard.Puts(station, output, out _, out _).FindAll(p => p.Who != AIAgent.Cur.Name));
        line = SmeltOverlap.Queue(puts, per);
        return SmeltOverlap.WaitModel(line, new SmeltTakeAt { Who = AIAgent.Cur.Name, At = takeAt, Count = count, Received = received }, per);
    }

    // ---- 안전망 A (4-3): called by TickSmeltWait when K1's screen waits with no candidate. true: the take was deferred (and ended)
    private static bool K1Defer(World server, Entity player, float now, PlanStep take, string takeKey, string station, string output, K1Facts f)
    {
        if (!SmeltDeferOn || take == null || string.IsNullOrEmpty(station) || string.IsNullOrEmpty(output)) return false;
        double nowU = UnixNowF;
        var b = Ov.Batches.Touch(station, output, nowU);
        if (b == null) return false;
        AISmelt.StepProgress(out _, out int got);
        var back = WaitAt(server, player, station, output, take.Count, got, nowU, out _);
        float left = back.Model == SmeltOverlap.OwnBatch ? back.W : f.Left;   // L5: a take with a count no more than my put — until my count is out
        var restSteps = PlanRest();
        var rest = restSteps.ConvertAll(x => (x.Do, x.Item, x.Mode, x.Text, x.Slot));   // M1: the steps after the take only (a step done first used it already)
        bool only = DeferRule.OnlyStoresList(output, rest, AISmelt.CraftMaterialsOf, out List<string> userSteps, out List<int> userAt);
        var userRefs = StepRefFact.List(userAt.ConvertAll(i => restSteps[i]));
        string users = string.Join(" → ", userSteps);
        string bkey = SmeltBatchBook.Key(AIAgent.Cur.Name, b);
        if (!DeferRule.Ok(true, false, left, only, users, b.Deferred, out string why))
        {
            string head = why.Split('(')[0];
            if (b.LastWhy != head) { b.LastWhy = head; AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K1 defer no key={KeyText(bkey)} take '{take.Text}' ({why})"); }
            return false;
        }
        var ties = S.Plan.Defer(take, output);
        var deferred = new List<PlanStep> { take }; deferred.AddRange(ties);
        var deferredRefs = StepRefFact.List(deferred);
        string steps = string.Join(" → ", StepRefFact.Texts(deferredRefs));
        var load = AISmelt.LoadAt(station);
        Ov.Batches.Defer(b, nowU, load != null && load.Output == output ? load.PutUnix : 0, left, take.Count > 0 ? take.Count - got : 0);
        b.TakeStep = take;
        // 공용 용광로 순서 4-4 (b): the take put off is still mine until I answer about it (사용자 결정: 계획에 남은 몫은 보존) — on only
        if (AIShare.SmeltOrderOn) { AIShare.Order.OpenHold(AIAgent.Cur.Name, station, output, (long)(nowU * 1000)); AIShare.OrderForce(); AIPlayerSpikeMod.Log($"SMELT-ORDER {AIAgent.Cur.Name}: deferred hold {station} {output} opened (held until an answer takes it off)"); }
        var inv = CultureInfo.InvariantCulture;
        string facts = "{" + $"\"멤버\":{AIYesNoBody.Q(AIAgent.Cur.Id)},\"t\":{now.ToString("F1", inv)},\"묶음\":{AIYesNoBody.Q(bkey)},\"꺼내기key\":{AIYesNoBody.Q(takeKey)},\"계획source\":{AIYesNoBody.Q(S.Plan.Source)},"
            + $"\"남은초\":{left.ToString("F0", inv)},\"시설남은초\":{f.Left},\"뒤단계\":{AIYesNoBody.Q(users)},\"미룬단계\":{AIYesNoBody.Q(steps)},\"돌아가면서는초\":{(back.Known ? back.W.ToString("F0", inv) : "null")},"
            + $"\"호스트지시따름\":{(f.HostOrder == true ? "true" : "false")},\"까닭\":{AIYesNoBody.Q(why)}" + "}";
        AIYesNo.NoteCode(AIAgent.Cur, "defer|" + bkey, DeferRule.QuestionId, facts, true);
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K1 defer key={KeyText(bkey)} take '{take.Text}' left={left:F0}s ({why}); deferred: {steps}; back now {(back.Known ? $"~{back.W:F0}s ({back.Model})" : "?")}");
        var deferWhyKind = userSteps.Count == 0 ? SmeltDeferWhyKind.NoUsers : SmeltDeferWhyKind.OnlyStores;
        AddEventRecord(EventRecord.CraftSmeltDefer(station, output, left, deferWhyKind, userRefs, deferredRefs, back.Known, back.W, OverlapOn ? AheadEntries(station, output, back) : null, S.Plan.Source), force: true);
        AISmelt.DropK1Held();   // 4-3 동작 4: what was taken stays in the bag; the held take progress is not given back
        var deferEnd = AIGoals.EndIn(StepPath.Defer, "꺼내기 미룸 — " + why, "꺼내기 미룸: " + why);
        Ov.DeferEnd = bkey;
        try { AIGoals.EndGoal(server, player, now, deferEnd, EndOrder.ClearStopReport, "꺼내기 미룸"); }
        finally { Ov.DeferEnd = null; }
        return true;
    }

    private static bool IsSmeltLoadOwned(SmeltLoad l)
    {
        if (l == null) return false;
        string me = AIAgent.Cur.Name;
        bool orderOn = AIShare.SmeltOrderOn;
        bool planTakes = PlanTakesSmelt(l.Key, l.Output);
        bool hasOpenHold = orderOn && AIShare.Order.HoldsOf(me).Exists(h => h.Station == l.Key && h.Output == l.Output);
        int orderLeft = orderOn ? AIShare.Order.LeftOf(me, l.Key, l.Output) : 0;
        bool batchDeferred = !orderOn && SmeltDeferOn && Ov.Batches.Get(l.Key, l.Output)?.Deferred == true;
        return AISmeltRules.IsOwnedLoad(orderOn, planTakes, hasOpenHold, orderLeft, SmeltDeferOn, batchDeferred);
    }

    // Collects ready smelt alerts for owned loads whose full owned output is done, skipping loads with a deterministic active take ahead.
    private static List<SmeltAlertEvent> SmeltReadyEvents(World server, Entity player)
    {
        var est = SmeltDeferOn ? new Dictionary<string, SmeltWaitEst>(StringComparer.Ordinal) : null;
        SmeltWaitEst Back(SmeltLoad l)
        {
            if (est.TryGetValue(l.Key, out var e)) return e;
            var b = Ov.Batches.Get(l.Key, l.Output);
            e = b != null && b.Deferred ? WaitAt(server, player, l.Key, l.Output, b.TakeNeed, 0, UnixNowF, out _) : new SmeltWaitEst { W = -1f, Model = SmeltOverlap.Unknown };
            est[l.Key] = e;
            return e;
        }
        Func<SmeltLoad, long> readyAt = null;
        Func<SmeltLoad, (bool known, float waitSec)> backWait = null;
        if (SmeltDeferOn)
        {
            readyAt = l => { var e = Back(l); return e.Known && e.W > 0f ? (long)Math.Ceiling(e.End) : 0L; };
            backWait = l => { var e = Back(l); return (e.Known, e.W); };
        }
        return AISmelt.TakeReadyEvents(readyAt, backWait, IsSmeltLoadOwned,
            l => S.Plan.Active && SmeltOverlap.TakeAheadKnown(S.Plan.KeepsSteps(), S.Plan.KeepsIndex, l.Key, l.Output, SmeltBatchesOn ? Ov.Batches.Get(l.Key, l.Output)?.TakeStep : null));
    }

    // Captures active deferred smelt rows with millisecond observation timestamps and open order-book holds.
    internal static List<SmeltDeferredRowFact> CaptureSmeltDeferred(World server, Entity player)
    {
        var rows = new List<SmeltDeferredRowFact>();
        if (!SmeltDeferOn) return rows;
        try
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            double nowU = nowMs / 1000.0;
            var listedKeys = new HashSet<(string station, string output)>();
            foreach (var b in Ov.Batches.Open)
            {
                if (!b.Deferred) continue;
                if (!b.Listed && b.OffByPlan && !PlanTakesSmelt(b.Station, b.Output, b.TakeStep)) { b.Listed = true; b.OffByPlan = false; AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: smelt_deferred {b.Station} {b.Output} #{b.No} on again (the take set again left the plan)"); }
                if (!b.Listed) continue;
                var load = AISmelt.LoadAt(b.Station);
                bool mine = load != null && load.Output == b.Output;
                AIShare.Board.Stations.TryGetValue(b.Station, out var bs);
                string off = PlanTakesSmelt(b.Station, b.Output, b.TakeStep) ? "계획에 그 꺼내기가 다시 들어옴" : DeferRule.BoardEmpty(bs, b.Output, mine ? load.Input : null) ? "시설에 그 결과물이 남지 않음" : null;
                if (off != null) { b.Listed = false; b.OffByPlan = off == "계획에 그 꺼내기가 다시 들어옴"; AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: smelt_deferred {b.Station} {b.Output} #{b.No} off ({off})"); continue; }
                var back = WaitAt(server, player, b.Station, b.Output, b.TakeNeed, 0, nowU, out _);
                long seenMs = bs == null ? 0 : bs.StateMs > 0 ? bs.StateMs : bs.SeenMs;
                int mineN = AIShare.SmeltOrderOn ? AIShare.Order.LeftOf(AIAgent.Cur.Name, b.Station, b.Output) + AIShare.Order.MovedOpenOf(AIAgent.Cur.Name, b.Station, b.Output) : mine ? load.Expected - load.Taken : 0;
                rows.Add(new SmeltDeferredRowFact
                {
                    StationKey = b.Station ?? "",
                    Output = b.Output ?? "",
                    MineCount = mineN,
                    WaitKnown = back.Known,
                    WaitSec = back.W,
                    WaitModel = back.Model ?? SmeltOverlap.Unknown,
                    SeenUnixMs = seenMs,
                    NowUnixMs = nowMs,
                    IsOrderHold = false,
                });
                listedKeys.Add((b.Station, b.Output));
            }
            if (AIShare.SmeltOrderOn) rows.AddRange(OrderHoldRows(listedKeys));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt_deferred failed", e); }
        return rows;
    }

    // ---- 겹침 셈 (2-1 · 2-3): my row on the board
    private static void PublishSmeltRow(World server, Entity player, double nowU, bool fresh)
    {
        var held = S.Plan.KeepsSteps();
        var row = new SmeltPlanRow { Member = AIAgent.Cur.Name, Source = S.Plan.KeepsSource ?? "", Index = S.Plan.KeepsIndex, Total = held.Count, PublishedMs = (long)Math.Round(nowU * 1000) };
        Ov.OvPubAt = nowU;
        if (S.Plan.Keeps)   // a held plan keeps its row (its smelt shares stay)
        {
            var steps = held;
            bool finished = S.Plan.Paused != null || S._planNext;   // the step now is done; the next one starts later
            int from = finished ? S.Plan.KeepsIndex + 1 : S.Plan.KeepsIndex;
            var g = AIBrain.Goal;
            bool running = !finished && g.IsReal && S.Plan.Owns(g.source);
            double started = running ? nowU - Math.Max(0f, Time.realtimeSinceStartup - g.startTime) : nowU;
            var times = SmeltOverlap.StartTimes(steps, from, started, nowU, (s, i) => SmeltOverlap.StepSeconds(s, s != null && s.Do == "gather" ? GatherNeed(server, player, s) : -1));
            var shortBy = PutShortByStep(server, player, steps, from, fresh);
            var putAt = new Dictionary<string, string>(StringComparer.Ordinal);   // result → the station of the plan's last put of it (a take with no where)
            for (int i = Math.Max(0, from); i < steps.Count; i++)
            {
                var s = steps[i];
                if (s == null || s.Do != "smelt" || s.Mode != "put" && s.Mode != "take") continue;
                string output = AILifeGoalForm.Text(s.Item);
                if (output == null) continue;   // a take naming no result: what it takes is not known ahead
                string station = AILifeGoalForm.Text(s.Where);
                shortBy.TryGetValue(i, out var sp);
                if (station == null && s.Mode == "put") station = sp.station;
                if (station == null && s.Mode == "take") putAt.TryGetValue(output, out station);
                if (station == null && Enum.TryParse(output, out ObjectID id) && AISmelt.Resolve(server, player, s.Mode, id, null, out string key) == null) station = key;
                if (station == null) continue;
                int count = s.Count;
                if (s.Mode == "put")
                {
                    putAt[output] = station;
                    count = SmeltOverlap.PutCount(s.Count, sp.shortBy, -1);
                    // the put running now: what it still has to put (what went in is in its put record already)
                    if (i == S.Plan.Index && running && g.kind == GoalKind.Smelt && g.mode == "put") { AISmelt.StepProgress(out int units, out _); count = Math.Max(0, count - units / Math.Max(1, sp.per)); }
                }
                row.Steps.Add(new SmeltPlanStep { StepIndex = i, Mode = s.Mode, Station = station, Output = output, Count = count, IsCode = S.Plan.ByCode.Contains(s), Text = s.Text,
                    EtaKnown = times[i].HasValue, EtaSec = times[i].HasValue ? times[i].Value - nowU : 0 });
            }
        }
        SmeltBoard.Put(row);
    }
    // the P1 walk's shortage of each put from the step now (results), its material per result and station — walked again only for a new
    // plan or step (the 10 s refresh moves the times only)
    private static Dictionary<int, (int shortBy, int per, string station)> PutShortByStep(World server, Entity player, List<PlanStep> steps, int from, bool fresh)
    {
        string sig = $"{S.Plan.KeepsSource}|{from}|{steps.Count}";
        if (!fresh && Ov.OvShortSig == sig && Ov.OvShort != null) return Ov.OvShort;
        var res = new Dictionary<int, (int shortBy, int per, string station)>();
        try
        {
            if (from >= 0 && from < steps.Count)
            {
                var rest = WalkSteps(steps.GetRange(from, steps.Count - from));
                var w = PlanWorldNow(server, player, rest.FindAll(x => x != null));
                var r = AIPlanMaterials.Walk(rest, w);
                for (int k = 0; k < rest.Count; k++)
                {
                    var s = rest[k];
                    if (s == null || s.Do != "smelt" || s.Mode != "put") continue;
                    var sc = w.Smelt(s.Item, AILifeGoalForm.Text(s.Where));
                    if (sc == null) continue;
                    int per = Math.Max(1, sc.Per), miss = 0;
                    foreach (var row in r.Direct) if (row.Step == k && row.Item == sc.Input) miss += row.Missing;
                    foreach (var row in r.Chained) if (row.Step == k && row.Item == sc.Input) miss += row.Missing;
                    res[from + k] = ((miss + per - 1) / per, per, string.IsNullOrEmpty(sc.Station) ? null : sc.Station);
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt overlap walk failed (the puts' counts as given)", e); }
        Ov.OvShortSig = sig; Ov.OvShort = res;
        return res;
    }

    // one take of my plan and its wait now
    private sealed class OverlapCount
    {
        public SmeltPlanStep Take; public SmeltBatch Batch; public string Key = "";
        public SmeltWaitEst Est; public List<SmeltPut> Line = new List<SmeltPut>(); public float Per;
        public List<string> Unknown = new List<string>(), Other = new List<string>();
        public bool AtTake;
    }
    private static List<OverlapCount> OverlapCounts(World server, Entity player)
    {
        var res = new List<OverlapCount>();
        var row = SmeltBoard.Row(AIAgent.Cur.Name);
        if (row == null) return res;
        double nowU = UnixNowF;
        var g = AIBrain.Goal;
        foreach (var t in row.Steps)
        {
            if (t.Mode != "take") continue;
            var c = new OverlapCount { Take = t };
            c.Batch = Ov.Batches.Touch(t.Station, t.Output, nowU);
            c.Key = SmeltBatchBook.Key(AIAgent.Cur.Name, c.Batch);
            c.AtTake = t.StepIndex == S.Plan.Index && g.IsReal && S.Plan.Owns(g.source) && g.kind == GoalKind.Smelt && g.mode == "take";
            if (!t.EtaKnown) { c.Est = new SmeltWaitEst { W = -1f, Model = SmeltOverlap.Unknown, Why = "꺼내기 앞에 끝이 정해지지 않은 단계" }; res.Add(c); continue; }
            var puts = SmeltLineNow(server, player, t.Station, t.Output, nowU, out float per);
            puts.AddRange(SmeltBoard.Puts(t.Station, t.Output, out c.Unknown, out c.Other));
            c.Line = SmeltOverlap.Queue(puts, per); c.Per = per;
            int got = 0;
            if (c.AtTake) AISmelt.StepProgress(out _, out got);
            c.Est = SmeltOverlap.WaitModel(c.Line, new SmeltTakeAt { Who = AIAgent.Cur.Name, At = row.PublishedMs / 1000.0 + t.EtaSec, Count = t.Count, Received = got }, per);
            res.Add(c);
        }
        return res;
    }
    // Other members' planned puts on the station line after now.
    private static List<(string Member, int Count)> AheadEntries(string station, string output, SmeltWaitEst e)
    {
        var parts = new List<(string, int)>();
        foreach (var p in SmeltBoard.Puts(station, output, out _, out _)) if (p.Who != AIAgent.Cur.Name && (!e.Known || p.At <= e.End)) parts.Add((p.Who, p.N));
        return parts;
    }

    // the count and what it leads to (2-5, 3-1). own: my plan was received (overlapAnswer: set by an answer to an overlap call); else
    // another member's row changed (who). A call is queued only (M5): the words in OverlapAlert, the trigger waiting; the tick sends it.
    private static void OverlapRecount(World server, Entity player, string why, bool own, bool overlapAnswer, string who)
    {
        double nowU = UnixNowF; float now = Time.realtimeSinceStartup;
        bool askable = Watching && !AITestControl.UpperOff;   // 3-1 ⑤ (a fight, the detonate lock: the send waits — OverlapSendNow)
        foreach (var c in OverlapCounts(server, player))
        {
            var act = SmeltOverlap.Decide(c.Est, own, overlapAnswer, c.AtTake, c.Batch, Ov.OvCalls, nowU, AITestSwitches.SmeltOverlapDry);
            if (act == OverlapAct.Call && !askable) act = OverlapAct.Later;   // not noted: a later count may call
            float before = c.Batch != null ? c.Batch.LastW : -1f;
            if (act == OverlapAct.Call)
            {
                bool hasAgain = !own && before >= 0f && c.Est.W > before;
                string head = hasAgain ? SmeltOverlap.AgainHead(who, before, c.Est.W) : "";
                S.OverlapAlert.Add(OverlapEventFor(server, player, c, head, nowU, hasAgain ? who : "", hasAgain ? before : -1f), nowU);
                if (_pendingTrigger == null || PlanInbox.Priority(SmeltOverlap.Trigger) > PlanInbox.Priority(_pendingTrigger)) { _pendingTrigger = SmeltOverlap.Trigger; if (_retryAt < now) _retryAt = now; }
            }
            else if (act == OverlapAct.Limit) AddEventRecord(EventRecord.CraftSmeltOverlapLimit(c.Take.Station, c.Take.Output, AheadEntries(c.Take.Station, c.Take.Output, c.Est), c.Est.W, S.Plan.Source), force: true);
            else if (act == OverlapAct.AtTake) AddEventRecord(EventRecord.CraftSmeltOverlapAtTake(c.Take.StepIndex + 1, c.Take.Station, c.Take.Output, c.Est.W, S.Plan.Source), force: true);
            SmeltOverlap.Noted(act, c.Est, own, c.Batch, Ov.OvCalls, nowU);
            if (c.Batch != null && c.Est.Known) c.Batch.LastW = c.Est.W;
            // HEAD 결정 2026-11-15: a line only when the wait moved more than 10 s — the first count of a batch and a count that calls always
            bool say = SmeltOverlap.SayCount(c.Batch == null || !c.Batch.Counted, act, c.Est, before);
            if (c.Batch != null) c.Batch.Counted = true;
            if (say) AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: smelt overlap ({why}) key={KeyText(c.Key)} take {c.Take.StepIndex + 1}/{S.Plan.Count} '{c.Take.Text}' W={(c.Est.Known ? $"{c.Est.W:F0}s" : "?")} model={c.Est.Model}{(c.Est.Known ? "" : $"({c.Est.Why})")} ahead=[{SmeltOverlap.LineLog(c.Line)}]"
                + $"{(c.Unknown.Count > 0 ? $" unknown=[{string.Join("; ", c.Unknown)}]" : "")}{(c.Other.Count > 0 ? $" other=[{string.Join("; ", c.Other)}]" : "")} → {SmeltOverlap.ActWord(act)}"
                + $"{(c.Batch != null ? $" (calls own {c.Batch.OwnCalls} others {c.Batch.OthersCalls}, member {SmeltOverlap.RecentCalls(Ov.OvCalls, nowU)}/300s)" : "")}");
        }
    }
    // Builds a structured OverlapAlertEvent snapshot for one take.
    private static OverlapAlertEvent OverlapEventFor(World server, Entity player, OverlapCount c, string head, double nowU, string againWho, float beforeW)
    {
        var steps = S.Plan.Steps(); int ti = c.Take.StepIndex;
        int putI = -1;
        for (int i = Math.Min(ti, steps.Count) - 1; i >= Math.Max(0, S.Plan.Index); i--) { var s = steps[i]; if (s != null && s.Do == "smelt" && s.Mode == "put" && AILifeGoalForm.Text(s.Item) == c.Take.Output) { putI = i; break; } }
        var between = new List<string>();
        for (int i = Math.Max(putI + 1, Math.Max(0, S.Plan.Index)); i < ti && i < steps.Count; i++)
        {
            var s = steps[i]; if (s == null) continue;
            var sec = SmeltOverlap.StepSeconds(s, s.Do == "gather" ? GatherNeed(server, player, s) : -1);
            between.Add(sec.HasValue ? $"{s.Text}(약 {SmeltOverlap.Sec(sec.Value)}초)" : $"{s.Text}(끝 모름)");
        }
        var after = new List<string>();
        for (int i = ti + 1; i < steps.Count; i++)
        {
            var s = steps[i]; if (s == null) continue;
            bool uses = AISmeltRules.UsedBy(c.Take.Output, new[] { (s.Do, s.Item, s.Mode, s.Text, s.Slot) }, AISmelt.CraftMaterialsOf) != null;
            after.Add(uses ? $"{s.Text}(결과물을 씀)" : s.Text);
        }
        var f = new OverlapFacts
        {
            Order = AIShare.SmeltOrderOn, Head = head ?? "", Me = AIAgent.Cur.Name, TakeNo = ti + 1, PlanCount = S.Plan.Count, TakeCount = c.Take.Count, TakeText = c.Take.Text, Station = c.Take.Station, Output = c.Take.Output,
            Model = c.Est.Model, W = c.Est.W, Per = c.Per, Now = UnixNowF, Line = c.Line, Unknown = c.Unknown, Other = c.Other,
            Between = string.Join(", ", between), After = string.Join(" → ", after), OtherStations = OtherStationsWords(c.Take.Station),
        };
        return new OverlapAlertEvent(++S._overlapAlertSeq, UnixNow, AIBrain.GoalRevision, c.Key, head ?? "", nowU, againWho, beforeW, c.Est.W, f, timelineSeq: AITimelineSeq.Next());
    }
    // the other stations of that kind the board knows, with their time left
    private static string OtherStationsWords(string station)
    {
        int c = station.IndexOf(':'), at = station.IndexOf('@');
        string kind = c >= 0 && at > c ? station.Substring(c + 1, at - c - 1) : "";
        var l = new List<string>();
        foreach (var s in AIShare.Board.Stations.Values)
            if (s != null && s.Process && s.Key != station && s.Kind == kind)
                l.Add(!s.StateKnown ? $"{s.Key}(칸 상태 모름)" : s.Left > 0f ? $"{s.Key}(남은 약 {SmeltOverlap.Sec(s.Left)}초)" : $"{s.Key}(가공 중 아님)");
        return string.Join(", ", l);
    }
    // Moves pending overlap alerts and batch keys into flight for the report being built.
    internal static List<OverlapAlertEvent> TakeOverlapAlertEvents() => S.OverlapAlert.Take(UnixNowF);
    // Re-evaluates pending smelt_overlap entries before sending, dropping only when none remain above threshold.
    private static bool OverlapSendNow(World server, Entity player, float now)
    {
        try
        {
            if (!S.OverlapAlert.HasPending) { S.OverlapAlert.Drop(); AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: smelt overlap not sent (no words wait)"); return false; }
            double nowU = UnixNowF;
            if (AIBrain.InCombatNow || AIPlanLockGate.DeferFirstStep(AIDetonate.LockedFor(AIAgent.Cur) || AIWarpRuntime.IsTeleportLockedFor(AIAgent.Cur))) { _pendingTrigger = SmeltOverlap.Trigger; _retryAt = now + 2f; return false; }
            var g = AIBrain.Goal;
            var all = OverlapCounts(server, player);
            var counts = !S.OverlapAlert.HasPendingKeys ? all : all.FindAll(x => S.OverlapAlert.ContainsPendingKey(x.Key));
            bool putThere = g.IsReal && S.Plan.Owns(g.source) && g.kind == GoalKind.Smelt && g.mode == "put" && counts.Exists(x => x.Take.Station == AISmelt.ActiveStationKeyOrGoal(g));
            if (SmeltOverlap.HoldForPut(putThere, S.OverlapAlert.QueuedAt < 0 ? nowU : S.OverlapAlert.QueuedAt, nowU)) { _pendingTrigger = SmeltOverlap.Trigger; _retryAt = now + 2f; return false; }
            var events = new List<OverlapAlertEvent>(); var ws = new List<string>();
            foreach (var x in counts)
            {
                if (!x.Est.Known || x.Est.W < SmeltOverlapParams.Threshold || x.AtTake) continue;
                S.OverlapAlert.TryGetPendingHead(x.Key, out string head);
                events.Add(OverlapEventFor(server, player, x, head, nowU, "", -1f));
                if (x.Batch != null) { x.Batch.LastW = x.Est.W; x.Batch.ToldW = x.Est.W; }
                ws.Add($"{KeyText(x.Key)} {x.Est.W:F0}s");
            }
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: smelt overlap counted again to send: {(events.Count == 0 ? "under now — not sent, its words dropped" : string.Join(", ", ws))}");
            if (events.Count == 0) { S.OverlapAlert.Drop(); return false; }
            S.OverlapAlert.ReplacePendingVisible(events);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt overlap send check failed (sent as it was)", e); return true; }
    }
    // G2 (4-1): a put step of this plan ended done — what it put, kept for an overlap answer to this plan
    private static void OverlapPutDone(string source, string goalText)
    {
        if (!AISmelt.PutDoneAfterStep(source, goalText, out string station, out string output, out int results)) return;
        if (!OverlapOn || !S.Plan.Owns(source)) return;
        if (S.Plan.ByCode.Contains(S.Plan.Current)) return;   // 검수 하2: a put code put in — K3's credit takes it off the answer already (G2 is for the upper side's steps)
        Ov.PutCredits.RemoveAll(x => x.Source != source);
        var byStation = AISmelt.TakePutDoneByStation();
        if (byStation.Count > 0)
        {
            foreach (var (stKey, stRes) in byStation)
            {
                Ov.PutCredits.Add(new SmeltPutCredit { Source = source, Station = stKey, Output = output, Results = stRes });
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: smelt overlap G2 note: {output} {stRes} put at {stKey} by {source}");
            }
        }
        else
        {
            Ov.PutCredits.Add(new SmeltPutCredit { Source = source, Station = station, Output = output, Results = results });
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: smelt overlap G2 note: {output} {results} put at {station} by {source}");
        }
    }
    // G1 · G2 (4-1, M2 · M3 · N1 · L4) on an overlap answer's steps before Set; anything wrong → the steps as given; nothing left → an empty list (the caller keeps the plan, 검수 하3).
    // G1: a step between a put and its take that uses the result and the P1 walk finds short goes right after the take; G2: the puts
    // this plan did already come off
    private static List<PlanStep> OverlapCheckBeforeSet(World server, Entity player, List<PlanStep> steps)
    {
        try
        {
            var g = AIBrain.Goal;
            var shortAt = new HashSet<(int step, string item)>(); bool walked = true;
            try
            {
                var walk = AIPlanMaterials.Walk(steps, PlanWorldNow(server, player, steps.FindAll(x => x != null)));
                foreach (var row in walk.Direct) if (row.Missing > 0) shortAt.Add((row.Step, row.Item));
                foreach (var row in walk.Chained) if (row.Missing > 0) shortAt.Add((row.Step, row.Item));
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("planner: overlap answer walk failed (G1 moves nothing)", e); walked = false; }
            var entries1 = new List<SmeltOverlapAdjustEntry>();
            var moved = walked ? SmeltOverlap.MoveShortUsersEntries(steps, (i, o) => shortAt.Contains((i, o)), AISmelt.CraftMaterialsOf, out entries1) : new List<PlanStep>(steps);
            string running = g.IsReal && S.Plan.Owns(g.source) && g.kind == GoalKind.Smelt && g.mode == "put" ? g.item + "|" + AISmelt.ActiveStationKeyOrGoal(g) : null;
            var res = SmeltOverlap.CreditPutsEntries(moved, Ov.PutCredits, S.Plan.Source, running, out List<SmeltOverlapAdjustEntry> entries);
            entries.InsertRange(0, entries1);
            if (entries.Count == 0) return steps;
            if (res.Count == 0) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: overlap answer G2 leaves no step ({string.Join("; ", entries.ConvertAll(SmeltOverlap.FormatAdjust))}): kept as keep"); return res; }
            foreach (var x in entries) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: overlap answer G2: {SmeltOverlap.FormatAdjust(x)}"); AddEventRecord(EventRecord.CraftSmeltOverlapAdjusted(x, _reqReport), force: true); }
            return res;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: overlap answer check failed (the steps as given)", e); return steps; }
    }
    // Emits informational overlap notes after setting an overlap answer.
    private static void OverlapNotesAfterSet()
    {
        try { foreach (var x in SmeltOverlap.AfterSetNoteEntries(S.Plan.Steps(), S.Plan.Index)) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: overlap answer note: {SmeltOverlap.FormatAfterSet(x)}"); AddEventRecord(EventRecord.CraftSmeltOverlapAfterSet(x, _reqReport), force: true); } }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: overlap answer notes failed", e); }
    }
    // a set answer was taken (Apply, after SmeltWaitNote): my row and the count (overlapAnswer: its report carried the words)
    private static void OverlapOwnPlan(World server, Entity player, bool overlapAnswer)
    {
        if (!OverlapOn) return;
        try
        {
            double nowU = UnixNowF;
            PublishSmeltRow(server, player, nowU, true);
            Ov.OvSig = OverlapPlanSig();
            OverlapRecount(server, player, overlapAnswer ? "own, overlap answer" : "own", true, overlapAnswer, null);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt overlap (own plan) failed", e); }
    }
    private static string OverlapPlanSig() => $"{S.Plan.Source}|{S.Plan.Index}|{S.Plan.Count}|{(S.Plan.Paused != null ? 1 : 0)}|{(S._planNext ? 1 : 0)}";
    // every 2 s: my row (at a step change, every 10 s), and the count again when another member's row changed
    private static void TickOverlap(World server, Entity player, float now)
    {
        if (!OverlapOn || now < Ov.OvAt) return;
        Ov.OvAt = now + 2f;
        try
        {
            double nowU = UnixNowF;
            string sig = OverlapPlanSig();
            if (sig != Ov.OvSig || nowU - Ov.OvPubAt >= SmeltOverlapParams.RepublishSec) { PublishSmeltRow(server, player, nowU, sig != Ov.OvSig); Ov.OvSig = sig; }
            string others = SmeltBoard.OthersSig(AIAgent.Cur.Name);
            if (others == Ov.OvOthers) return;
            bool first = Ov.OvOthers == null;
            Ov.OvOthersBefore = Ov.OvOthers; Ov.OvOthers = others;
            string who = string.Join(",", SmeltPlanBoard.Changed(Ov.OvOthersBefore, others));
            if (!first) OverlapRecount(server, player, "others " + who, false, false, who);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt overlap tick failed", e); }
    }
}
