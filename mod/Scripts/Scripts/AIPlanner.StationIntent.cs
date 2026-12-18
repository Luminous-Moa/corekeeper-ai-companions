// AIPlanner — 시설 계획 겹침 (the rules: Core/AIStationIntent.cs). Only with craftscript on and no AIPlayers/stationintent.off; off,
// nothing of it runs and no row is on the board.
//  - StationIntentFilter (CheckReason, after the answer's form is checked, before step 1 is checked against the world; not for a stale
//    answer, which is never set): the answer's
//    base station steps another member took first, or that came into the base since the report, are taken out (or their counts cut)
//    of the list as given; every step out → the answer is refused (cut 0). Nothing else is left behind but S.SI.Pending.
//  - StationIntentTaken (Apply, where the answer's fate is known: set, refused, the plan-limit re-ask, the overlap keep): the words
//    with the steps really set go into last_answer_rejected and the events, the fact keys are kept, station_taken is queued (once an
//    answer, not for the same facts again, 2 in 300 s, not while the upper LLM is down or another report waits). At a set my row goes
//    on the board at once (the next answer of another member reads it).
//    station_taken is the lowest trigger (as smelt_overlap): another trigger of the same answer goes instead and the words ride on it.
//  - StationIntentPlaced (AIPlaceGoal.NotePlaced): a station my row has placing went down — kept as placed until the board shows it.
//  - TickStationIntent: my row again when my plan, step or place records change, else every second; the fact keys whose fact is gone;
//    a queued station_taken counted against the limit once it is sent.
//  - StationIntentCredit: what the filter counted for a place step that stayed (AIPlaceGoal.ShareSkip passes it to the place check).
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    internal static readonly StationPlanBoard StationBoard = new StationPlanBoard();
    private static bool StationIntentOn => AITestSwitches.StationIntent;
    private enum SiAt { Set, Refused, LimitAsk, LimitStop, OverlapKeep }
    private static long SiNowMs => (long)Math.Round(UnixNowF * 1000);
    private static bool SiHeld(string member) { var a = AIAgent.Find(member); return a != null && a.Hold; }

    private static string SiStationKind(World server, string item)
    {
        if (string.IsNullOrEmpty(item) || !AIBrain.TryItemPublic(item, out ObjectID id, out _) || id == ObjectID.None) return null;
        return AIPlaceGoal.TryIsSharedBaseFacility(server, id, out bool st) && st ? id.ToString() : null;
    }
    private static SiBase SiBaseAt(int x, int y) => AIShare.BaseAt(x, y, out var b) ? new SiBase { Id = b.Id, Label = b.Main ? "" : b.Label } : null;
    private static SiBase SiMain() { var m = AIShareBases.Main(AIShare.SharedBases()); return new SiBase { Id = m.Id, Label = "" }; }
    // the base I stand in (my position as the share tick last read it)
    private static SiBase SiHere() => AIShare.MyPos(out float x, out float y) && AIShare.BaseAt(x, y, out var b) ? new SiBase { Id = b.Id, Label = b.Main ? "" : b.Label } : null;
    private static List<SiTarget> SiTargets(World server, IList<PlanStep> steps)
    {
        var main = SiMain(); var here = SiHere();
        return StationIntentRules.Targets(steps, item => SiStationKind(server, item), st => StationIntentRules.BaseOfWhere(st.Where, SiBaseAt, main, here), main);
    }
    private static bool SiHasNow(string kind, string baseId) => AIShare.StationsOfKind(kind).FindIndex(b => SiBaseAt(b.X, b.Y)?.Id == baseId) >= 0;
    private static bool SiMadeAt(World server, Entity player, string item, string kind)
        => Enum.TryParse(kind, out ObjectID sid) && AIBrain.TryItemPublic(item ?? "", out ObjectID iid, out _) && AICraft.PrefabRecipes(server, sid).Contains(iid) && !AICraft.HandRecipes(server, player).Contains(iid);

    // ---- CheckReason: the answer's steps (changed in place); true: every step went (allWhy: the refusal's why)
    // stale: a stale set answer is never set (AIPlanRules.OnStale) — not filtered
    private static bool StationIntentFilter(World server, Entity player, List<PlanStep> steps, bool stale, out string allWhy)
    {
        allWhy = null; S.SI.Pending = null;
        if (!StationIntentOn || stale || steps == null || steps.Count == 0) return false;
        try
        {
            string src = $"llm:{AIAgent.Cur.Id}#{_reqReport}";
            var main = SiMain(); var here = SiHere();
            var x = new SiInput
            {
                Me = AIAgent.Cur.Name, Source = src, NowMs = SiNowMs, Main = main,
                StationKind = item => SiStationKind(server, item),
                PlaceBase = st => StationIntentRules.BaseOfWhere(st.Where, SiBaseAt, main, here),
                Shown = k => AIShare.ShownFor(src, k),
                NowOfKind = k => AIShare.StationsOfKind(k),
                BaseIdAt = (bx, by) => SiBaseAt(bx, by)?.Id,
                Board = StationBoard, Held = SiHeld,
            };
            var p = StationIntentRules.Filter(steps, x);
            if (p == null) return false;
            S.SI.Pending = p;
            AIPlayerSpikeMod.Log($"STATION-INTENT drop {AIAgent.Cur.Name}: report #{_reqReport} {p.LogText()}; plan as given [{p.Original}]{(p.AllDropped ? " — every step: not taken" : $" → [{string.Join(" → ", steps.ConvertAll(s => s.Text))}]")}");
            if (!p.AllDropped) return false;
            allWhy = StationIntentRules.AllDroppedWhy(p);
            return true;
        }
        catch (Exception e) { S.SI.Pending = null; AIPlayerSpikeMod.LogError("planner: station intent filter failed (the answer as given)", e); return false; }
    }

    // ---- Apply: the answer's fate is known
    private static void StationIntentTaken(World server, Entity player, float now, SiAt at) { string note = null; StationIntentTaken(server, player, now, at, ref note); }
    private static void StationIntentTaken(World server, Entity player, float now, SiAt at, ref string note)
    {
        var si = S.SI; var p = si.Pending; si.Pending = null;
        if (!StationIntentOn) return;
        try
        {
            long ms = SiNowMs;
            if (at == SiAt.Set) { StationIntentRow(server, player, ms); si.RowSig = SiSig(); SyncSiRowKey(si); si.SetCredit(p?.Source, p?.Credit); }
            if (p == null) return;
            string text = null;
            if (!p.AllDropped)
            {
                string tail = at == SiAt.Refused ? "나머지 단계도 이번에는 받지 않음(1단계를 지금 시작할 수 없음 — 까닭은 같은 글의 앞부분)."
                    : at == SiAt.LimitAsk ? "이 답은 명시 상한을 확정하지 못해 받지 않았고 곧 다시 물음."
                    : at == SiAt.LimitStop ? "이 답은 명시 상한을 확정하지 못해 받지 않음(별도 즉시 재요청 없음)."
                    : at == SiAt.OverlapKeep ? "남은 단계가 이 계획이 이미 한 넣기뿐이라 계획은 그대로 둠." : null;
                text = StationIntentRules.Note(p, at == SiAt.Set ? S.Plan.Steps() : null, tail, (item, k) => SiMadeAt(server, player, item, k), SiHasNow);
            }
            bool same = StationIntentRules.AgainSame(p, si.Keys);
            var keys = p.Keys;
            foreach (var k in keys) si.Keys.Add(k);
            if (text != null) { NotePartialReject(text); note = AppendRejected(note, text); }
            double sec = ms / 1000.0;
            string call;
            if (same) call = "again-same";
            else if (at == SiAt.LimitStop) call = "limit-stop (the words go with the next report)";
            else if (!StationIntentRules.CallAllowed(si.Calls, sec)) call = "limit (the words go with the next report)";
            else if (S._down != null) call = "upper LLM down";
            else if (!PendingFree) call = $"report {_pendingTrigger} waits (the words go with it)";
            else { _pendingTrigger = StationIntentParams.Trigger; _retryAt = now; si.CallQueued = true; call = "queued " + StationIntentParams.Trigger; }   // counted when it is sent (TickStationIntent)
            AIPlayerSpikeMod.Log($"STATION-INTENT {(same ? "again-same" : "told")} {AIAgent.Cur.Name}: report #{_reqReport} {at}: {call}; keys [{string.Join(" ", keys)}]");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: station intent note failed", e); }
    }

    // ---- per tick
    private static string SiSig()
    {
        var g = AIBrain.Goal;
        return $"{S.Plan.Source}|{S.Plan.Index}|{S.Plan.Count}|{(g != null && g.IsReal ? g.kind.ToString() + ":" + g.source : "-")}|{(AIBasePlan.On ? 1 : 0)}|{AIBasePlanPlace.DeferredSigFor(AIAgent.Cur.Name)}|{S.SI.Placed.Count}";
    }
    private static void SyncSiRowKey(StationIntentState si)
    {
        var g = AIBrain.Goal;
        bool gReal = g != null && g.IsReal;
        bool bp = AIBasePlan.On;
        si.SetRowKey(S.Plan.Source ?? "", S.Plan.Index, S.Plan.Count, gReal, gReal ? (int)g.kind : -1, gReal ? (g.source ?? "") : "", bp, bp ? AIBasePlanPlace.DeferredSigFor(AIAgent.Cur.Name) : "", si.Placed.Count);
    }
    private static void TickStationIntent(World server, Entity player, float now)
    {
        var si = S.SI;
        if (!StationIntentOn) { if (si.RowSig != null || si.Keys.Count > 0) { StationBoard.Remove(AIAgent.Cur.Name); si.Clear(); } return; }
        try
        {
            long ms = SiNowMs;
            // the queued station_taken: sent (counted against the limit), or another trigger took its place (its words ride on that one)
            if (si.CallQueued && _pendingTrigger != StationIntentParams.Trigger)
            {
                si.CallQueued = false;
                bool sent = HasWaitingRequest && S.Delivery.Trigger == StationIntentParams.Trigger;
                if (sent) StationIntentRules.NoteCall(si.Calls, ms / 1000.0);
                AIPlayerSpikeMod.Log($"STATION-INTENT {(sent ? "sent" : "replaced")} {AIAgent.Cur.Name}: {(sent ? StationIntentParams.Trigger : $"{_pendingTrigger ?? S.Delivery?.Trigger ?? _reqTrigger ?? "-"} goes instead")}");
            }
            var g = AIBrain.Goal;
            string planSrc = S.Plan.Source ?? "";
            int planIdx = S.Plan.Index, planCnt = S.Plan.Count;
            bool goalReal = g != null && g.IsReal;
            int goalKind = goalReal ? (int)g.kind : -1;
            string goalSrc = goalReal ? (g.source ?? "") : "";
            bool basePlanOn = AIBasePlan.On;
            string defSig = basePlanOn ? AIBasePlanPlace.DeferredSigForUnchecked(AIAgent.Cur.Name) : "";
            int placedCnt = si.Placed.Count;
            bool withinRefresh = ms - si.RowAtMs < StationIntentParams.RefreshMs;
            if (withinRefresh && si.MatchesRowKey(planSrc, planIdx, planCnt, goalReal, goalKind, goalSrc, basePlanOn, defSig, placedCnt))
                return;
            if (withinRefresh && si.RowSig != null && SiSig() == si.RowSig)
            {
                si.SetRowKey(planSrc, planIdx, planCnt, goalReal, goalKind, goalSrc, basePlanOn, defSig, placedCnt);
                return;
            }
            StationIntentRow(server, player, ms);
            si.RowSig = SiSig();
            SyncSiRowKey(si);
            si.KeepCredit(S.Plan.KeepsSource);
            int gone = StationIntentRules.Forget(si.Keys, StationBoard, ms, SiHeld, (k, x, y) => AIShare.StationsOfKind(k).FindIndex(b => b.X == x && b.Y == y) >= 0);
            if (gone > 0) AIPlayerSpikeMod.Log($"STATION-INTENT forget {AIAgent.Cur.Name}: {gone} fact(s) gone; kept [{string.Join(" ", si.Keys)}]");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: station intent tick failed", e); }
    }
    // my row: the plan's station items (running or held) from the step now, else a host goal's one station step, and what
    // was placed; no item → my row goes
    private static void StationIntentRow(World server, Entity player, long ms)
    {
        var si = S.SI; string me = AIAgent.Cur.Name;
        si.RowAtMs = ms;
        StationIntentRules.KeepPlaced(si.Placed, ms, q => StationIntentRules.SeenOnBoard(q, AIShare.StationsOfKind(q.Kind)));
        var g = AIBrain.Goal;
        List<PlanStep> steps = null; int index = -1; string source = "";
        if (S.Plan.Keeps) { steps = S.Plan.KeepsSteps(); index = S.Plan.KeepsIndex; source = S.Plan.KeepsSource; }
        else if (!S.Plan.Keeps && g != null && g.IsReal && g.source == "host" && (g.kind == GoalKind.Craft || g.kind == GoalKind.Place))
        {
            steps = new List<PlanStep> { new PlanStep(g.kind == GoalKind.Craft ? "craft" : "place", g.item.ToString(), Math.Max(1, g.count), string.IsNullOrEmpty(g.where) ? null : g.where) };
            index = 0; source = g.source;
        }
        List<SiTarget> targets = steps != null ? SiTargets(server, steps) : null;
        List<SiDeferred> deferred = null;
        var defItems = AIBasePlanPlace.DeferredItemsFor(me);
        if (defItems.Count > 0)
        {
            deferred = new List<SiDeferred>(defItems.Count);
            foreach (var item in defItems)
                deferred.Add(new SiDeferred { Kind = item, Claim = SiStationKind(server, item) != null });
        }
        var row = StationIntentRules.PlanRow(me, source, steps, index, targets, k => BagCount(server, player, k), si.Placed, ms, SiMain(), deferred);
        if (row.Items.Count == 0) { StationBoard.Remove(me); return; }
        StationBoard.Put(row);
    }

    // ---- AIPlaceGoal.NotePlaced: a station my row has placing went down — kept as placed at once (the next tick puts my row again:
    // the place count is in SiSig), so the step that ends with it leaves no gap before the board shows the station
    internal static void StationIntentPlaced(ObjectID item, int2 at)
    {
        if (!StationIntentOn) return;
        try
        {
            var g = AIBrain.Goal;
            if (g == null || !g.IsReal || g.kind != GoalKind.Place || g.item != item) return;
            string source; int index;
            if (S.Plan.Active && S.Plan.Owns(g.source)) { source = S.Plan.Source; index = S.Plan.Index; }
            else if (!S.Plan.Active && g.source == "host") { source = g.source; index = 0; }
            else return;
            string kind = item.ToString(), me = AIAgent.Cur.Name;
            var p = StationIntentRules.OnPlaced(StationBoard.Row(me), source, index, kind, at.x, at.y, SiNowMs, AIShare.StationsOfKind(kind));
            if (p == null || !S.SI.PlacedNoted.Add($"{source}|{index}|{kind}@{at.x},{at.y}")) return;
            S.SI.Placed.Add(p);
            AIPlayerSpikeMod.Log($"STATION-INTENT placed {me}: {kind}@{at.x},{at.y} (step {index + 1}, {source})");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: station intent place record failed", e); }
    }

    // ---- read by others
    // the place check's credit for a place in the base at (x, y)
    internal static int StationIntentCredit(string source, string kind, float x, float y) => StationIntentOn ? S.SI.CreditFor(source, kind, SiBaseAt((int)Math.Round(x), (int)Math.Round(y))?.Id) : 0;
    // team.members[].builds of a member (null: none)
    internal static List<string> StationBuildsFor(string member)
    {
        if (!StationIntentOn) return null;
        var r = StationBoard.Row(member);
        return StationPlanBoard.Live(r, SiNowMs, SiHeld) ? StationIntentRules.Builds(r) : null;
    }
    private static void StationIntentReset() { StationBoard.Remove(AIAgent.Cur.Name); S.SI.Clear(); }
}
