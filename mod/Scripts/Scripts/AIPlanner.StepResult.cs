// AIPlanner — applies step and goal end results in one place (Settle). Core/AIStepResult decides the result (Decide) and
// execution order (SettleSteps); this file records the last result and interval history, advances or holds the plan,
// updates carried host orders, and queues structured result events.
using System;
using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

public static partial class AIPlanner
{
    // where a result's basis is read from (one place)
    internal static IStepBasis Basis = new StepBasisWay(AIWayLayer.Memory.Of);

    // the planner's facts of an end: step k of n of the plan that owns the source, a step code put in (soft, by code), the times, the basis
    internal static StepResult DecideNow(StepEndIn x)
    {
        if (S.Plan.Owns(x.Source))
        {
            var cur = S.Plan.Current;
            x.InPlan = true; x.PlanAt = S.Plan.Index + 1; x.PlanOf = S.Plan.Count;
            x.ByCode = cur != null && S.Plan.ByCode.Contains(cur);
            x.Soft = AIPlanShare.Soft(S.Plan.KindOf(cur));
        }
        x.At = Time.realtimeSinceStartup; x.Unix = UnixNow;
        x.Carried = CarriedIds(x.Source);   // the orders its source follows now (Settle's OrderNote closes them after this)
        var basis = Basis.Of(x);
        x.Basis = basis.Words;
        x.BasisCore = basis.BaseWords;
        x.BasisReason = basis.Reason;
        if (x.FailToken == 0 && x.FromGoal) x.FailToken = AIExperience.CurrentFailToken();
        var lc = AIGoals.LastCleared;
        bool takeCleared = x.Path == StepPath.Orphaned && lc.Result != null && lc.Source == x.Source && ReferenceEquals(LastEnd, lc.Result);
        if (!takeCleared)
        {
            if (x.EndSeq <= 0) x.EndSeq = AITimelineSeq.Next();
            if (x.TimelineSeq <= 0) x.TimelineSeq = x.EndSeq;
        }
        var r = AIStepResult.Decide(x);
        if (takeCleared)
        {
            AIStepResult.TakeCleared(r, lc.Result);
            if (r.EndSeq <= 0) r.EndSeq = AITimelineSeq.Next();
            if (r.TimelineSeq <= 0) r.TimelineSeq = r.EndSeq;
        }
        return r;
    }

    // The one place a result is applied. queue: a report inside Apply waits as the next one (a received plan's step 1, 지킬 것 6).
    internal static void Settle(World server, Entity player, StepResult r, bool queue = false)
    {
        string trigger = r.Trigger ?? "goal_done";
        if (HostStoreGoOn(server, player, trigger, r.Step, r.Source)) return;   // 상자분류정리 K5: a host store done with a share left → the next share
        bool done = r.Outcome == "completed" || r.Path == StepPath.Defer;
        bool ended = done || r.GoesOn;   // not a block for the host instruction it carried, nor for the idle work after a plan's end
        bool inPlan = S.Plan.Owns(r.Source);
        float now = Time.realtimeSinceStartup;
        if (inPlan)
        {
            AIShare.OwedStoreEnded(S.Plan.Current, done);   // K5b N3: a store of another's share into a base chest ended — its watch ends
            if (AIPlanHoldRules.LineEnds(S.HoldLine.text, S.Plan.Current?.Text ?? r.Step, ended)) S.HoldLine = default;   // that step ended: its blocks count from 1 again
            if (r.Path == StepPath.SoftFail) SoftSide(r);
            // the side work of a step that ended well (a soft step that was the last ends the plan as done)
            if (done || r.Path == StepPath.SoftFail && !S.Plan.HasNext) DoneSide(server, player, r, now);
        }
        bool handled = false;
        if (inPlan && r.Holds)
        {
            handled = CodeHandles(server, player, r, trigger, now);
        }
        bool invalidUseRepeatWait = false;
        if (!handled && r.Outcome == "blocked" && AIInventoryRules.IsInvalidUseDetail(r.What)
            && (string.IsNullOrEmpty(r.Source) || !string.Equals(S._invalidUseRepeatSource, r.Source, StringComparison.Ordinal)))
        {
            string curItem = r.Ended?.Item;
            if (string.IsNullOrEmpty(curItem) && inPlan) curItem = S.Plan.Current?.Item;
            if (string.IsNullOrEmpty(curItem) && AIGoals.Goal != null && AIGoals.Goal.item != ObjectID.None) curItem = AIGoals.Goal.item.ToString();
            int curHostSeq = S.HostOrderSeq;
            int curBagFood = SafeBagEdibleCountNow(server, player);
            invalidUseRepeatWait = AIPlanRules.InvalidUseRepeatWait(
                S._invalidUseRepeatItem, S._invalidUseRepeatHostSeq, S._invalidUseRepeatBagFood,
                S._invalidUseRepeatAt, S._invalidUseRepeatCount,
                curItem, curHostSeq, curBagFood, now, AIPlanHoldRules.RepeatWaitSeconds,
                out int nextCount);
            S._invalidUseRepeatItem = curItem;
            S._invalidUseRepeatSource = r.Source;
            S._invalidUseRepeatHostSeq = curHostSeq;
            S._invalidUseRepeatBagFood = curBagFood;
            S._invalidUseRepeatAt = now;
            S._invalidUseRepeatCount = nextCount;
        }
        RunSteps(server, player, r, AIStepResult.SettleSteps(r, inPlan, inPlan && !S.Plan.HasNext, handled), new SettleRun { Trigger = trigger, Done = done, Ended = ended, Queue = queue, RepeatWait = invalidUseRepeatWait, InPlan = inPlan });
    }

    private sealed class SettleRun { public string Trigger; public bool Done, Ended, Queue, RepeatWait, InPlan; }

    // Runs result settlement steps in order.
    private static void RunSteps(World server, Entity player, StepResult r, List<SettleStep> steps, SettleRun c)
    {
        string trigger = c.Trigger; bool done = c.Done, ended = c.Ended, queue = c.Queue;
        float now = Time.realtimeSinceStartup;
        foreach (var step in steps)
        {
            switch (step)
            {
                case SettleStep.RecordLast: RecordLast(r); break;
                case SettleStep.CodeHandled: RecordEndedInInterval(r); return;
                case SettleStep.Hold: HoldNow(server, player, r, now); break;
                case SettleStep.TidyHeld: BagTidyHeld(); break;
                case SettleStep.OrderNote:
                {
                    long prevCauseSeq = S._orderCauseSeq;
                    S._orderCauseSeq = r.TimelineSeq;
                    try { S.Orders.GoalEnded(r.Source, ended, r, OnOrderChanged); }
                    finally { S._orderCauseSeq = prevCauseSeq; }
                    break;
                }
                case SettleStep.EventLine: AddResultEvent(r); break;
                case SettleStep.Report:
                    if (c.RepeatWait)
                    {
                        if (!queue && !Auto && string.IsNullOrEmpty(r.Source)) break;
                        if (_pendingTrigger == null || PlanInbox.Priority(trigger) > PlanInbox.Priority(_pendingTrigger))
                        {
                            _pendingTrigger = trigger;
                            _retryAt = now + AIPlanHoldRules.RepeatWaitSeconds;
                            S._pendingIsReask = false;
                            S._pendingIsBackoff = false;
                            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: repeated invalid-use block ({r.Step}): waiting {AIPlanHoldRules.RepeatWaitSeconds:F0}s before next report ({trigger})");
                        }
                        else
                        {
                            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: repeated invalid-use block ({r.Step}): waiting report ({_pendingTrigger}) kept");
                        }
                        break;
                    }
                    if (queue) { if (_pendingTrigger == null || PlanInbox.Priority(trigger) > PlanInbox.Priority(_pendingTrigger)) { _pendingTrigger = trigger; _retryAt = now; } break; }
                    if (!Auto && string.IsNullOrEmpty(r.Source)) break;   // a real goal ended with auto off: reported only with a source
                    if (S._owedPlanTrigger != null && trigger == S._owedPlanTrigger && _req != null) break;   // owed (실게임3 M1): the answer on the way decides
                    Report(server, player, trigger);
                    break;
                case SettleStep.Advance:
                    if (done && PauseNow(server, player, r, trigger, now)) return;
                    AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{S.Plan.Current?.Text}' {r.Outcome} ({trigger}); next '{S.Plan.Rest()[0].Text}' without a call");
                    S._shareWalkDirty |= r.Path == StepPath.SoftFail || r.Path == StepPath.EmptyPass;
                    S._planNext = true;
                    return;
                case SettleStep.PlanEnd:
                    if (S.Plan.Count > 1) trigger = "plan_done";
                    // a report sent while this plan ran is on the way (실게임3 M1): its answer is not stale for this end, and the plan_done /
                    // goal_done call is owed instead of sent — the answer decides (AIPlanRules.OwedCallGoes)
                    if (HasWaitingRequest && S.Delivery.PlanSource != null && S.Delivery.PlanSource == S.Plan.Source) { S._planEndedSource = S.Plan.Source; S._owedPlanTrigger = trigger; }
                    AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: plan of {S.Plan.Count} steps done{(S._owedPlanTrigger != null ? $" (report #{S.Delivery.ReportId} about it on the way: {trigger} owed, not sent)" : "")}");
                    if (S.Plan.Count > 1) AddEventRecord(EventRecord.PlanAllDone(S.Plan.Count, S.Plan.Source, r.Unix, r.GoalRev, causeSeq: r.TimelineSeq), force: true, preserveGoalRev: true);
                    BagTidyPlanDone(S.Plan.Source);   // 안 쓰는 물건 정리 X2: the end report's tidy_ask mark (가), the plan's stash names end
                    S.Plan.Clear();
                    break;
                case SettleStep.IdleStart:
                    if (c.InPlan && r.Holds) IdleStart(server, player, $"{r.Step}: {r.Word}");
                    else if (AIIdleWork.StartAfterDone(Auto, ended, S.Plan.Active, AIBrain.Goal.IsReal, S.Idle.Active, r.Source)) IdleStart(server, player, $"{r.Step}: 끝남", true);
                    break;
            }
        }
    }

    // A plan step whose aim already holds when it would start (a goto or home where it stands: the Met mark): passed over as
    // done — its check's words are the completion (why_ended); the plan goes on without a call, a last step ends the plan
    private static void StepMet(World server, Entity player, PlanStep st, string words, bool queue)
    {
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}' passed over: already met — {words}");
        Settle(server, player, DecideNow(new StepEndIn { Path = StepPath.Finished, Step = st.Text, Source = S.Plan.Source, GoalDo = st.Do, Detail = words, DoneN = -1, GroundCut = -1, HeldCut = -1, Ended = EndedGoal.Of(st), Shown = StepShown(st) }), queue);
    }

    // A block the code handles itself (no stop, no report): a step done first goes back to its place (제작 Celeris K1), a route step
    // tries the rest with another chest (상자분류정리 K5, twice per original), a K3 gather that lost its goal is passed over
    private static bool CodeHandles(World server, Entity player, StepResult r, string trigger, float now)
    {
        if (r.Path == StepPath.CannotStart) return false;
        if (S.Plan.IsFirst(S.Plan.Current) && K1PutBack(server, player, now, "blocked", K1PutBackKind.StepEnded, trigger: trigger, detail: r.What, orphaned: r.Path == StepPath.Orphaned)) { r.Handling = StepHandling.K1PutBack; return true; }
        if (r.Path == StepPath.Orphaned) return false;
        if (RouteBlocked(server, player, trigger, r.What, r.GoalRev, out bool retriedOtherChest)) { if (retriedOtherChest) r.Handling = StepHandling.RetriedOtherChest; return true; }
        return false;
    }

    // the side work of a step that ended well: the take's wait ends (K1), a put of this plan noted (제련 겹침), a step done first is done,
    // the owed deposit / the tidy at the plan's end (공용생활 큐), the route's rest (상자분류정리 K5)
    private static void DoneSide(World server, Entity player, StepResult r, float now)
    {
        K1TakeDone(now);
        OverlapPutDone(r.Source, r.Step);
        if (S.Plan.IsFirst(S.Plan.Current)) S.Plan.FirstDone();
        ShareAfterDone(server, player, r.Step, r.Source);
        RouteDone(server, player, S.Plan.Current);
    }

    // 재실기 N7: the step took results into the bag no later step uses — the plan waits and asks once
    private static bool PauseNow(World server, Entity player, StepResult r, string trigger, float now)
    {
        string unused = AISmelt.UnusedAfterStep(r.Source, r.Step);
        if (S.SmeltOv.DeferEnd != null) unused = null;
        if (!AIPlanRules.PauseAfterStep(unused, S.Plan.HasNext, UpperAskable(now))) return false;
        var rest = S.Plan.Rest().ConvertAll(x => x.Text);
        S.Plan.Pause(AISmeltRules.PauseNote(unused, rest)); S._pausedAt = now; S._pauseReport = 0;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{S.Plan.Current?.Text}' ended ({trigger}) and took {unused} that no later step uses; next '{rest[0]}' waits for the upper LLM ({AIPlanRules.PauseTrigger})");
        Report(server, player, AIPlanRules.PauseTrigger);
        return true;
    }

    // The plan is held at the blocked step until the answer (AIPlanHold): the n-th block of the same held step's line.
    // A held plan is not walked again (ShareWalkTick), so its walk record must fit the queue it is held with. A step that cannot
    // start right after Advance is held in the same tick, while the record still names the step before: it is walked here once,
    // before Hold, while the plan still runs at the step it is held at (the walk reads the running plan) — the claims stay.
    private static void HoldNow(World server, Entity player, StepResult r, float now)
    {
        string text = S.Plan.Current?.Text ?? r.Step;
        int n = 0;
        if (r.Path == StepPath.Unconfirmed)
        {
            if (S.HoldLine.text != text) S.HoldLine = (text, 0, default);
            r.Nth = 0;
        }
        else
        {
            var ground = AIAreaVerdict.Sign(r);
            n = S.HoldLine.text == text ? S.HoldLine.n + 1 : 1;
            if (n >= 2 && r.Path == StepPath.AreaEnd && !string.IsNullOrEmpty(ground.tiles) && ground.tiles == S.HoldLine.ground.tiles)
                r.Change = ground.layers == S.HoldLine.ground.layers ? "땅이 지난 막힘 때와 같음" : "땅이 지난 막힘 때와 달라짐";
            S.HoldLine = (text, n, ground); r.Nth = n;
        }
        r.PlanHeldApplied = true;
        r.HeldTimelineSeq = AITimelineSeq.Next();
        r.HeldUnix = UnixNow;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: held at step {S.Plan.Index + 1}/{S.Plan.Count} '{text}' (nth {n}); the rest waits for the answer ({S.Plan.Rest().Count} steps)");
        if (!S.Plan.WalkFits(AIShare.MyWalk)) PublishShareWalk(server, player);
        S.Plan.Hold(r, now);
        UpdateEndedInIntervalAfterHold(r);
        S._planNext = false;
    }

    // Stops idle work, resets C5 usage for the held step, and schedules resume on the next tick.
    private static void ResumeHeldNow(World server, Entity player, float now, string by)
    {
        var held = S.Plan.HeldStep;
        if (S.Idle.Active) S.Idle.Stop("붙잡힌 단계를 다시 함");
        S._c5Used.Remove(held);
        S.Plan.ResumeHeld();
        S._planNext = true;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: resumes held step {S.Plan.Index + 1}/{S.Plan.Count} '{held?.Text}' (next tick; {by})");
    }

    // Resumes a delayed keep when due, unless another real goal is running or a finished answer awaits processing.
    private static void HeldResumeTick(World server, Entity player, float now)
    {
        if (!S.Plan.HeldResumeDue(now)) return;
        if (AIBrain.Goal.IsReal) return;
        if (S.Delivery != null && !S.Delivery.Held && S.Delivery.Req != null && S.Delivery.Req.isDone) return;
        ResumeHeldNow(server, player, now, "the keep's wait ended");
    }

    // A keep / ask answer to a held plan (an answer to a report sent before it was held does not count: Stay).
    // Never a start or a report inside Apply: again and accept move on at the next tick (StartNextStep).
    private static HeldAnswerOutcome HeldAnswer(World server, Entity player, float now, string decision, PlanAnswer an)
    {
        var act = AIPlanHoldRules.OnAnswer(decision, an != null && an.HasStep, an != null && an.StepStop, AIPlanHoldRules.Seen(_reqReport, S.Plan.Held.FirstReport));
        if (act == AIPlanHoldRules.HeldAct.Stay) return HeldAnswerOutcome.NotHandled;   // the held plan stays; a step of the answer goes as before (refused: no step now)
        var held = S.Plan.HeldStep;
        if (act == AIPlanHoldRules.HeldAct.RejectCount) { NoteRejected(AIPlanHoldRules.CountRefused); return HeldAnswerOutcome.Rejected; }
        if (AIBrain.Goal.IsReal) { NoteRejected(AIPlanHoldRules.OtherGoalRefused(AIBrain.Goal.Text)); return HeldAnswerOutcome.Rejected; }
        if (act == AIPlanHoldRules.HeldAct.Resume)
        {
            // a step blocked again and again: it stays held (the idle work goes on) and starts again later (HeldResumeTick)
            if (S.Plan.KeepWaits(now))
            {
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: keep on held step '{held?.Text}' (block {S.Plan.Held.Result?.Nth ?? 0}) waits {S.Plan.Held.ResumeAt - now:F1}s, until {AIPlanHoldRules.RepeatWaitSeconds:F0}s after its last block (report #{_reqReport})");
                return HeldAnswerOutcome.Resumed;
            }
            ResumeHeldNow(server, player, now, $"report #{_reqReport}");
            return HeldAnswerOutcome.Resumed;
        }
        if (S.Idle.Active) S.Idle.Stop("붙잡힌 단계를 받아들임");
        var res = S.Plan.Held.Result; string src = S.Plan.Held.Source;
        if (res != null)
        {
            res.AcceptedBy = _reqReport;
            res.AcceptedByTimelineSeq = AITimelineSeq.Next();
            RecordEndedInInterval(res);
        }
        S.HoldLine = default;
        if (!S.Plan.AcceptHeld())
        {
            // the held step was the last: the plan closes by this answer, no call
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: accepts held step '{held?.Text}' (report #{_reqReport}); plan closed by acceptance (no plan_done)");
            BagTidyPlanDone(src);
            IdleStart(server, player, $"{held?.Text}: 받아들임", true, endReport: false);   // no end report goes (the IDLE line says so)
            return HeldAnswerOutcome.AcceptedClosed;
        }
        S._planNext = true;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: accepts held step {S.Plan.Index + 1}/{S.Plan.Count} '{held?.Text}' (report #{_reqReport}); next '{S.Plan.Rest()[0].Text}' on the next tick");
        return HeldAnswerOutcome.AcceptedNext;
    }

    // a Settled result is the last end (the report's goal / last_ended / why_ended)
    private static void RecordLast(StepResult r)
    {
        LastEnd = r;
        RecordEndedInInterval(r);
        string handling = AIStepResult.HandlingWord(r.Handling);
        AIPlayerSpikeMod.Log($"STEP-RESULT {AIAgent.Cur.Name}: {(r.InPlan ? $"{r.PlanAt}/{r.PlanOf} " : "")}'{r.Step}' {r.Outcome}{(r.DoneM >= 0 ? $" (된 칸 {r.DoneN}/{r.DoneM})" : "")}{(r.Cls != "" ? " cls=" + r.Cls : "")} trigger={r.Trigger ?? "-"}{(handling != "" ? " handling=" + handling : "")}{(r.By != EndBy.None ? $" (the Cleared end by={r.By} → {r.Path})" : "")}");
    }

    private const int SuppressedEndSeqMax = 32;

    private static void RecordSuppressedEndSeq(long endSeq)
    {
        if (endSeq <= 0 || S.SuppressedEndSeqs.Contains(endSeq)) return;
        S.SuppressedEndSeqs.Add(endSeq);
        while (S.SuppressedEndSeqs.Count > SuppressedEndSeqMax) S.SuppressedEndSeqs.RemoveAt(0);
    }

    private static void UpdateEndedInIntervalAfterHold(StepResult r)
    {
        if (r == null) return;
        var copy = r.Copy();
        if (copy.EndSeq > 0)
        {
            for (int i = S.EndedInInterval.Count - 1; i >= 0; i--)
            {
                if (S.EndedInInterval[i] != null && S.EndedInInterval[i].EndSeq == copy.EndSeq)
                {
                    S.EndedInInterval[i] = copy;
                    return;
                }
            }
        }
        if (copy.TimelineSeq <= 0 || copy.TimelineSeq > S.LastAnsweredTimelineSeq)
            S.EndedInInterval.Add(copy);
    }

    private static void RecordEndedInInterval(StepResult r)
    {
        if (r == null) return;
        var copy = r.Copy();
        if (copy.EndSeq > 0)
        {
            for (int i = S.EndedInInterval.Count - 1; i >= 0; i--)
            {
                if (S.EndedInInterval[i] != null && S.EndedInInterval[i].EndSeq == copy.EndSeq)
                {
                    S.EndedInInterval[i] = copy;
                    return;
                }
            }
        }
        S.EndedInInterval.Add(copy);
    }

    internal static StepResult NoteCleared(AIGoal g, string outcome, EndBy by, string why, float at, bool sameAgain = false, int[] ordersBefore = null, bool byAnswer = false, int goalRev = 0, long endSeq = 0, long timelineSeq = 0, long causeSeq = 0, bool countChanged = false)
    {
        if (g == null || !g.IsReal) return null;
        long resolvedEndSeq = endSeq > 0 ? endSeq : AITimelineSeq.Next();
        long resolvedTimelineSeq = timelineSeq > 0 ? timelineSeq : resolvedEndSeq;
        var r = AIStepResult.Cleared(outcome, by, why, string.IsNullOrEmpty(g.stepText) ? g.Text : g.stepText, g.source, at, UnixNow, AIStepResult.OrdersOf(g.hostOrders, CarriedIds(g.source), ordersBefore), goalRev, resolvedEndSeq, resolvedTimelineSeq, causeSeq, countChanged);
        r.SameAgain = sameAgain; r.Ended = EndedOf(g);
        if (r.Outcome == "blocked") r.FailToken = AIExperience.CurrentFailToken();
        if (byAnswer && LastAnswer != null) { r.Answer = LastAnswer.Report; r.AnswerWhy = LastAnswer.Why; }
        LastEnd = r;
        RecordEndedInInterval(r);
        if (r.SameAgain && r.By == EndBy.Replace && r.Answer > 0 && !r.CountChanged && r.EndSeq > 0)
            RecordSuppressedEndSeq(r.EndSeq);
        AIPlayerSpikeMod.Log($"STEP-RESULT {AIAgent.Cur.Name}: '{r.Shown}' {r.Outcome} path=Cleared by={by}");
        return r;
    }

    // the values of a goal as it ends (StepResult.Ended: AIGoals.EndIn, NoteCleared); the bridge reads them as body goal_facts.last
    internal static EndedGoal EndedOf(AIGoal g)
        => g == null || !g.IsReal ? null : new EndedGoal { Do = AIGoalKinds.Of(g.kind)?.WireName ?? "", Item = g.item == ObjectID.None ? "" : g.item.ToString(), Mode = g.mode ?? "", Where = g.where ?? "", Slot = g.slot, Slots = g.slots != null ? (int[])g.slots.Clone() : null, All = g.all };

    // a goal source an answer's set gives (the set branch of the answer apply: "llm:<member>#<report>"), of the answer last_decision holds
    internal static bool IsAnswerSource(string source) => LastAnswer != null && source == $"llm:{AIAgent.Cur.Id}#{LastAnswer.Report}";

    // the ids of the host orders a goal source follows now (an end's orders; /ai stop reads them before Disable closes them)
    internal static int[] CarriedIds(string source) => S.Orders.Carried(source).ConvertAll(o => o.Id).ToArray();

    // a plan step's words as the report shows them (plan.now / next): its text and the code's mark. plan.now's 'done first' mark
    // (AIPlanQueue.FirstMarkOf) is left out: it says what the running plan does next, not what the step is, and an end shows these words
    internal static string StepShown(PlanStep st) => st == null ? "" : st.Text + AIPlanCode.ReportMark(S.Plan.KindOf(st));
    // the words of a goal set with this source: the plan's step now when the plan owns it (ApplyStepExtras sets the step it started)
    internal static string StepTextOf(string source) => S.Plan.Owns(source) && S.Plan.Current != null ? StepShown(S.Plan.Current) : "";

    // Structured step result event: removes matching goal-condition observations from both Pending and InFlight,
    // then appends an immutable EventKind.StepResult record.
    private static void AddResultEvent(StepResult r)
    {
        if (r == null) return;
        int removed = S.Events.RemovePendingAndInFlight(ev => AIReportEvents.GoalConditionMatchesResult(ev, r));
        if (removed > 0) AIPlayerSpikeMod.Log($"PLANNER: dropped {removed} goal-condition obs matching result '{r.Shown}' (goalRev={r.GoalRev})");
        AddEventRecord(EventRecord.FromStepResult(r), force: true, preserveGoalRev: true);
    }

    // Structured order state-change event carrying the order transition, answer report, and causal sequence.
    private static void AddOrderEvent(HostOrder o, string why, string wasSource)
    {
        AddEventRecord(EventRecord.FromOrderChanged(o, why, wasSource, UnixNow, AIBrain.GoalRevision, causeSeq: S._orderCauseSeq), force: true);
    }
}
