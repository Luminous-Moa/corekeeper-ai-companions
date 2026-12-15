// AIPlanner — 제작 K3 '재료가 모자라 막혀 위쪽 답을 기다리는 동안 모자란 원료를 직접 캐러 갈까' wired into the game, by hand rules (사용자
// 결정 2026-11-13: Celeris 없음; the rules are Core/AICraftK3.cs). Only with AITestSwitches.CraftScript.
//  - When: a craft step of the plan ended blocked (goal_stalled from the ① rules, C5 found no way) — Settle's K3Decide, while the
//    plan still runs, before it is held. One decision per blocked end (K3Blocked).
//  - The facts (K3Collect): the plan walked from the blocked step (P1 · P2 as C5 does) → what it lacks as raw material; health,
//    enemies in view, the pickaxe in the bag, the shared stock of the short item and its raw (AIShare.Usable, read only), the gather
//    step's own check, an ore of the raw in view. The remembered way (AIBrain.BeginRememberedWay / StepRememberedWay, the gather
//    side's read) goes one plan per planner tick (K3Tick): meanwhile the blocked end waits (the plan stays, no goal; PlanOrphaned
//    leaves it), at most K3Params.MaxReadTicks ticks.
//  - Then the plan is held at the blocked step and the goal_stalled report goes (K3HoldThen: Settle's steps after K3Decide).
//  - Yes: while the answer is awaited, a side goal mines the raw material (gather N, max_s 240, by=craft-K3, 위에서정함) with its own
//    source (the plan's + "|k3": never a step of the plan). Its end (AIGoals.EndGoal → K3SideEnded) is noted, the idle work goes on and
//    the craft is not tried again by itself — the answer decides (keep: again, step.stop: accept, set, hold), and ends the side goal first
//    (K3SideEnd). No: the idle work, as for any held plan.
//  - The record: one AIYesNo.NoteCode line per decision (q=K3, the facts), the gather's end a Note of the same key; the log
//    CRAFT-ASK q=K3 … lines.
using System;
using System.Collections.Generic;
using System.Globalization;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    internal static bool K3Waiting => S.K3.Pending != null;   // the blocked end waits for the way read (PlanOrphaned leaves the plan)
    public const string K3SideNote = "(코드: 막힌 단계를 기다리는 동안 원료 캐기)";
    // Report number of the in-flight delivery (held or dispatched), falling back to the last dispatched report.
    private static int K3BuiltReportId => S.Delivery != null ? S.Delivery.ReportId : _reqReport;

    // the K3 side goal beside a held plan (its source): its end is noted, never a step result
    internal static bool K3SideOwns(string source) => !string.IsNullOrEmpty(source) && source == S.HeldK3Source;

    // Settle's K3Decide: true — handled (decided now: held and reported, maybe the side goal; or the decision waits for the read);
    // false — Settle goes on (hold, report, idle work)
    private static bool K3Blocked(World server, Entity player, StepResult r)
    {
        if (!K3Flow.Asks(r.Trigger, S.Plan, S.K3)) return false;
        var st = S.Plan.Current; string source = r.Source;
        float now = Time.realtimeSinceStartup;
        try
        {
            var f = K3Collect(server, player, st, r.What, source);
            string key = K3Rule.Key(source, st.Text, f.StepNo, f.Target?.Raw ?? "-", f.Round);
            var pre = K3Rule.Pre(f);
            RememberedWayJob job = null;
            if (pre.Verdict == K3Verdict.Read && Enum.TryParse(f.Target.Raw, out ObjectID raw)) job = AIBrain.BeginRememberedWay(server, player, raw);
            var sc = pre.Verdict == K3Verdict.Read ? K3Flow.Start(f, job) : pre;
            if (sc.Verdict == K3Verdict.Read)
            {
                S.K3.Pending = new K3Pending { Facts = f, Job = job, Step = st, Source = source, Result = r, Key = key, At = now };
                AIPlayerSpikeMod.Log($"CRAFT-ASK q=K3 key={KeyText(key)} step='{st.Text}' raw={f.Target.Raw} need={f.Target.RawNeed}: reading the remembered way (one plan a tick, at most {K3Params.MaxReadTicks} ticks); the blocked end waits");
                return true;
            }
            K3Finish(server, player, now, r, f, sc, st, key, 0, source);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K3 failed (held as any block)", e); return false; }
    }

    // every planner tick: the side goal that went with the held plan (set, hold, /ai stop, /ai goal) or was lost is noted; the waiting
    // decision reads one plan
    private static void K3Tick(World server, Entity player, float now)
    {
        var k = S.K3;
        K3GoneNow(server, player, now);
        if (k.Running != null && S.Plan.IsHeld && S.HeldK3Source != null && !(AIBrain.Goal.IsReal && AIBrain.Goal.source == S.HeldK3Source))
            K3SideEnded(server, player, false, "goal_lost", "곁 목표가 지워짐");   // the side goal went another way (a down, a clear): noted, no report
        var p = k.Pending; if (p == null) return;
        if (!K3Flow.Same(p, S.Plan.Active, S.Plan.Source, S.Plan.Current, AIBrain.Goal.IsReal))
        {
            // the answer (set, hold, /ai goal) changed the plan while the way was read: only the result stays recorded
            k.Pending = null;
            AIPlayerSpikeMod.Log($"CRAFT-ASK q=K3 key={KeyText(p.Key)} dropped: the plan changed while the way was read (no decision)");
            return;
        }
        K3Screen sc;
        try { using (AIFrameProf.S("planner.k3")) sc = K3Flow.Tick(p, j => AIBrain.StepRememberedWay(server, player, j)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K3 way read failed (decided with what it has)", e); p.Facts.WayUnfinished = true; sc = K3Rule.Final(p.Facts); }
        if (sc == null) return;
        k.Pending = null;
        try { K3Finish(server, player, now, p.Result, p.Facts, sc, p.Step, p.Key, p.Ticks, p.Source); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K3 failed (held as any block)", e); K3HoldThen(server, player, p.Result, null); }
    }

    // the side goal went with the held plan (set: another plan; stop: hold, /ai stop, /ai goal) — noted now. K3 실기 결함 4: called by the
    // planner tick and right where the plan is let go or replaced (Disable, OnHostGoal, ApplyHold, a set's apply)
    internal static void K3GoneNow(World server, Entity player, float now)
    {
        string above = K3Flow.GoneNow(S.K3, S.Plan);
        if (above != null) K3Ended(server, player, now, above, above == "set" ? "위쪽 답이 새 계획을 줌" : "계획이 멈춤(hold · /ai stop · /ai goal)", above);
    }

    // the decision: one record line; then the plan is held and reported — with the side goal on a yes
    private static void K3Finish(World server, Entity player, float now, StepResult r, K3Facts f, K3Screen sc, PlanStep st, string key, int ticks, string source)
    {
        bool yes = sc.Verdict == K3Verdict.Yes;
        var t = f.Target; var w = f.Way;
        string src = $"\"멤버\":{AIYesNoBody.Q(AIAgent.Cur.Id)},\"t\":{now.ToString("F1", CultureInfo.InvariantCulture)},\"계획source\":{AIYesNoBody.Q(source)},\"목표rev\":{AIGoals.GoalRevision},\"읽은틱\":{ticks}";
        AIYesNo.NoteCode(AIAgent.Cur, key, K3Params.QuestionId, K3Json.Facts(f, sc, src), yes);
        AIPlayerSpikeMod.Log($"CRAFT-ASK q=K3 key={KeyText(key)} step='{st.Text}' raw={t?.Raw ?? "-"} need={(t != null ? t.RawNeed : 0)} screen={sc.Screen} line={sc.Line} why='{Trim(sc.Why, 160)}'"
            + $" way={(w == null ? "-" : w.Found ? $"({w.TileX},{w.TileY})_walk{w.Walk}_walls{w.Walls}_hits{w.Hits}_cost{w.Cost:F0}_tried{w.Tried}" : $"none_tried{w.Tried}")}{(f.WayUnfinished ? "(unfinished)" : "")}"
            + $" seen={(f.SeenDist.HasValue ? $"({f.SeenX},{f.SeenY})_{f.SeenDist.Value:F1}" : "-")} pick={f.Pick ?? "-"}{(w != null && w.Durability >= 0 ? "@" + w.Durability : "")} hp={f.Hp}/{f.HpMax} enemies={f.Enemies} share={f.SharedItem}/{f.SharedRaw} round={f.Round} ticks={ticks}"
            + (f.Seen != null ? $" seencut={f.SeenCut}/{f.Seen.Count}" : ""));   // ores in view left out for base walls
        PlanStep g = null;
        if (yes)
        {
            string place = $"{sc.Place} {sc.X},{sc.Y}";
            g = K3Flow.Put(S.K3, st, t, key, source, place, now, BagCount(server, player, t.Raw));
            if (g == null)
            {
                AIYesNo.Note(AIAgent.Cur, key, K3Json.Outcome(K3Rule.Gather(t.Raw, t.RawNeed).Text, null, 0, t.RawNeed, 0f, "stale", "곁 목표로 걸지 못함", null));
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K3 gather of {t.Raw} for '{st.Text}' could not be set (stale); held as any block");
            }
            else
            {
                S._c5Used.Remove(st);   // the blocked step gets one more C5 when an answer starts it again
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K3 side gather '{g.Text}' beside the held '{st.Text}' ({place}, cost {K1Fmt.Num(K1Later.R1(sc.Cost ?? 0))}, {sc.Line})");
                // the facts of the trip, once (the block's reason is the result's: why_ended); the craft waits for the answer
                AddEventRecord(EventRecord.CraftK3StartGather(f.StepNo, f.PlanCount, StepRefFact.Of(st), t.Raw, t.RawNeed, sc.Place == "보임", sc.X, sc.Y, K3Params.MaxSeconds, source), force: true);
            }
        }
        K3HoldThen(server, player, r, g);
        if (g != null) S.K3.Since = new K3Since { Source = source, Key = key, Raw = t.Raw, Report = K3BuiltReportId, BagAt = S.K3.Running?.BagAt ?? 0 };   // K3 실기 결함 1: what code does for this plan from now on, against the report just built
    }

    // Settle's steps after K3Decide (hold, T3 keep, order note, event, report, then the side goal or the idle work)
    private static void K3HoldThen(World server, Entity player, StepResult r, PlanStep gather)
    {
        if (r == null || !S.Plan.Active) return;
        var all = AIStepResult.SettleSteps(r, true, !S.Plan.HasNext, false, true);
        int at = all.IndexOf(SettleStep.K3Decide);
        RunSteps(server, player, r, all.GetRange(at + 1, all.Count - at - 1), new SettleRun { Trigger = r.Trigger ?? "goal_stalled", Gather = gather });
    }

    // the side goal starts after the held plan's report (its own source: never a step of the plan)
    private static void K3SideStart(World server, Entity player, PlanStep g)
    {
        var run = S.K3.Running; if (run == null || g == null) return;
        S.HeldK3Source = run.SideSource;
        SetGoalFrom(server, player, g, g.Count, run.SideSource);
        ApplyStepExtras(g);   // max_s, by, 위에서정함
        var goal = AIGoals.Goal; if (goal != null && goal.IsReal && goal.source == run.SideSource) goal.note = K3SideNote;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K3 side gather '{g.Text}' starts (source {run.SideSource}); the held step waits for the answer");
    }

    // An answer ends the side goal before it acts on the held plan (keep / accept / set / hold): the goal cleared, its end noted
    private static void K3SideEnd(World server, Entity player, float now, string above)
    {
        if (S.K3.Running == null && S.HeldK3Source == null) return;
        if (AIGoals.Goal.IsReal && K3SideOwns(AIGoals.Goal.source))
        {
            AIGoals.ClearGoal(new GoalEnd("K3 곁 원료 캐기 끝: 위쪽 답", "cancelled", "") { By = EndBy.Code });
            AIBody.Stop(server, player, now, "곁 원료 캐기를 끝냄(위쪽 답)", true);
        }
        K3Ended(server, player, now, above, "위쪽 답(" + above + ")", above);
    }

    // The side goal ended by itself (its count, max_s, the hand rules; AIGoals.EndGoal reached it) or was lost: noted, the idle work goes
    // on — no report, the last result (the held craft) stays
    internal static void K3SideEnded(World server, Entity player, bool done, string end, string why)
    {
        var g = S.K3.Running?.Gather; float now = Time.realtimeSinceStartup;
        foreach (var step in AIStepResult.SettleSteps(null, true, false, false, false, true))
            switch (step)
            {
                case SettleStep.K3SideEnd: K3Ended(server, player, now, end ?? K3Rule.EndOf(done, why), why, null); break;
                case SettleStep.EventLine: AddEventRecord(EventRecord.CraftK3GatherEnded(StepRefFact.Of(g), done, S.Plan.Source), force: true); break;
                case SettleStep.IdleStart: IdleStart(server, player, "곁 원료 캐기 끝: 답을 기다림"); break;
            }
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K3 side gather '{g?.Text}' ended ({end ?? (done ? "completed" : "not done")}); the held step waits for the answer (no report)");
    }

    private static void K3Ended(World server, Entity player, float now, string end, string why, string above)
    {
        var r = S.K3.Running; S.K3.Running = null; S.HeldK3Source = null;
        if (r == null) return;
        int gained = 0;
        try { gained = Math.Max(0, BagCount(server, player, r.Raw) - r.BagAt); } catch { }
        if (S.K3.Since != null && S.K3.Since.Key == r.Key) S.K3.Since.Gathered = gained;   // K3 실기 결함 1
        AIYesNo.Note(AIAgent.Cur, r.Key, K3Json.Outcome(r.Gather.Text, r.Place, gained, r.Need, now - r.At, end, why, above));
        AIPlayerSpikeMod.Log($"CRAFT-ASK q=K3 note key={KeyText(r.Key)} step='{r.Gather.Text}' end={end} gained={gained}/{r.Need} took={now - r.At:F1}s{(above != null ? " above=" + above : "")} why='{Trim(why, 100)}'");
    }

    // K3 실기 결함 1: the plan's step now ended done — a smelt put code put in (C5 / P2) for the K3 plan is noted with the last report sent
    private static void K3SinceStep()
    {
        var s = S.K3.Since; var cur = S.Plan.Current;
        if (s == null || cur == null || S.Plan.Source != s.Source || S.Plan.KindOf(cur) != AIPlanCode.Prep || cur.Do != "smelt" || cur.Mode != "put") return;
        s.Put(cur.Where, cur.Item, cur.Count, K3BuiltReportId);
    }

    // K3 실기 결함 1 (k3a2 t=413.5): a set answer replacing the K3 plan — its head steps code already did after the report it answers
    // (the K3 gather's raw, C5's puts) are passed over (K3SinceRule); the words go to the log and the next report's events
    // an item's smelt recipe (input, per) as the plan walk reads it (null: not smelted)
    private static PlanSmeltCost K3SmeltOf(World server, Entity player, string item, string where = null)
    {
        try { return Enum.TryParse(item ?? "", out ObjectID id) && id != ObjectID.None ? AISmelt.PlanSmelt(server, player, id, where, out _, out _, out _) : null; }   // 검수 N3: where — the furnace a put is on its way into
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K3 smelt recipe read failed", e); return null; }
    }

    private static K3Credit K3SetCredit(World server, Entity player, List<PlanStep> steps)
    {
        var s = S.K3.Since;
        if (s == null) return new K3Credit();
        try
        {
            var r = S.K3.Running;
            if (r != null && r.Key == s.Key) s.Gathered = Math.Max(0, BagCount(server, player, r.Raw) - r.BagAt);   // still gathering: what it got so far
            // 검수 R1: the ore counts only as far as it can still be used — the bag now, a code smelt put of this plan on its way (its presses
            // not confirmed yet), the smelt recipes (input, per)
            K3SincePut inflight = null;
            var cur = S.Plan.Current; var g = AIGoals.Goal;
            if (S.Plan.Active && S.Plan.Source == s.Source && cur != null && S.Plan.KindOf(cur) == AIPlanCode.Prep && cur.Do == "smelt" && cur.Mode == "put"
                && g != null && g.IsReal && g.kind == GoalKind.Smelt && g.mode == "put" && S.Plan.Owns(g.source))
            {
                AISmelt.StepProgress(out int units, out _);
                int per = Math.Max(1, K3SmeltOf(server, player, cur.Item, cur.Where)?.Per ?? 1);   // 검수 N3: read at that furnace (unread: 1, so its ore is not taken as still in the bag)
                inflight = K3SinceRule.OnItsWay(s, cur.Where, cur.Item, cur.Count, units / per, per, _reqReport);   // 검수 N1: its confirmed presses noted as a put done after the report
            }
            var c = K3SinceRule.Credit(s, steps, _reqReport, S.Plan.KeepsSource, BagCount(server, player, s.Raw), inflight, it => K3SmeltOf(server, player, it));
            if (!c.Any) return c;
            string w = K3SinceRule.FormatEntries(c.Entries);
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: K3 set answer of report #{_reqReport}: head steps code did after that report passed over ({c.Skip}{(c.Reduced != null ? ", one gather reduced" : "")}): {w}");
            AddEventRecord(EventRecord.CraftK3Credited(_reqReport, c.Entries, S.Plan.KeepsSource), force: true);
            return c;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K3 set credit failed (the answer as given)", e); return new K3Credit(); }
    }

    // 공용 답 (dev-54) A2: the raw material in my bag that I hold for others (AIShare.OwedCount, read only; the public API does not catch)
    private static int K3Owed(string item)
    {
        try { return Math.Max(0, AIShare.OwedCount(item)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K3 owed count failed (0)", e); return 0; }
    }

    private static int BagCount(World server, Entity player, string item)
        => Enum.TryParse(item ?? "", out ObjectID id) && AIBody.InventoryCounts(server, player).TryGetValue(id, out int n) ? n : 0;

    // ---- the facts of the blocked step
    private static K3Facts K3Collect(World server, Entity player, PlanStep st, string why, string source)
    {
        var f = new K3Facts { Step = st.Text, StepNo = S.Plan.Index + 1, PlanCount = S.Plan.Count, Why = Trim(why, 200), Source = source, Round = S.K3.Round(st), Gathered = S.K3.Gathered(st) };
        var plan = S.Plan.Steps(); int i = plan.IndexOf(st);
        PlanWorld w = null;
        if (i >= 0)
        {
            PlanFillResult fill;
            using (var materialPlans = new AITunnel.MaterialPlans())
            {
                var rest = PlanFrom(server, player, i, ref w, materialPlans);
                fill = AIPlanMaterials.Fill(rest, w);
            }
            f.Short = K3Short.Of(fill, st, it => w.Smelt(it, null), it => w.BagMaterial.TryGetValue(it, out int n) ? n : 0, K3Owed);   // 공용 답 A2: what I owe is not mine
        }
        var o = AIObservation.Take(server, player, false);
        f.Hp = o.health; f.HpMax = o.maxHealth; f.Enemies = o.enemies.Count;
        foreach (var kv in AIBody.InventoryCounts(server, player)) if (kv.Value > 0 && AIMiningData.IsMiningItem(kv.Key)) { f.Pick = kv.Key.ToString(); break; }
        var t = f.Target;
        if (t == null) return f;
        // 검수 S1: only the shared stock the walk could not count (it already counted the chests beside the station, the known chests and the outputs)
        try
        {
            f.SharedItemAll = AIShare.Usable(t.Item).UsableWithComing; f.SharedItem = K3Share.Extra(w, t.Item, f.SharedItemAll);
            if (t.Smelted) { f.SharedRawAll = AIShare.Usable(t.Raw).UsableWithComing; f.SharedRaw = K3Share.Extra(w, t.Raw, f.SharedRawAll); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: K3 shared count failed (0)", e); }
        var rawGather = new PlanStep("gather", t.Raw, t.RawNeed);
        f.StartBad = CheckGoal(server, player, rawGather, rawGather.Count);
        if (Enum.TryParse(t.Raw, out ObjectID id))
        {
            float3 me = AIBody.Pos(server, player); double best = double.MaxValue;
            var seen = new List<K3SeenOre>();
            foreach (var (p, ore) in AIMemory.AllOres())
            {
                if (ore.ore != id || !AIVision.CanSee(me, p)) continue;
                double d = math.distance(me.xz, (float2)p);
                seen.Add(new K3SeenOre { X = p.x, Y = p.y, Dist = d });
                if (d < best) { best = d; f.SeenX = p.x; f.SeenY = p.y; }
            }
            if (best < double.MaxValue) f.SeenDist = best;
        }
        return f;
    }
}
