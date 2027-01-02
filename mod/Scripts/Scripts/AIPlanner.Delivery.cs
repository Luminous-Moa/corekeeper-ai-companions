// AIPlanner.Delivery — single InFlightReport delivery capsule, hold/barrier dispatch, and unified settlement lifecycle.
using System;
using System.Collections.Generic;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Networking;

internal enum SettleMode { Accepted, PartialLimitRejected, Lost }

internal sealed class InFlightReport
{
    public UnityWebRequest Req;
    public int ReportId;
    public long BuiltUnix;                // 구간 경계 후보 시각 (UTC Unix, Gather F.Unix)
    public long TimelineSeqAtGather;      // Gather 끝 시점 AITimelineSeq.Current() 스냅숏
    public int Rev, Downs, OrderSeq;
    public int RetreatDownSeqAtGather;
    public string Trigger = "", PlanSource;
    public bool IsReask;
    public bool IsBackoff;
    public AIGoal Goal;
    public float StartAt;
    public CoopNoticeBatch CoopShown;
    public World CoopServer;
    public bool IsDirectChatWakeOrigin;
    public bool ThinkTold;
    public bool Dispatched;               // true only immediately after SendWebRequest() succeeds
    // 보류 창 (AIRecords.Writer.Barrier)
    public bool Held;
    public long NeedBarrier, HeldAtTicks;
    public string SentLine, SentBody;
    // Gather 시점 정산 스냅숏
    public int ChatSeenBefore;            // Gather 직전 S._chatSeen
    public int ChatSeenTarget;            // Gather 시점 ChatFacts.MaxSeq (= Chat.LastSeq)
    public int ChestHostGenSnapshot;      // Gather 시점 S._chestHostGen
    public int DownGoalGenSnapshot;       // Gather 시점 S.DownGoalGen
    public Dictionary<int, SlotPin> BagShown;   // Gather 시점 내 가방·파우치 칸마다 든 것 (null: 못 읽음)
    public bool BuiltHeld;                // Gather 시점 S.Plan.IsHeld
    public string BuiltHeldSource;        // Gather 시점 S.Plan.Held.Source
    public float BuiltHeldAt;             // Gather 시점 S.Plan.Held.At
    public bool BuiltPaused;              // Gather 시점 S.Plan.Paused != null
    public string BuiltPauseSource;       // Gather 시점 S.Plan.Source
    public int BuiltPauseIndex;           // Gather 시점 S.Plan.Index
    public float BuiltPausedAt;           // Gather 시점 S._pausedAt
    public string MaintOptSigNext;        // Gather 시점 계산한 정비 시그니처 (null: 갱신 없음)
    public bool FarmFixNotesTaken;        // Gather 시점 밭 바닥 고침 메모를 잡았는지
    public bool FirstRepairCarried;       // Gather 시점 first_repair_station 대기 표시를 걸었는지
    public bool HasMainBase;
    public int MainBaseX, MainBaseY, MainBaseMoveVer;
    public bool MarkedHeldFirst;          // DispatchDelivery가 Held.FirstReport를 이 보고 번호로 적었는지
    public bool MarkedPauseReport;        // DispatchDelivery가 S._pauseReport를 이 보고 번호로 적었는지
}

public static partial class AIPlanner
{
    // During FinishAnswer (_inAnswer == true) no request is waiting.
    internal static bool HasWaitingRequest => S.Delivery != null && !S._inAnswer;
    private static UnityWebRequest _req => HasWaitingRequest ? S.Delivery.Req : null;
    public static bool OnTheWay => HasWaitingRequest;
    public static bool ReplanPending => HasWaitingRequest || _pendingTrigger != null;

    // The report JSON is built in AIPlanReport (refactor S4); the planner decides when to send it.
    private static BuiltReport BuildReport(World server, Entity player, string trigger, out int reportId)
        => AIPlanReport.BuildReport(server, player, trigger, out reportId);

    private static void Down(float now, string why, float retryIn, string trigger, bool isReask = false, bool isBackoff = false)
    {
        bool first = S._down == null;
        S._down = why; _retryAt = now + retryIn;
        string want = trigger ?? "retry";
        if (KeepForRetry(want, why))
        {
            _pendingTrigger = want;
            if (_pendingTrigger == want) { S._pendingIsReask = isReask; S._pendingIsBackoff = isBackoff; }
        }
        AIPlayerSpikeMod.LogInfo($"PLANNER: upper LLM unavailable ({why}); auto stays on, asking again in {retryIn:F0}s");
        if (!S._downTold || first) { S._downTold = true; AIPlayerSpikeMod.Reply($"[{AIAgent.Cur.Name}] 위쪽 LLM을 지금 쓸 수 없음({Trim(why, 80)}). {retryIn / 60f:F0}분 뒤 다시 묻습니다. 그동안 목표가 없으면 제자리에서 기다립니다.", ChatKind.Error); }
    }

    // A failed report goes again only while watching, or the host's words up to AIPlanRules.HostTries sends (검수 F2):
    // with no goal, no plan and auto off a failing CLI no longer loops. Chat boundary stays unadvanced until Accepted.
    private static bool KeepForRetry(string trigger, string why)
    {
        bool host = AIPlanRules.IsHostTrigger(trigger);
        if (host) S._hostTries++;
        if (AIPlanRules.MayRetry(Watching, trigger, S._hostTries)) return true;
        AIPlayerSpikeMod.Log($"PLANNER: report '{trigger}' not sent again (not watching{(host ? $", host words tried {S._hostTries}" : "")}): {why}");
        if (host) AIPlayerSpikeMod.Reply($"[{AIAgent.Cur.Name}] 호스트 말에 답하지 못했습니다({Trim(why, 80)}). 다시 말해 주세요.", ChatKind.Error);
        return false;
    }

    // TEST ONLY (AITestControl /ai hold): the report on the way is dropped; its trigger waits and goes after the release.
    internal static void DropRequestForHold(string why)
    {
        var d = S.Delivery;
        if (d == null) return;
        Dropped++;
        // Restore trigger before SettleDelivery so BagTidyAnswerEnd sees _pendingTrigger.
        RestoreTrigger(d.Trigger, d.IsReask, d.IsBackoff);
        SettleDelivery(SettleMode.Lost);
        AIPlayerSpikeMod.Log($"PLANNER: request dropped ({why}); trigger '{_pendingTrigger}' waits for the release");
    }

    // The character stopped (Stage.Stopped): nobody reads its answer any more. The cut connection ends the bridge's call too.
    internal static void DropRequestForStopped()
    {
        if (S.Delivery == null) return;
        Dropped++;
        SettleDelivery(SettleMode.Lost);
        AIPlayerSpikeMod.Log("PLANNER: request dropped (the character stopped)");
    }

    // ---- the bridge while reports wait. A report has no time limit; a bridge that hangs keeps the connection open, so while
    // some member's report has waited ProbeAfter seconds one probe for the whole game asks /v1/health every ProbeEvery seconds.
    // ProbeFailsToCut probes in a row without a reply: every waiting report is cut and ends as "bridge not reachable" (Answer).
    private const float ProbeAfter = 10f, ProbeEvery = 10f;
    private const int ProbeTimeout = 10, ProbeFailsToCut = 2;
    private static UnityWebRequest _probe;
    private static float _probeAt = -ProbeEvery;
    private static int _probeFails;

    // Once per frame for the whole game (AIPlayerSpikeMod.Update), outside any character's scope.
    internal static void BridgeProbeFrame(float now)
    {
        if (!ReportWaits(now, ProbeAfter))
        {
            if (_probe != null) EndProbe();
            _probeAt = -ProbeEvery; _probeFails = 0;
            return;
        }
        if (_probe != null)
        {
            if (!_probe.isDone) return;
            bool silent = _probe.result == UnityWebRequest.Result.ConnectionError;   // any HTTP reply: the bridge is alive
            string err = _probe.error;
            EndProbe();
            _probeFails = silent ? _probeFails + 1 : 0;
            if (silent) AIPlayerSpikeMod.LogInfo($"PLANNER: bridge probe {_probeFails}/{ProbeFailsToCut} without a reply ({err})");
            if (_probeFails >= ProbeFailsToCut) { _probeFails = 0; CutWaitingReports(); return; }
        }
        if (now - _probeAt < ProbeEvery) return;
        _probeAt = now;
        _probe = UnityWebRequest.Get(BridgeUrl + "/v1/health");
        _probe.timeout = ProbeTimeout;
        _probe.SendWebRequest();
    }

    private static void EndProbe()
    {
        try { if (!_probe.isDone) _probe.Abort(); _probe.Dispose(); } catch { }
        _probe = null;
    }

    private static UnityWebRequest WaitingRequestOf(AIAgent a)
    {
        var d = a.Peek<State>(AISlot.Planner)?.Delivery;
        return d != null && d.Dispatched && d.Req != null && !d.Req.isDone ? d.Req : null;
    }

    // Whether some member's report has waited longer than this many seconds.
    private static bool ReportWaits(float now, float longer)
    {
        foreach (var a in AIAgent.All)
            if (WaitingRequestOf(a) != null && now - a.Peek<State>(AISlot.Planner).Delivery.StartAt > longer) return true;
        return false;
    }

    // The aborted requests are done (ConnectionError, no HTTP code): each member's next tick handles its own (Answer).
    private static void CutWaitingReports()
    {
        int n = 0;
        foreach (var a in AIAgent.All)
        {
            var req = WaitingRequestOf(a);
            if (req == null) continue;
            req.Abort(); n++;
        }
        AIPlayerSpikeMod.LogInfo($"PLANNER: the bridge does not reply; {n} waiting report(s) cut");
    }

    // TEST ONLY (AITestControl /ai upper off): drops any in-flight report AND pending trigger/events/host instructions.
    // Returns true iff an in-flight delivery was actually dropped.
    internal static bool DropRequestForUpperOff()
    {
        _pendingTrigger = null;
        S.LightweightWake.Clear();
        var d = S.Delivery;
        if (d == null)
        {
            S.Failures.Clear();
            ClearEvents();
            S._chatSeen = Chat.LastSeq;
            DropHostWordsForUpperOff("upper off");
            return false;
        }
        string trigger = d.Trigger;
        Dropped++;
        DiscardForUpperOff(d);
        if (AIPlanRules.IsHostTrigger(trigger)) DropHostWordsForUpperOff($"request '{trigger}' cut");
        else DropHostWordsForUpperOff("upper off");
        AIPlayerSpikeMod.Log($"PLANNER: request dropped (TEST-ONLY upper off); trigger '{trigger}' is not sent again");
        return true;
    }

    private static void DiscardForUpperOff(InFlightReport d)
    {
        S.Delivery = null;
        S._owedPlanTrigger = null;
        S._planEndedSource = null;
        int rid = d.ReportId;
        if (d.Req != null)
        {
            try { d.Req.Abort(); d.Req.Dispose(); } catch { }
            d.Req = null;
        }
        if (d.ChatSeenTarget > S._chatSeen) S._chatSeen = d.ChatSeenTarget;
        if (Chat.LastSeq > S._chatSeen) S._chatSeen = Chat.LastSeq;
        S.Failures.Clear();
        ClearEvents();
        RollbackDeliverySideEffects(
            rid,
            clearFarmNotes: d.FarmFixNotesTaken,
            clearFirstRepair: d.FirstRepairCarried,
            clearExpedition: true,
            resetHeldFirst: d.MarkedHeldFirst,
            resetPauseReport: d.MarkedPauseReport);
        AlertsSettled(rid, false);
        BagTidyAnswerEnd(rid, false);
    }

    // TEST ONLY /ai upper off (검수 반영 5): the host's unanswered instructions (받음) leave the list, so no report after
    // the switch is on again carries them.
    private static void DropHostWordsForUpperOff(string why)
    {
        int n = S.Orders.DropReceived(o => AIPlayerSpikeMod.Log($"TEST-ONLY upper off: host instruction #{o.Id} '{Trim(o.Text, 100)}' dropped ({why})"));
        if (n > 0) AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name}: 위쪽 LLM이 꺼져, 답을 못 받은 호스트 지시 {n}개를 전하지 않고 버림. 켠 뒤 다시 말해 주세요");
    }

    // TEST ONLY /ai upper on (AITestControl.SetUpper, per member): what was said and what happened while it was off is
    // not new for the first report after it.
    internal static void ForgetUpperOffTime()
    {
        S.Failures.Clear();
        S._chatSeen = Chat.LastSeq;
        ClearEvents();
        S.LightweightWake.Clear();
    }

    // Incoming trigger during hold / return / _inAnswer accepts equal-or-higher priority (>=) so newer host_goal replaces older host_said.
    private static void HoldTrigger(string trigger, bool isReask = false, bool isBackoff = false)
    {
        if (trigger == null) return;
        if (_pendingTrigger == null || PlanInbox.Priority(trigger) >= PlanInbox.Priority(_pendingTrigger))
        {
            _pendingTrigger = trigger;
            if (_pendingTrigger == trigger) { S._pendingIsReask = isReask; S._pendingIsBackoff = isBackoff; }
        }
    }

    // Restoring an unsent-discarded / cancelled / rolled-back trigger uses strict > so it never overwrites a newer equal-priority trigger.
    private static void RestoreTrigger(string trigger, bool isReask = false, bool isBackoff = false)
    {
        if (trigger == null) return;
        if (_pendingTrigger == null || PlanInbox.Priority(trigger) > PlanInbox.Priority(_pendingTrigger))
        {
            _pendingTrigger = trigger;
            if (_pendingTrigger == trigger) { S._pendingIsReask = isReask; S._pendingIsBackoff = isBackoff; }
        }
    }

    // Building a report and finishing an answer share one turn per frame across all members.
    private static int _reportFrame = -1;
    private static string _reportBy;
    private static bool ReportTurnTaken => _reportFrame == Time.frameCount;

    // 3-지연.md: timed for the frame profiler (AIFrameProf): building and sending the upper-LLM report in the game
    private static void Report(World server, Entity player, string trigger)
    { RouteFlushIdle(); using (AIFrameProf.S("planner.report")) ReportImpl(server, player, trigger); }

    private static void Report(World server, Entity player, string trigger, bool isReask, bool isBackoff = false)
    { RouteFlushIdle(); using (AIFrameProf.S("planner.report")) ReportImpl(server, player, trigger, isReask, isBackoff); }

    private static void ReportImpl(World server, Entity player, string trigger, bool isReask = false, bool isBackoff = false)
    {
        if (AITestControl.UpperOff)
        {
            S.Failures.Clear(); ClearEvents(); S._lastPlanAt = Time.realtimeSinceStartup;
            S._chatSeen = Chat.LastSeq;
            if (trigger == "host_said") DropHostWordsForUpperOff($"report '{trigger}' dropped");
            AIPlayerSpikeMod.Log($"TEST-ONLY upper off: report '{trigger}' dropped (no upper-model call)");
            return;
        }
        if (AITestControl.Held) { HoldTrigger(trigger, isReask, isBackoff); AIPlayerSpikeMod.Log($"PLANNER: report '{trigger}' held (/ai hold); waiting '{_pendingTrigger}'"); return; }
        if (AITestControl.ReturnHoldsReport || AIWarpRuntime.HoldsReport) { HoldTrigger(trigger, isReask, isBackoff); AIPlayerSpikeMod.Log($"PLANNER: report '{trigger}' held (순간이동 대기); waiting '{_pendingTrigger}'"); return; }
        if (S._inAnswer)
        {
            float now = Time.realtimeSinceStartup;
            HoldTrigger(trigger, isReask, isBackoff);
            // Clear stale future _retryAt when not down; clamp past _retryAt to now when down.
            if (S._down == null) _retryAt = now;
            else if (_retryAt < now) _retryAt = now;
            AIPlayerSpikeMod.Log($"PLANNER: report '{trigger}' deferred (inside Answer); waiting '{_pendingTrigger}'");
            return;
        }
        if (HasWaitingRequest) { _pendingTrigger = trigger; if (_pendingTrigger == trigger) { S._pendingIsReask = isReask; S._pendingIsBackoff = isBackoff; } return; }
        if (S._down != null && Time.realtimeSinceStartup < _retryAt) { _pendingTrigger = trigger; if (_pendingTrigger == trigger) { S._pendingIsReask = isReask; S._pendingIsBackoff = isBackoff; } AIPlayerSpikeMod.Log($"PLANNER: report '{trigger}' kept for the retry in {_retryAt - Time.realtimeSinceStartup:F0}s ({S._down})"); return; }
        if (ReportTurnTaken)
        {
            HoldTrigger(trigger, isReask, isBackoff);
            _retryAt = Time.realtimeSinceStartup;
            AIPlayerSpikeMod.Log($"PLANNER: report '{trigger}' waits for the next frame ({_reportBy ?? "another"} used frame {Time.frameCount}); waiting '{_pendingTrigger}'");
            return;
        }
        _reportFrame = Time.frameCount; _reportBy = AIAgent.Cur.Id;
        if (S.Inbox.HasPending)
        {
            string w = S.Inbox.Pending.Kind;
            if (PlanInbox.Priority(w) > PlanInbox.Priority(trigger)) { trigger = w; isReask = S._pendingIsReask; isBackoff = S._pendingIsBackoff; }
            S.Inbox.Clear();
            S._pendingIsReask = false;
            S._pendingIsBackoff = false;
        }
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        double cpu0 = AISysProbe.ThreadCpuMs();
        var rsw = System.Diagnostics.Stopwatch.StartNew();
        int rid = 0;
        UnityWebRequest req = null;
        InFlightReport d = null;
        bool reaskDirectOrigin = isReask && S.LightweightWake.ReaskDirectChatOrigin;
        S.LightweightWake.ReaskDirectChatOrigin = false;
        try
        {
            int chatSeenBefore = S._chatSeen;
            AIInventory.WatchSlots(server, player);   // BagShown's new pins take no move that was made before
            var built = BuildReport(server, player, trigger, out rid);
            int directSeq = S.LightweightWake.DirectChatSeq;
            bool carriedDirectChat = directSeq > S._chatSeen && built.ChatFacts != null && built.ChatFacts.MaxSeq >= directSeq;
            bool isDirectChatWakeOrigin = trigger == ChatWakeTrigger || reaskDirectOrigin || carriedDirectChat;
            string report = built.ReportJson;
            float reportMs = (float)rsw.Elapsed.TotalMilliseconds;
            double cpu1 = AISysProbe.ThreadCpuMs();
            string buildExtra = AIBuildLap.SentExtra(reportMs, cpu0 < 0 || cpu1 < 0 ? -1 : cpu1 - cpu0, GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2, AIPlanReport.Lap.Top(3));
            int rev = AIBrain.GoalRevision;
            string goalFactsJson = AIReportGoal.BridgeJson(built.Goal, AIPlanReport.EscOf, built.Exposure);
            string eventsFactsJson = AIReportEvents.BridgeJson(built.EventsFacts, built.ChatFacts, AIPlanReport.EscOf);
            string gearFactsJson = AIReportGear.BridgeJson(built.Gear, AIPlanReport.EscOf);
            string vitalsFactsJson = AIReportVitals.BridgeJson(built.Vitals, AIPlanReport.EscOf);
            string worldFactsJson = AIReportWorld.BridgeJson(built.World, AIPlanReport.EscOf, built.Exposure?.FilteredExpRecentFacts);
            string obsFactsJson = AIReportObs.BridgeJson(built.Obs, AIPlanReport.EscOf);
            string stockJson = AIReportStock.BridgeJson(built.Stock, !built.TeamSucceeded);
            bool multiMember = AIWorldSettings.Members(AIPlayerSpikeMod.WorldId).Count > 1;
            string body = $"{{\"member\":\"{AIAgent.Cur.Id}\",\"world\":\"{AIPlayerSpikeMod.WorldId}\",\"multi_member\":{(multiMember ? "true" : "false")},\"report_id\":{rid},\"goal_rev\":{rev},\"goal_facts\":{goalFactsJson},\"events_facts\":{eventsFactsJson},\"gear_facts\":{gearFactsJson},\"vitals_facts\":{vitalsFactsJson},\"world_facts\":{worldFactsJson},\"obs_facts\":{obsFactsJson},\"report_unix\":{built.Unix},\"report\":{report},\"stock\":{stockJson}}}";
            req = new UnityWebRequest(BridgeUrl + "/v1/plan", "POST");
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.timeout = 0;   // no limit: a closed connection ends the request at once, BridgeProbeFrame cuts it when the bridge is silent
            long needBarrier = AIRecords.Writer.Barrier();
            long heldAtTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            bool held = !AIRecords.Writer.IsDone(needBarrier);
            bool heldView = AIPlanRules.HeldView(S.Plan.IsHeld, AIBrain.Goal.IsReal);
            string planSource = AIPlanRules.PlanKey(S.Plan.Active, S.Plan.Source, heldView, S.Plan.Held?.Source);
            string sentLine = $"PLANNER: report #{rid} sent trigger={trigger} rev={rev} reportChars={report.Length} frame={Time.frameCount} buildMs={reportMs:F1}{buildExtra}";
            d = new InFlightReport
            {
                Req = req,
                ReportId = rid,
                BuiltUnix = built.Unix,
                TimelineSeqAtGather = built.TimelineSeqAtGather,
                Rev = rev,
                Downs = AIVitals.Downs,
                RetreatDownSeqAtGather = S.Retreat.DownSeq,
                OrderSeq = S.HostOrderSeq,
                Trigger = trigger ?? "",
                IsReask = isReask,
                IsBackoff = isBackoff,
                PlanSource = planSource,
                Goal = AIGoals.Goal,
                StartAt = Time.realtimeSinceStartup,
                CoopShown = built.CoopShown,
                CoopServer = server,
                IsDirectChatWakeOrigin = isDirectChatWakeOrigin,
                ThinkTold = false,
                Dispatched = false,
                Held = held,
                NeedBarrier = needBarrier,
                HeldAtTicks = heldAtTicks,
                SentLine = sentLine,
                SentBody = report,
                ChatSeenBefore = chatSeenBefore,
                ChatSeenTarget = built.ChatFacts?.MaxSeq ?? chatSeenBefore,
                ChestHostGenSnapshot = built.SentChestHostGen,
                DownGoalGenSnapshot = built.DownGoalGenSnapshot,
                BagShown = BagSlotsNow(server, player),
                BuiltHeld = built.BuiltHeld,
                BuiltHeldSource = built.BuiltHeldSource,
                BuiltHeldAt = built.BuiltHeldAt,
                BuiltPaused = built.BuiltPaused,
                BuiltPauseSource = built.BuiltPauseSource,
                BuiltPauseIndex = built.BuiltPauseIndex,
                BuiltPausedAt = built.BuiltPausedAt,
                MaintOptSigNext = built.MaintOptSigNext,
                FarmFixNotesTaken = built.FarmFixNotesTaken,
                FirstRepairCarried = built.FirstRepairCarried,
                HasMainBase = built.HasMainBase,
                MainBaseX = built.MainBaseX,
                MainBaseY = built.MainBaseY,
                MainBaseMoveVer = built.MainBaseMoveVer,
            };
            S.Delivery = d;
            req = null;   // owned by S.Delivery
        }
        catch
        {
            if (reaskDirectOrigin) S.LightweightWake.ReaskDirectChatOrigin = true;
            // Restore taken trigger before RollbackUnbuilt so BagTidyAnswerEnd sees _pendingTrigger.
            RestoreTrigger(trigger, isReask, isBackoff);
            RollbackUnbuilt(rid, req);
            throw;
        }
        if (!d.Held)
        {
            try
            {
                DispatchDelivery(d, false, false, 0f);
            }
            catch
            {
                // Roll back only if SendWebRequest failed before Dispatched became true (never resend on post-send exception).
                if (!d.Dispatched && ReferenceEquals(S.Delivery, d))
                {
                    RestoreTrigger(d.Trigger, d.IsReask, d.IsBackoff);
                    SettleDelivery(SettleMode.Lost);
                }
                throw;
            }
        }
    }

    // Rolls back Gather side effects if BuildReport or request creation threw before S.Delivery existed.
    private static void RollbackUnbuilt(int rid, UnityWebRequest req)
    {
        S.Events.Lost();
        AlertsSettled(rid, false);
        RollbackDeliverySideEffects(
            rid,
            clearFarmNotes: true,
            clearFirstRepair: rid > 0,
            clearExpedition: rid > 0,
            resetHeldFirst: false,
            resetPauseReport: false);
        if (rid > 0) BagTidyAnswerEnd(rid, false);
        if (req != null) { try { req.Dispose(); } catch { } }
    }

    // Shared rollback for unsettled Gather/dispatch side effects across Lost, DiscardForUpperOff, and RollbackUnbuilt.
    private static void RollbackDeliverySideEffects(
        int rid,
        bool clearFarmNotes,
        bool clearFirstRepair,
        bool clearExpedition,
        bool resetHeldFirst,
        bool resetPauseReport)
    {
        string meId = AIAgent.Cur?.Id ?? "";
        if (clearFarmNotes) AIBasePlan.FarmFixNotesSettled(meId, false);
        if (clearFirstRepair && rid > 0) AIFirstRepair.Lost(meId, rid);
        if (clearExpedition && rid > 0) AIExpedition.ReportLost(rid);
        if (resetHeldFirst && S.Plan.IsHeld && S.Plan.Held.FirstReport == rid) S.Plan.Held.FirstReport = 0;
        if (resetPauseReport && S._pauseReport == rid) S._pauseReport = 0;
    }

    // Single dispatch point (immediate and held): SendWebRequest() at most once; dispatch metadata, Calls, Held.FirstReport,
    // _pauseReport, and the "report #N sent" log are published only after SendWebRequest() succeeds.
    private static void DispatchDelivery(InFlightReport d, bool wasHeld, bool sendLate, float heldSeconds)
    {
        if (d == null || d.Dispatched) return;
        d.Held = false;
        d.Req.SendWebRequest();
        d.Dispatched = true;
        float now = Time.realtimeSinceStartup;
        d.StartAt = now;
        if (d.Trigger == ChatWakeTrigger) ConsumeDirectChatWakeOnDispatch(now);
        // Publish last-dispatched metadata only after actual dispatch succeeds (OrderSeq was captured at build time).
        S._reqReport = d.ReportId;
        S._reqTrigger = d.Trigger;
        S._reqOrderSeq = d.OrderSeq;
        if (!d.IsReask && !d.IsBackoff) _askedAgain = false;
        Calls++;
        S._lastPlanAt = now;
        // Mark Held.FirstReport / _pauseReport only if the current hold/pause identity still matches what Gather built.
        if (d.BuiltHeld && S.Plan.IsHeld && S.Plan.Held.FirstReport == 0
            && S.Plan.Held.Source == d.BuiltHeldSource && S.Plan.Held.At == d.BuiltHeldAt)
        {
            S.Plan.Held.FirstReport = d.ReportId;
            d.MarkedHeldFirst = true;
        }
        if (d.BuiltPaused && S.Plan.Paused != null && S._pauseReport == 0
            && S.Plan.Source == d.BuiltPauseSource && S.Plan.Index == d.BuiltPauseIndex && S._pausedAt == d.BuiltPausedAt)
        {
            S._pauseReport = d.ReportId;
            d.MarkedPauseReport = true;
        }
        // SendLate logs a warning without advancing _reqSentNeed so late writer failures remain visible to the next report.
        if (sendLate)
            AIPlayerSpikeMod.Log($"RECWRITE: report #{d.ReportId} sent after {heldSeconds:F1}s before the record writer reached it (done #{AIRecords.Writer.Done} of #{d.NeedBarrier}); the bridge may not see its last events yet");
        else
            RecordsFailedBefore(d.ReportId, d.NeedBarrier);
        if (d.SentLine != null)
        {
            string line = wasHeld
                ? $"{d.SentLine} heldMs={heldSeconds * 1000f:F1}: {d.SentBody}"
                : $"{d.SentLine}: {d.SentBody}";
            AIPlayerSpikeMod.Log(line);
        }
        d.SentLine = null;
        d.SentBody = null;
    }

    private static void RecordsFailedBefore(int rid, long needBarrier)
    {
        string f = AIRecords.Writer.FailedBetween(S._reqSentNeed, needBarrier);
        S._reqSentNeed = needBarrier;
        if (f != null) AIPlayerSpikeMod.Log($"RECWRITE: report #{rid} goes without record writes that failed before it ({f})");
    }

    private static void TickHeldRequest(float now)
    {
        var d = S.Delivery;
        if (d == null || !d.Held) return;
        // /ai hold or arena return started while report was held -> cancel unsent delivery and restore trigger.
        if (AITestControl.Held || AITestControl.ReturnHoldsReport || AIWarpRuntime.HoldsReport)
        {
            RestoreTrigger(d.Trigger, d.IsReask, d.IsBackoff);
            SettleDelivery(SettleMode.Lost, now);
            AIPlayerSpikeMod.Log($"PLANNER: held report #{d.ReportId} cancelled before send ({(AITestControl.Held ? "/ai hold" : "순간이동")}); trigger '{_pendingTrigger}' waits");
            return;
        }
        // Goal rev changed (outside same plan) or down occurred while held -> discard stale unsent body and rebuild now.
        bool heldView = AIPlanRules.HeldView(S.Plan.IsHeld, AIBrain.Goal.IsReal);
        bool revStale = AIPlanRules.RevStale(d.Rev, AIBrain.GoalRevision, d.PlanSource, AIPlanRules.PlanNow(S.Plan.Active || heldView, AIPlanRules.PlanKey(S.Plan.Active, S.Plan.Source, heldView, S.Plan.Held?.Source), null, AIBrain.Goal.IsReal));
        if (revStale || AIVitals.Downs != d.Downs)
        {
            RestoreTrigger(d.Trigger, d.IsReask, d.IsBackoff);
            SettleDelivery(SettleMode.Lost, now);
            _retryAt = now;
            AIPlayerSpikeMod.Log($"PLANNER: held report #{d.ReportId} invalidated before send ({(revStale ? $"goal_rev {d.Rev}->{AIBrain.GoalRevision}" : $"downs {d.Downs}->{AIVitals.Downs}")}); rebuilding '{_pendingTrigger}'");
            return;
        }
        float held = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - d.HeldAtTicks) / (double)System.Diagnostics.Stopwatch.Frequency);
        var go = AIRecordGate.Report(AIRecords.Writer.Done, d.NeedBarrier, held);
        if (go == AIRecordGate.Go.Hold) return;
        AIRecords.Writer.CountHold(held * 1000.0);
        if (d.Trigger == CoopTrigger && !CoopHeldCurrent(d, now))
        {
            SettleDelivery(SettleMode.Lost, now);
            RefreshCoop(d.CoopServer, AIAgent.Cur?.Id, now, false, out _);
            if (Watching && S.CoopAlert.HasPending)
            {
                RestoreTrigger(CoopTrigger, d.IsReask, d.IsBackoff);
                if (_pendingTrigger == CoopTrigger) _retryAt = AIBrain.InCombatNow ? now + 2f : now;
            }
            return;
        }
        if ((d.Trigger == GravePickupTrigger || d.Trigger == ItemReceivedTrigger) && (!Watching || AIBrain.InCombatNow || S.Inbox.HasPending))
        {
            string trig = d.Trigger;
            bool hasPending = S.Inbox.HasPending;
            SettleDelivery(SettleMode.Lost, now);
            if (Watching && !hasPending)
            {
                RestoreTrigger(trig, d.IsReask, d.IsBackoff);
                if (_pendingTrigger == trig) _retryAt = now + 2f;
            }
            return;
        }
        if (d.Trigger == ChatWakeTrigger && (!Watching || S.Inbox.HasPending || !IsPureHeldWatch(AIAgent.Cur) || !CanDispatchDirectChatWake(now)))
        {
            SettleDelivery(SettleMode.Lost, now);
            if (!IsPureHeldWatch(AIAgent.Cur) || !CanDispatchDirectChatWake(now)) S.LightweightWake.ClearDirectChat();
            else if (S.Inbox.HasPending) S.LightweightWake.DirectChatWakeQueued = false;
            return;
        }
        SendHeldRequest(now, go == AIRecordGate.Go.SendLate, held);
    }

    private static void SendHeldRequest(float now, bool sendLate, float held)
    {
        var d = S.Delivery;
        if (d == null || AIWarpRuntime.HoldsReport) return;
        d.Held = false;
        try
        {
            DispatchDelivery(d, true, sendLate, held);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError($"PLANNER: held report #{d.ReportId} send failed", e);
            if (!d.Dispatched && ReferenceEquals(S.Delivery, d))
            {
                // Restore trigger / schedule Down before SettleDelivery so BagTidyAnswerEnd sees _pendingTrigger.
                string trigger = d.Trigger;
                _tries++;
                if (_tries >= 3)
                {
                    _tries = 0;
                    Down(now, "보류 송신 3회 실패", 300f, trigger);
                }
                else
                {
                    RestoreTrigger(trigger);
                    _retryAt = now + 5f;
                }
                SettleDelivery(SettleMode.Lost, now);
            }
        }
    }

    private static void FinishAnswer(World server, Entity player, float now)
    {
        var d = S.Delivery;
        if (d == null || ReportTurnTaken) return;
        _reportFrame = Time.frameCount;
        _reportBy = AIAgent.Cur?.Id;
        S._inAnswer = true;
        try
        {
            S._lastPlanAt = now;   // the next periodic look counts from the answer
            // the owed plan call (M1) belongs to this answer now; whatever path below ends it, OwedAfter settles it
            S._ansEnded = S._planEndedSource; S._ansOwed = S._owedPlanTrigger; S._ansOwedHandled = false;
            S._planEndedSource = null; S._owedPlanTrigger = null;
            S._ansTaken = false;
            S._ansPartial = false;
            S._ansPartialRejects = null;
            try { using (AIFrameProf.S("planner.answer")) Answer(server, player, now, d); }
            finally
            {
                try
                {
                    S._ansAbout = null;
                    S._orderAbout = null;
                    using (AIFrameProf.S("pl.end.owed")) OwedAfter(now);
                }
                finally
                {
                    S._ansEnded = null; S._ansOwed = null; S._ansOwedHandled = false; S._ansPartialRejects = null;
                    var mode = S._ansPartial ? SettleMode.PartialLimitRejected : (S._ansTaken ? SettleMode.Accepted : SettleMode.Lost);
                    if (S.Delivery != null) SettleDelivery(mode, now, fromAnswer: true);
                }
            }
        }
        finally { S._inAnswer = false; }
    }

    // Unified delivery settlement for all outcomes: Accepted, PartialLimitRejected (BindPlanLimits), and Lost.
    private static void SettleDelivery(SettleMode mode, float now = -1f, bool fromAnswer = false)
    {
        var d = S.Delivery;
        if (d == null) return;
        S.Delivery = null;
        if (now < 0f) now = Time.realtimeSinceStartup;
        int rid = d.ReportId;
        string meId = AIAgent.Cur?.Id ?? "";
        string meName = AIAgent.Cur?.Name ?? "";
        bool eventsAccepted = mode == SettleMode.Accepted || mode == SettleMode.PartialLimitRejected;
        bool alertsAccepted = mode == SettleMode.Accepted;

        if (d.Req != null)
        {
            try { if (!d.Dispatched || !d.Req.isDone) d.Req.Abort(); d.Req.Dispose(); } catch { }
            d.Req = null;
        }

        // Delivery abandoned without entering FinishAnswer: preserve owed plan-end urgency on the next report and clear owed state.
        if (!fromAnswer && S._owedPlanTrigger != null && !string.IsNullOrEmpty(d.PlanSource) && S._planEndedSource == d.PlanSource)
        {
            if (_pendingTrigger == null) _pendingTrigger = S._owedPlanTrigger;
            else OwedRides(S._owedPlanTrigger);
            S._owedPlanTrigger = null;
            S._planEndedSource = null;
        }

        if (eventsAccepted)
        {
            CoopNoticeTracker.Accept(d.CoopShown);
            // Advance interval boundary monotonically even if all in-flight observations were removed; empty batch never rewinds.
            long maxEv = S.Events.Answered();
            if (maxEv > 0) S.LastAnsweredEventSeq = Math.Max(S.LastAnsweredEventSeq, maxEv);
            S.LastAnsweredReportId = rid;
            S.LastAnsweredReportUnix = d.BuiltUnix;
            if (d.TimelineSeqAtGather > S.LastAnsweredTimelineSeq) S.LastAnsweredTimelineSeq = d.TimelineSeqAtGather;
            S.EndedInInterval.RemoveAll(r => r == null || (r.TimelineSeq <= d.TimelineSeqAtGather && r.AcceptedByTimelineSeq <= d.TimelineSeqAtGather));
            if (d.ChatSeenTarget > S._chatSeen) S._chatSeen = d.ChatSeenTarget;
            if (S.LightweightWake.DirectChatSeq > 0 && S._chatSeen >= S.LightweightWake.DirectChatSeq)
                S.LightweightWake.ClearDirectChat();
            if (S.LightweightWake.PendingItemReceivedSeq > 0 && S.LastAnsweredEventSeq >= S.LightweightWake.PendingItemReceivedSeq)
                S.LightweightWake.PendingItemReceivedSeq = 0;
            if (S._chestHostGen == d.ChestHostGenSnapshot) S.ChestHostEvent = false;
            if (S.DownGoalGen == d.DownGoalGenSnapshot) S.DownGoal = null;
            if (d.MaintOptSigNext != null) AIMaintenance.CommitOptionsSig(meName, d.MaintOptSigNext);
            if (d.FarmFixNotesTaken) AIBasePlan.FarmFixNotesSettled(meId, true);
        }
        else
        {
            S.Events.Lost();
            RollbackDeliverySideEffects(
                rid,
                clearFarmNotes: d.FarmFixNotesTaken,
                clearFirstRepair: d.FirstRepairCarried,
                clearExpedition: true,
                resetHeldFirst: false,
                resetPauseReport: false);
        }
        // PartialLimitRejected also rejected the plan, so drop its pending expedition ledger copy,
        // and settle coop alerts whose answer.coop non-commit ops were already applied.
        if (mode == SettleMode.PartialLimitRejected)
        {
            AIExpedition.ReportLost(rid);
            S.CoopAlert.Answered();
        }

        using (AIFrameProf.S("pl.end.alerts"))
            AlertsSettled(rid, alertsAccepted);

        using (AIFrameProf.S("pl.end.settle"))
        {
            if (fromAnswer && d.Dispatched)
            {
                // Answered/failed after dispatch -> PauseSettle resumes immediately (no 180s delay); Held.FirstReport stays.
                PauseSettle(rid, now);
            }
            else if (d.MarkedPauseReport && S._pauseReport == rid)
            {
                // Unsent discard or /ai hold cut -> roll back _pauseReport.
                S._pauseReport = 0;
            }
            BagTidyAnswerEnd(rid, alertsAccepted);
        }
    }

    // The owed plan call (M1) after an applied answer: set / hold replace it; keep / ask / talk-only send it once now
    // when nothing runs (AIPlanRules.OwedCallGoes).
    private static void OwedSettle(string decision, bool talkOnly, float now)
    {
        if (S._ansOwed == null) return;
        S._ansOwedHandled = true;
        bool goes = AIPlanRules.OwedCallGoes(decision, talkOnly, AIBrain.Goal.IsReal || S._planNext, S.Plan.Active);
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: owed {S._ansOwed} after report #{_reqReport} ({(talkOnly ? "talk-only" : decision)}): {(goes ? "sent now" : "not needed")}");
        if (!goes) return;
        if (PendingFree) { _pendingTrigger = S._ansOwed; _retryAt = now; }
        else OwedRides(S._ansOwed);
    }

    // The owed plan call when the answer was not applied (dropped, failed, asked again): it goes as the next report, or
    // rides on the one already waiting (that answer settles it).
    private static void OwedAfter(float now)
    {
        if (S._ansOwed == null || S._ansOwedHandled) return;
        if (PendingFree) { _pendingTrigger = S._ansOwed; if (_retryAt < now) _retryAt = now; AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: owed {S._ansOwed} goes next (report #{_reqReport} not applied)"); }
        else if (_pendingTrigger != S._ansOwed) OwedRides(S._ansOwed);
    }

    // The owed call meets a report already waiting (재검수 작은 지적 2): that report is built when it is sent, after the plan
    // ended, so it already shows the end; it goes under the more urgent of the two triggers and nothing stays owed.
    private static void OwedRides(string owed)
    {
        string w = _pendingTrigger;
        if (PlanInbox.Priority(owed) > PlanInbox.Priority(w)) _pendingTrigger = owed;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: owed {owed} goes with the waiting report ({w} -> {_pendingTrigger})");
    }

    // A re-ask after a rejected answer goes now unless a higher-priority report is already waiting.
    private static bool AskAgainNow(float now)
    {
        string want = AIPlanRules.IsHostTrigger(_reqTrigger) ? _reqTrigger : "retry";
        if (_pendingTrigger != null && PlanInbox.Priority(want) < PlanInbox.Priority(_pendingTrigger))
            return false;
        _pendingTrigger = want;
        _retryAt = now;
        S._pendingIsReask = true;
        S.LightweightWake.ReaskDirectChatOrigin = S.Delivery != null && S.Delivery.IsDirectChatWakeOrigin;
        return true;
    }
}
