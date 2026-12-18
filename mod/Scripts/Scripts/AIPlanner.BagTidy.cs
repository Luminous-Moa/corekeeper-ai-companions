// AIPlanner — 안 쓰는 물건 정리 (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 묶음 ① X2 · X2b): the planner's side of the bag tidy the LLM
// names — the host's stop HostHeld (set by a hold / keep answering the host's words, released only where a movement really starts),
// the 정리 전용 대기 ⑥ (opened after a hold (Stop) / keep / ask that is not the host's, closed by what 2-9 lists), the end mark of a plan
// whose end report carries tidy_ask ('(가) 참'), the stash ledger's life (the plan's end, expiry). The rules are Core (AITidyWait.cs,
// AIBagStash.cs); everything here runs only with AITestSwitches.ChestSortActive — off, no state is made or read and no line is written.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    // 2-5 · 2-9: a report on the way or a trigger waiting — no tidy starts (T3, ⑥, ②)
    internal static bool ReportBusy => AITidyWaitRules.Busy(_req != null, _pendingTrigger != null);
    internal static bool TidyWaitOpen => AITestSwitches.ChestSortActive && S.TidyWait.Active;
    internal static bool HostHoldOpen => AITestSwitches.ChestSortActive && S.HostHeld || AITestControl.Held;

    // ---- HostHeld (2-9, 개정 3.4: 이대로 구현)
    // released only where a movement really starts: set taken, /ai goal, a real goal (AIGoals.SetGoal), the idle work, /ai stop, a reset
    internal static void HostHeldRelease(string why)
    {
        if (!AITestSwitches.ChestSortActive || !S.HostHeld) return;
        S.HostHeld = false;
        AIPlayerSpikeMod.Log($"TIDYWAIT {AIAgent.Cur.Name}: the host's stop released ({why})");
    }
    private static void HostHeldSet(string why)
    {
        if (S.HostHeld) return;
        S.HostHeld = true;
        AIPlayerSpikeMod.Log($"TIDYWAIT {AIAgent.Cur.Name}: the host's stop set ({why}, report #{_reqReport} {_reqTrigger}) — no 정리 전용 대기 until a movement starts");
    }
    // 고침 1: the planner's last looks (the ledger's expiry every 5 s, the open wait's close conditions every second) — not in the W check list's
    // state (검수 하-5: they changed every second in the captured BagStash / TidyWait)
    private static readonly Dictionary<string, float[]> _bagLooks = new Dictionary<string, float[]>(StringComparer.Ordinal);
    private static float[] BagLooks { get { string n = AIAgent.Cur.Name ?? ""; if (!_bagLooks.TryGetValue(n, out var l)) _bagLooks[n] = l = new[] { -100f, -100f }; return l; } }

    // ---- ⑥ 정리 전용 대기
    private static void TidyWaitClose(string why)
    {
        if (!AITestSwitches.ChestSortActive) return;
        if (S.TidyWait.Close(why)) AIPlayerSpikeMod.Log($"TIDYWAIT close {AIAgent.Cur.Name} ({why})");
    }
    // after a hold / keep / ask answer was applied (Apply): the host's stop (set 1 · 2), then the wait opens if 2-9's five hold
    private static void BagTidyAfterAnswer(World server, Entity player, float now, string decision, bool holdStop)
    {
        if (!AITestSwitches.ChestSortActive) return;
        try
        {
            bool host = AIPlanRules.IsHostTrigger(_reqTrigger);
            // 고침 1 (검수 상-1): the order of AITidyWaitRules.After — the host's stop set, the store walk ⑥ runs stopped where it is, then ⑥ closed
            var step = AITidyWaitRules.After(decision, host, holdStop, S.Plan.Active, AIGoals.Goal.IsReal, S.Idle.Active, S.TidyWait);
            if (step.SetHeld) HostHeldSet(decision);
            if (step.StopBody) AIBody.Stop(server, player, now, "호스트가 멈춤(정리 전용 대기 닫음)", true);
            if (step.Close != null) TidyWaitClose(step.Close);
            if (!step.TryOpen) return;
            float3 p = AIBody.Pos(server, player);
            bool inMain = AIShare.InMainBase(p.x, p.z);
            bool hasPut = inMain && !HostHoldOpen && AIShare.TidyIdleRows(server, player, true).Count > 0;
            if (!AITidyWaitRules.OpenNow(inMain, AIBrain.InCombatNow, S.Plan.Active, AIGoals.Goal.IsReal, S.Idle.Active, host, decision, holdStop, HostHoldOpen, hasPut)) return;
            S.TidyWait.Open(decision, $"report #{_reqReport} {_reqTrigger} {decision}", now, AIVitals.Downs);
            AIQuickStack.NewRound();   // this wait may run its one quick stack round
            BagLooks[1] = now;
            AIPlayerSpikeMod.Log($"TIDYWAIT open ({decision}) {AIAgent.Cur.Name}: report #{_reqReport} {_reqTrigger}");
            AIBrain.TidyWaitWake();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the bag tidy after an answer failed", e); }
    }
    // every tick: the ledger's expiry; the open wait looked at once a second (2-9 닫는 때, 'every look') and woken when it
    // has something to put and nothing runs
    private static void BagTidyTick(World server, Entity player, float now)
    {
        if (!AITestSwitches.ChestSortActive) return;
        try
        {
            var looks = BagLooks;
            if (now - looks[0] >= 5f) { looks[0] = now; S.BagStash.Carry(S.Plan.KeepsSource, now); S.BagStash.Expire(now); }   // 가방 남김 D5: an ended / stopped / failed plan's names carried
            var tw = S.TidyWait;
            if (!tw.Active || now - looks[1] < 1f) return;
            looks[1] = now;
            float3 p = AIBody.Pos(server, player);
            bool inMain = AIShare.InMainBase(p.x, p.z);
            bool hasPut = inMain && AIShare.TidyIdleRows(server, player, true).Count > 0;
            bool quickStack = AIQuickStack.BusyNow;   // a quick stack round keeps ⑥ open and holds its wake until the round ends (AIQuickStack wakes it then)
            string why = AITidyWaitRules.CloseWhy(tw, now, AIQuickStackRules.KeepsWait(hasPut, quickStack), S.Plan.Active, AIGoals.Goal.IsReal, S.Idle.Active, inMain, AIBrain.InCombatNow, HostHoldOpen, AIVitals.Downs);
            if (why != null) { if (why == "호스트가 멈춤" && tw.Running) AIBody.Stop(server, player, now, "호스트가 멈춤(정리 전용 대기 닫음)", true); TidyWaitClose(why); return; }
            if (AIQuickStackRules.WakeWait(hasPut, quickStack, tw.Running, ReportBusy, AIBrain.TidyWaitInCharge)) AIBrain.TidyWaitWake();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the bag tidy tick failed", e); }
    }

    // ---- the idle work starts (IdleStart): the host's stop is released (a movement), ⑥ closes, T3 keeps the stopped plan's rest
    private static void BagTidyIdleStart()
    {
        if (!AITestSwitches.ChestSortActive) return;
        HostHeldRelease("idle");
        TidyWaitClose("대기 작업이 열림");
        AIQuickStack.NewRound();   // this idle work may run its one quick stack round
        if (!S.Plan.IsHeld) AIShare.TidyIdleStart(S.Plan.StoppedSource, S.Plan.StoppedAt, S.Plan.StoppedRest, S.Plan.StoppedDone?.FindAll(x => S.Plan.KindOf(x) != AIPlanCode.Refill));   // crossfill 검수: the block refill no take of the plan; a held plan's T3 was filled when it was held
    }

    // a plan held at its blocked step (AIPlanner.StepResult HoldNow): T3 keeps the held step and the rest (whatever runs meanwhile: the
    // idle work, the K3 gather) — filled once here, not by the idle work's start
    private static void BagTidyHeld()
    {
        if (!AITestSwitches.ChestSortActive || !S.Plan.IsHeld) return;
        AIShare.TidyIdleStart(S.Plan.Held.Source, S.Plan.HeldStep, S.Plan.HeldRest(), S.Plan.HeldDone().FindAll(x => S.Plan.KindOf(x) != AIPlanCode.Refill));
    }

    // ---- the plan's end (2-9 계기 (가)): T1's condition held at the main base (put or not) — noted for the plan; the done branch then marks
    // the end report (plan_done / goal_done) when the plan was the LLM's own. The plan's end also ends its stash names (U1)
    private static void BagTidyT1Held()
    {
        if (!AITestSwitches.ChestSortActive) return;
        S.BagStash.T1Plan = S.Plan.Source ?? "";
    }
    private static void BagTidyPlanDone(string source)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagStash;
        led.EndAsk = AITidyWaitRules.EndAsk(led.T1Plan != "" && led.T1Plan == (source ?? ""), AIPlanRules.IsHostTrigger(S.PlanTrigger));
        led.T1Plan = "";
        led.PlanEnded(source, Time.realtimeSinceStartup);   // 가방 남김 D5: carried (unbound, 60 min), not dropped
        if (led.EndAsk) AIPlayerSpikeMod.Log($"BAGTIDY {AIAgent.Cur.Name}: the plan's end report carries tidy_ask ({source})");
    }


    // ---------------------------------------------------------------- X2b: the report and the answer (design 2-4 · 2-8 · 4-2 · 4-3)
    // Captures tidy_ask, tidy_put, and stash_kept rows and throttle state for the current report (top level, after lost_on_down).
    internal static BagTidyDraft BagTidyGather(World server, Entity player, string trigger, int reportId)
    {
        if (!AITestSwitches.ChestSortActive) return null;
        try
        {
            var led = S.BagStash; float now = Time.realtimeSinceStartup;
            string kind = led.TakeAsk(trigger, S.Idle.Active || S.TidyWait.Active || S.HeldWatch && !S.Plan.Active && !AIGoals.Goal.IsReal);
            bool ga = kind == "가", na = kind == "나", retry = kind == "retry";
            float3 p = AIBody.Pos(server, player); bool inMain = AIShare.InMainBase(p.x, p.z);
            bool asker = UnusedAsker(inMain, inMain && !HostHoldOpen && kind != null);
            using var materialPlans = inMain ? new AITunnel.MaterialPlans() : null;
            List<AIBagTidy.Row> bag = null, soon = null, put = inMain ? new List<AIBagTidy.Row>() : null;
            if (inMain) AIShare.TidyAskRows(server, player, S.Plan.Active ? S.Plan.Source : "", out bag, out soon, put, materialPlans);
            string psig = put != null && put.Count > 0 ? AIBagTidy.Sig(put) : null;
            List<AIBagTidy.KeptRow> keptRows = null;
            string ksig = "";
            if (inMain)
            {
                var have = new HashSet<string>(StringComparer.Ordinal);
                foreach (var kv in AIBody.InventoryCounts(server, player)) if (kv.Value > 0) have.Add(kv.Key.ToString());
                keptRows = led.KeptRows(have.Contains, now, out ksig);
                if (keptRows.Count == 0) led.KeptEmpty();
            }
            IReadOnlyList<AIBagTidy.KeptRow> TakeKept()
            {
                if (keptRows == null || keptRows.Count == 0) return BagTidyDraft.CopyKept(null);
                led.KeptTold(reportId, ksig);
                return BagTidyDraft.CopyKept(keptRows);
            }
            if (inMain && !HostHoldOpen && kind != null)
            {
                string sig = AIBagTidy.Sig(bag);
                bool showBag = bag.Count > 0 && (retry || led.BagShows(sig, now)), showSoon = soon.Count > 0;
                var gear = UnusedGearGather(server, player, reportId, trigger, retry, asker, now);
                int gearCount = gear != null ? gear.KindOrder.Count : 0;
                if (showBag || showSoon || gearCount > 0)
                {
                    led.Asked(reportId, showBag ? sig : null, showSoon ? soon.ConvertAll(x => x.Item) : null, showBag ? bag.Count : 0, now, trigger);
                    AIPlayerSpikeMod.Log($"BAGTIDY {AIAgent.Cur.Name}: report #{reportId} {trigger} carries tidy_ask{(ga ? " (가)" : na ? " (나)" : " (retry)")}: bag {(showBag ? bag.Count : 0)}, soon {(showSoon ? soon.Count : 0)}{(gearCount > 0 ? $", gear {gearCount} lines" : "")}");
                    if (psig != null) { AIShare.PutRowsTo(server, player, put, materialPlans); led.PutTold(reportId, psig, now); }
                    return new BagTidyDraft
                    {
                        HasTidyAsk = true,
                        ShowBag = showBag,
                        BagRows = showBag ? BagTidyDraft.CopyRows(bag) : BagTidyDraft.CopyRows(null),
                        ShowSoon = showSoon,
                        SoonRows = showSoon ? BagTidyDraft.CopyRows(soon) : BagTidyDraft.CopyRows(null),
                        PutRows = BagTidyDraft.CopyRows(put),
                        KeptRows = TakeKept(),
                        UnusedGear = gear,
                    };
                }
            }
            bool putDue = psig != null && led.PutShows(psig, trigger == "host_said", now);
            if (!putDue)
            {
                if (keptRows == null || keptRows.Count == 0 || !led.KeptAlone(ksig, trigger == "host_said")) return null;
                AIPlayerSpikeMod.Log($"BAGTIDY {AIAgent.Cur.Name}: report #{reportId} {trigger} carries stash_kept ({ksig})");
                return new BagTidyDraft { Fallback = BagTidyFallbackKind.KeptOnly, KeptRows = TakeKept() };
            }
            AIShare.PutRowsTo(server, player, put, materialPlans);
            led.PutTold(reportId, psig, now);
            AIPlayerSpikeMod.Log($"BAGTIDY {AIAgent.Cur.Name}: report #{reportId} {trigger} carries tidy_put ({put.Count})");
            return new BagTidyDraft { Fallback = BagTidyFallbackKind.PutAndKept, PutRows = BagTidyDraft.CopyRows(put), KeptRows = TakeKept() };
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: tidy_ask failed (none in this report)", e); return null; }
    }

    // the answer's "stash" (Apply, beside the valuable kinds — 4-3): taken by its plan (set: at the set's taking, BagTidySetTaken), added
    // to the running plan (keep / ask) or unbound (hold, or nothing runs); a gear name, a bad value, the 31st on are refused (an event). A
    // stale-twice answer (TalkOnly) drops it and puts the report's lines back; a set refused whole drops it (an event) but its report's
    // soon items are foretold (the LLM saw them)
    private static void BagTidyStash(World server, Entity player, PlanAnswer an, string decision, bool talkOnly, bool refusedAll)
    {
        if (!AITestSwitches.ChestSortActive) return;
        UnusedGearPending(an, talkOnly);
        try
        {
            var led = S.BagStash; float now = Time.realtimeSinceStartup; bool mine = led.AskReport == _reqReport;
            led.PendingSet = null;
            bool given = an != null && (an.Stash != null && an.Stash.Count > 0 || an.StashBad != null && an.StashBad.Count > 0);
            if (talkOnly)
            {
                if (given) AIPlayerSpikeMod.Log($"BAGTIDY {AIAgent.Cur.Name}: report #{_reqReport} stash dropped (stale twice)");
                if (mine) { AskLog(led, "dropped"); led.AskDropped(); }
                if (led.PutReport == _reqReport) led.PutDropped();   // 재검수 3: the put row told again
                if (led.KeptReport == _reqReport) led.KeptDropped();   // 재검수 5: the stash_kept line too
                return;
            }
            if (refusedAll)
            {
                if (given) AddEventRecord(EventRecord.StorageStashPlanRefused(_reqReport), force: true);
                if (mine) { AskLog(led, given ? "yes" : "no"); led.AskTaken(given, now); }
                return;
            }
            var taken = new Dictionary<string, int>(StringComparer.Ordinal); var refused = new List<StashRefusal>();
            if (an?.StashBad != null) foreach (var b in an.StashBad) refused.Add(new StashRefusal(b, StashRefuseKind.BadForm));
            if (an?.Stash != null)
            {
                var keys = new List<string>(an.Stash.Keys); keys.Sort(string.CompareOrdinal);
                foreach (var k in keys)
                {
                    if (taken.Count >= AIPlanProtocol.StashMax) { refused.Add(new StashRefusal(k, StashRefuseKind.OverAnswerMax, AIPlanProtocol.StashMax)); continue; }
                    if (Enum.TryParse(k, out ObjectID id) && id != ObjectID.None && AIShare.KindOn(server, id) == ShareKind.Tool) { refused.Add(new StashRefusal(k, StashRefuseKind.Gear)); continue; }
                    taken[k] = an.Stash[k];
                }
            }
            if (decision == "set") led.PendingSet = taken;
            // 재검수 6 사소-B: carry by the plan really running first (a Refuse hold keeps it) — the unbound add itself carries nothing
            else if (taken.Count > 0) { led.Carry(S.Plan.KeepsSource, now); var over = led.Add(decision == "hold" || !S.Plan.Keeps ? "" : S.Plan.KeepsSource ?? "", taken, $"{decision} #{_reqReport}", now, AIShare.TidyIdleSource); foreach (var o in over) refused.Add(new StashRefusal(o, StashRefuseKind.OverLedgerMax, AIBagStash.MaxItems)); }
            var words = new List<(string item, int keep)>(); foreach (var kv in taken) words.Add((kv.Key, kv.Value));
            string ev = AIBagTidy.StashEvent(words, refused);
            if (ev != null) { AddEventRecord(EventRecord.StorageStashApplied(_reqReport, words, refused), force: true); AIPlayerSpikeMod.Log($"BAGTIDY {AIAgent.Cur.Name}: report #{_reqReport} {decision} {ev}"); }
            if (mine && decision != "set") { AskLog(led, taken.Count > 0 ? "yes" : "no"); led.AskTaken(taken.Count > 0, now); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the answer's stash failed", e); }
    }
    // a set taken (beside the host's stop release): its stash is the new plan's (an empty one clears the names, U1); its report's soon
    // items are foretold now (① uses them); ① then clears them (FrontPending)
    private static void BagTidySetTaken(string src)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagStash; float now = Time.realtimeSinceStartup;
        var taken = led.PendingSet; led.PendingSet = null;
        led.Set(src, taken, $"set #{_reqReport}", now);
        if (led.AskReport == _reqReport) { AskLog(led, taken != null && taken.Count > 0 ? "yes" : "no"); led.AskTaken(taken != null && taken.Count > 0, now); }
        led.FrontPending = true;
    }
    // 고침 1 (검수 하-2): a set answer whose every step was a put done already stays a keep (smelt overlap) — its stash joins the running plan's
    // names and its report's soon items are foretold, as a keep's; the host's stop and ⑥ are left as they are (no movement starts)
    private static void BagTidyOverlapKeep()
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagStash; float now = Time.realtimeSinceStartup;
        var taken = led.PendingSet; led.PendingSet = null;
        if (taken != null && taken.Count > 0) led.Carry(S.Plan.KeepsSource, now);   // 재검수 6 사소-B
        if (taken != null && taken.Count > 0) led.Add(S.Plan.Keeps ? S.Plan.KeepsSource ?? "" : "", taken, $"keep(overlap) #{_reqReport}", now, AIShare.TidyIdleSource);
        if (led.AskReport == _reqReport) { AskLog(led, taken != null && taken.Count > 0 ? "yes" : "no"); led.AskTaken(taken != null && taken.Count > 0, now); }
    }
    // 6c (M5): one line per report that carried bag / soon — whether a stash came
    private static void AskLog(AIBagStash led, string answered) { if (led.AskBag > 0 || led.AskSoonN > 0) AIPlayerSpikeMod.Log($"BAGTIDY-ASK #{led.AskReport} bag={led.AskBag} soon={led.AskSoonN} answered={answered}"); }   // 묶음 ② X6: a report with gear lines only is not a bag ask (UNUSED-ASK)

    // Restores unaccepted tidy_ask/tidy_put/stash_kept throttle state when a report's answer ends without being taken.
    private static void BagTidyAnswerEnd(int report) => BagTidyAnswerEnd(report, S._ansTaken);
    // 고침 1 (검수 하-1): also where a report on the way is cut (/ai stop, the test hold, /ai upper off): not taken
    private static void BagTidyAnswerEnd(int report, bool taken)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagStash;
        UnusedAnswerEnd(report, taken);
        // 고침 2 (하-6): the same trigger re-sent only when the answer's end queued that very trigger again (409, KeepForRetry, Down — the error
        // paths); a dropped answer queues retry (or nothing): its lines go only with a retry report
        if (led.AskReport == report) { AskLog(led, "dropped"); led.AskDropped(taken == false && _pendingTrigger != null && _pendingTrigger == led.AskTrigger); }
        if (led.PutReport == report) { if (!taken) led.PutDropped(); else led.PutReport = -1; }
        if (led.KeptReport == report) { if (!taken) led.KeptDropped(); else led.KeptReport = -1; }   // 재검수 5: so is the stash_kept line
        led.PendingSet = null;
        if (led.FrontPending) { led.FrontPending = false; led.ClearForetold(); }
    }

    // M5 (7-3): a step that cannot start for want of an item the tidy put in within the hour — one line (the 실기 count)
    private static void BagTidyMissing(PlanStep st, string bad)
    {
        if (!AITestSwitches.ChestSortActive || st == null || string.IsNullOrEmpty(st.Item) || bad == null || bad.IndexOf("가방에 없", StringComparison.Ordinal) < 0) return;
        var led = S.BagStash; float now = Time.realtimeSinceStartup;
        if (led.Puts.TryGetValue(st.Item, out float at) && now - at <= AIBagStash.MissingSeconds)
            AIPlayerSpikeMod.Log($"BAGTIDY-MISSING {st.Item} tidy=#{(led.PutNo.TryGetValue(st.Item, out int no) ? no : 0)} ({(int)(now - at)}s ago; step '{st.Text}': {Trim(bad, 80)})");
    }
}
