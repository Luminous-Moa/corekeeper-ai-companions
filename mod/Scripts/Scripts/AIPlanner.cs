// AIPlanner — the upper LLM (subscription CLI through the local ai-bridge) sets the next goal; the decisions model
// (DecisionsSettings.provider) still picks every action. One planner state per AI character (AIAgents.cs); the bridge picks the member's CLI. Design: work/2026-11/2026-11-04-위쪽LLM-구독CLI-설계.md;
// report: work/2026-11/2026-11-04-위쪽LLM-첫단계.md (session 코어키퍼-AI-캐릭터).
//
// - Auto (the upper LLM picks goals by itself) is on once a join has settled (AIPlanner.JoinStart.cs; not with
//   AIPlayers/joinstart.off) and after "/ai goal 알아서"; "/ai stop" or "/ai goal 없음" turns it off until the next join.
// - Watching (자연어 명령 2026-11-05, user decisions): the upper LLM is asked whenever auto is on OR a goal is running
//   (a host /ai goal or a goal from a mention included), and on every host mention whatever the mode. With neither a
//   goal nor auto there is no periodic look (not decided; left out). A goal ending is reported too (the goal was real).
// - Reports at: auto turned on, the host speaking to it (host_said: a chat line with its @mention or @모두; host_goal:
//   a /ai goal), goal done, goal stalled, nothing left to explore, back up after a down (also under a host goal now), a
//   fight that ended below half health or with a down (fight_end), and the periodic look every upperPeriodSeconds
//   (120 s; the clock restarts at every report sent and every answer) while watching (합의 3). One request at a
//   time; a waiting report is not replaced by a less urgent one (PlanInbox.Priority). While waiting, the current goal
//   keeps running (Decisions), or the member stands / self-defends.
// - The host's instruction is a priority the upper LLM may put off or give up by its own judgement (합의 2): the report
//   carries it (host_order) with its state, the answer may say "order": follow / defer / drop / done (with the reason
//   in say), and the change is logged (ORDER) and kept as an event. A host goal no longer blocks the upper LLM.
// - The answer is applied only if: it is for the last report and the current goal revision (a host /ai goal or
//   anything else that changed the goal makes it stale; its age does not), a known goal kind, a gather item from
//   the report's list, count 1..30, follow only with the host in the world. Then AIBrain.SetGoal(…, "llm:<member>#n").
//   keep = go on with the current goal / plan; hold = put the current goal / plan down and stand, still watched (the
//   host's instruction stays as put off, 검수 B1) — every hold keeps the 2-minute look going until the next set or /ai
//   stop, on purpose (재검수 R4, user decision 3d). A hold that declines (order defer / drop) the host's new request
//   while a goal or plan runs only declines the request; that goal or plan goes on (재실기 N6, AIPlanRules.Hold). An answer to the host speaking is never lost: AIPlanRules.OnStale.
// - The host's instructions (AIHostOrders, 재검수 R1·R2·R3): the latest and up to two earlier open ones are in the report;
//   only the answer's "order" / "orders" fields change them; /ai stop closes the open ones as 멈춤 (AIPlanStop); a goal or
//   plan step that gets stuck leaves the instructions it carried open as 막힘 (실게임4 K2).
// - A plan (합의 3e): a set answer may give "plan" (up to upperPlanMaxSteps goal steps). Step 1 starts now; when a step
//   ends well (AIPlanRules.StepDone) the next one starts on the next tick without a call — except a smelt step that took
//   results no later step uses: the plan waits for one call (plan_step_unused, 재실기 N7, AIPlanRules.PauseAfterStep);
//   a blocked step, or one that
//   cannot start, holds the plan at it and reports (the report's "plan" shows the running plan, the held one or the one let go). The
//   action model (Decisions) only ever sees the step running now. A step that cannot be taken when the answer comes
//   (an unknown item, a recipe of a station not placed) cuts the plan there instead of throwing the answer away
//   (실게임4 K1): the say and order are applied, the steps before it are set (none: the goal stays), the why goes in the
//   next report's last_answer_rejected, and a re-ask goes at once when nothing runs or the answer was for the host's request (실기 D3), once (AIPlanRules.PlanCut).
// - Failures: bridge not reachable -> told once, asked again after 2 min. timeout/spawn -> retry after 30/60/120 s
//   (3 per report, then again after 5 min). parse/check failed -> asked again once with the reason. limit/auth/login ->
//   told once, asked again after the bridge's retry_after_s (limit) or 10 min. Auto stays on through all of these;
//   meanwhile a member with no goal waits (free time was removed 2026-11-08).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Networking;

[Serializable] public class PlanGoalJ { public string @do; public string item; public string mode, second, from, gearSet; public int count; public string @where; public int keep = -1, slot = -1, max_count = -1, max_order = -1; public int[] slots; public bool all; public bool slotsInvalid, allInvalid, allGiven, countGiven, fromInvalid, gearSetInvalid; }
[Serializable] public class PlanForJ { public int report; public int goal_rev; }
[Serializable] public class PlanAnswerJ { public string decision; public PlanForJ @for; public PlanGoalJ goal; public string say; public string why; public string order; public string problem; [NonSerialized] public Dictionary<int, string> orders; }

public static partial class AIPlanner
{
    // ---- per-character state (multi-AI): every field below lives in one State per AI character (AIAgent.Cur).
    internal sealed class State
    {
        internal readonly FailureReportBuffer Failures = new FailureReportBuffer();
        public bool Auto;
        // Single in-flight report delivery capsule (AIPlanner.Delivery.cs)
        internal InFlightReport Delivery;
        internal readonly List<PlanStep> _pinSteps = new List<PlanStep>();   // filled and emptied by FollowPins
        // Record-writer barrier of the last dispatched report (detects writes that failed between two reports)
        public long _reqSentNeed;
        // Last dispatched report metadata, published only after SendWebRequest() succeeds and kept after settlement
        public int _reqReport;
        public string _reqTrigger = "";
        public int _reqOrderSeq;        // HostOrderSeq captured at build time of the last dispatched report
        // Monotonic interval boundary: advances only on accepted or partial-limit-rejected settlement
        public int LastAnsweredReportId;
        public long LastAnsweredReportUnix;
        public long LastAnsweredEventSeq;
        public long LastAnsweredTimelineSeq;
        public AIGoal _pendingStop; public int _pendingStopReport; public bool _pendingStopSent;   // Deferred upper step.stop held until combat or the active skill ends.
        public int _reportId;
        public int _tries;
        public bool _askedAgain;
        public bool _pendingIsReask;
        public bool _pendingIsBackoff;
        public float _retryAt = -1f;
        public readonly PlanInbox Inbox = new PlanInbox();   // the report waiting to be sent (one, the latest wins; refactor S4)
        // 막힘 결과 (AIPlanner.StepResult.cs): the last step / goal result (the report's goal, last_ended, why_ended) and the goal running at a down (back_up)
        public StepResult LastEnd;   // the last end, Settled or not (Cleared)
        public readonly List<StepResult> EndedInInterval = new List<StepResult>();
        public readonly List<long> SuppressedEndSeqs = new List<long>();
        internal long _orderCauseSeq;
        public string DownGoal;
        public int DownGoalGen;      // monotonic generation bumped in OnBackUp so settlement compares generation instead of text
        public (string text, int n, (string tiles, string layers) ground) HoldLine;   // the held step's text, block count and last observation
        public float _lastGoalMinutes;
        public RejectedAnswerFact _fullRejected;
        public string CompletionConflictScope;
        public readonly HashSet<string> ReportedCompletionConflicts = new HashSet<string>();
        public readonly EventQueue Events = new EventQueue();
        public State() { Gear = new GearWatch(GearSlotHistory); }
        public float _holdUntil = -1f;
        // the upper LLM cannot answer for now (usage over the bridge's limit, login/auth, bridge down, three failures):
        // auto stays on, the report is sent again at _retryAt; meanwhile a member with no goal waits
        public string _down; public bool _downTold;
        public int Calls;
        public int Applied;
        public int Dropped;
        public int Failed;
        public readonly List<float> _lat = new List<float>();
        // 자연어 명령 (2026-11-05): the periodic look, the chat lines already reported, the last applied decision and the
        // host's instructions (AIHostOrders: the latest and the earlier open ones, 재검수 R3)
        public float _lastPlanAt = -1000f;
        public int _chatSeen;
        public DecisionFacts LastDecision;   // the last answer taken, as values (the report's last_decision; an answer's order note points to its report)
        public bool ChestHostEvent;   // host chest/store request event occurred since the last report
        public int _chestHostGen;     // monotonic generation bumped on each host chest/store event
        public readonly AIHostOrders Orders = new AIHostOrders();
        public int FightCalls;   // fight_end reports (user decision 3)
        // 2026-11-08 장비 상태: gear_worn / gear_broken calls (Core/AIGearWear GearWatch), checked once a second; the alert words
        // go into the next report (gear_alert) once; a lost report gives them back (실기 D8, Core ReportAlert)
        public readonly GearSlotHistoryRing GearSlotHistory = new GearSlotHistoryRing();
        public readonly GearWatch Gear;
        public float _gearNextAt;
        public readonly GearAlertQueue GearAlert = new GearAlertQueue();
        public long _gearAlertSeq;
        public bool _gearDeferLogged;
        // Automatic smelting ready alerts queued for the next report.
        public float _smeltNextAt;
        public readonly AlertEventQueue<SmeltAlertEvent> SmeltAlert = new AlertEventQueue<SmeltAlertEvent>();
        public long _smeltAlertSeq;
        // Rare find alerts and confirmation keys across staged, pending, and in-flight lifetimes.
        public readonly FindAlertQueue FindAlert = new FindAlertQueue();
        public long _findAlertSeq;
        public float _findFirstAt = -1f;
        public bool _findWaitLogged;
        public float _findHoldSince = -1f;
        // 2026-11-11 기억 연결: the "about" keys of the answer being handled now (null outside Apply and when it gave none): they
        // go with its say, its plan_result and — only while the answer's own order handling runs (_orderAbout) — the order
        // events it makes. An instruction the game changes (/ai stop, a goal's end, a replaced plan) carries none.
        public List<string> _ansAbout, _orderAbout;
        public bool _ansTaken;   // 실기 D8: the answer being handled now was taken (applied); otherwise its report's alerts go back
        public bool _ansPartial; // BindPlanLimits rejected after Say/OnOrder/LastDecision -> settle events/chat, restore alerts only
        public List<string> _ansPartialRejects; // Partial rejects buffered during Apply before LastDecision is constructed.
        public bool _inAnswer;   // guards synchronous report calls made while an answer and its settling run
        // 검수 반영·계획 (2026-11-05, 4-검수반영·계획.md)
        public readonly AIPlanQueue Plan = new AIPlanQueue();   // the steps of the last set answer (합의 3e)
        public readonly AIExtraGoalList Extra = new AIExtraGoalList();   // the upper LLM's secondary goals (2026-11-08 목표계층); not saved across restarts, like the plan
        // 실기 D7: the upper LLM's avoid zones; kept per character and world on disk like the valuable kinds (AvoidPath)
        public readonly AIAvoidList Avoid = new AIAvoidList();
        public string AvoidWorld;       // the world Avoid was loaded for (null: not loaded yet)
        public bool _planNext;          // a step ended well: start the next one on the next tick (no call)
        public bool _startCurrent;      // 시한 잠금(AIDetonate): a received set's step 1 starts on a later tick, once the lock is gone
        public bool _shareFrontPending; // set plan deferred while an IDLE deposit finishes: run ShareSetFront before StartCurrentStep
        public bool _sameUseHandoff;    // deferred step 1 matches the active use goal: hand off directly without ClearGoal or recheck
        public float _pausedAt; public int _pauseReport;   // 재실기 N7: the plan waits (Plan.Paused) since; the report sent for it (0: not yet)
        public bool HeldWatch;          // after a hold answer: still watched until the next set or /ai stop (B1, R4 on purpose)
        public int HostOrderSeq;        // +1 for every new host instruction (mention or /ai goal)
        public readonly AIJoinEnd.JoinMark Join = new AIJoinEnd.JoinMark();   // 접속 끝 지시 처리 (2026-11-15): this join reached Walking (MarkJoined); the first Reset takes it (session_end once)
        public readonly AIJoinStart.Mark JoinStart = new AIJoinStart.Mark();   // this join's start on its own is owed (AIPlanner.JoinStart.cs)
        public bool _hostAskedAgain;    // a stale answer to the host was asked again once (B2)
        public int _hostTries;          // failed sends of the host's latest words (F2)
        public int _downsTold;          // AIVitals.Downs when a down was last told (back_up or fight_end, F4)
        public string PlanTrigger;      // 사용자 플레이 3 G 검수 반영 2: the trigger of the report whose answer set the plan (host_said / host_goal: the host asked again)
        // 실게임3 M1: a plan that ended while a report about it was on the way owes its plan_done / goal_done call
        public string _owedPlanTrigger; // the owed call's trigger, or null
        public string _planEndedSource; // the source of that plan (the answer on the way is checked against it)
        public string _ansEnded, _ansOwed; public bool _ansOwedHandled;   // the same, for the answer being handled now
        // first are done (its trigger, event, the instruction note, the failed step for the report's last goal), and the
        // 실행층 정비 ① 커밋 6 (design 4장): the idle work while the answer to a stop is awaited (no goal; AIBrain picks it)
        public readonly IdleWorkState Idle = new IdleWorkState();
        // 실행층 정비 ① 커밋 7 (design 5-6): the steps a set answer left out (the report's plan_dropped)
        public readonly PlanDroppedNote PlanDrop = new PlanDroppedNote();
        // 실행층 정비 ① 커밋 8 (5-7 2) → 제작 Celeris K1 (AIPlanner.CraftAsk.cs): the next look at the take's wait, and K1 at the take
        public float _smeltWaitAt;
        public readonly K1State K1 = new K1State();
        public readonly SmeltOverlapState SmeltOv = new SmeltOverlapState();
        public readonly OverlapAlertQueue OverlapAlert = new OverlapAlertQueue();
        public long _overlapAlertSeq;
        public readonly AlertEventQueue<CoopAlertEvent> CoopAlert = new AlertEventQueue<CoopAlertEvent>();
        public readonly GravePickupCoalescer GravePickup = new GravePickupCoalescer();
        public readonly ItemReceivedCoalescer ItemReceived = new ItemReceivedCoalescer();
        public readonly LightweightWakeState LightweightWake = new LightweightWakeState();
        public readonly CoopNoticeTracker CoopNotices = new CoopNoticeTracker();
        public float _coopNextAt;
        internal readonly BossCrisisState BossCrisis = new BossCrisisState();
        public readonly K1Cache _k1Cache = new K1Cache();   // 검수 G3: the later steps and order checks of the same take, plan and bag
        public readonly K1Ways _k1Ways = new K1Ways();      // K1 채집 어림: the later ore gathers' remembered-way reads (one plan per K1 tick)
        public readonly PlanRecipeSeen _recipeSeen = new PlanRecipeSeen();   // real recipes read at named stations for plan walks away from them
        // 실행층 정비 ① 커밋 5 (5-3 · 5-4 · 4-3): the steps C5 ran for (by reference), the raw materials the last walk lacked (the
        // idle work's ores first) and the blocks seen (the repeat words)
        public readonly HashSet<PlanStep> _c5Used = new HashSet<PlanStep>();
        public readonly HashSet<string> _lastShortRaw = new HashSet<string>(StringComparer.Ordinal);
        public readonly BlockRepeat _blockRepeat = new BlockRepeat();
        // 공용생활 (AIPlanner.Share.cs): the steps the deposit / T2 tidy was looked at before (once per step object, G5), the
        // share walk to publish again (PublishWalk: after Fill, an insert, a step start, the running step's progress — 검수 impl-1 A4),
        // and the empty takes R5 looked at again (once per step object)
        public readonly HashSet<PlanStep> _shareBefore = new HashSet<PlanStep>();
        public readonly HashSet<PlanStep> _shareBeforeFirst = new HashSet<PlanStep>();   // 제작 K1 (공용 5-2): the steps done first the deposit was looked at before (once each)
        public bool _shareWalkDirty, _shareWalkFailed, _shareTeam; public string _shareWalkSig = "", _shareWalkSource = "", _shareWalkLine = "", _shareWalkErr; public int _shareWalkIndex = -1, _shareWalkCount = -1; public long _shareWalkProg = long.MinValue; public float _shareWalkAt = -100f;
        public readonly HashSet<PlanStep> _emptyUsed = new HashSet<PlanStep>(), _emptyConsumer = new HashSet<PlanStep>();   // K1: R5 once per take and once per consumer step
        public readonly HashSet<string> _noRouteSaid = new HashSet<string>(StringComparer.Ordinal);   // 실기 craftbase-1 s7: the no-way chest words said in this plan
        public readonly HashSet<PlanStep> _depFirstUsed = new HashSet<PlanStep>(); public float _depFirstAt = -100f;   // impl-6 B-2: the deposit-first hook once per step, looked at every 2 s at most
        // A host stop remains in effect until movement starts or the planner resets.
        public bool HostHeld;
        public readonly BagTidyLedger BagTidy = new BagTidyLedger();
        public readonly AIBagLock BagLock = new AIBagLock();
        public string BagLockWorld;     // the world BagLock was loaded for (null: not loaded yet)
        public readonly AIHotbarPin HotbarPin = new AIHotbarPin();
        public string HotbarPinWorld;
        public bool HotbarPinDirty;
        public float HotbarPinLastCheckAt = -100f;
        public int HotbarPinLastLookTurn = -1;
        public readonly List<HotbarTempBorrow> HotbarTempBorrows = new List<HotbarTempBorrow>();
        public readonly AIUnusedAsked UnusedAsked = new AIUnusedAsked(); // 묶음 ② X6: the u numbers a report carried, the gear lines' signature, the answer's gear held to its end
        public readonly StationIntentState SI = new StationIntentState();   // 시설 계획 겹침 (AIPlanner.StationIntent.cs)
        public readonly FarmRootConfirmGate RootPlantConfirm = new FarmRootConfirmGate();
        public (string source, string why) PlanWhy;   // the words of the answer that set the plan, kept past the keeps that follow (ExploreNeeds)
        public bool DeepOn;   // the member's deep thought is on, as the bridge's last reply said (AIPlanner.Unused.cs DeepGearApply)
        public readonly Dictionary<int, long> DeepAsked = new Dictionary<int, long>();   // gear it keeps that a plan was asked about once: its ledger number → the Unix of the judgment then
        internal readonly RetreatPolicyStore Retreat = new RetreatPolicyStore();
        internal readonly PrecisionTacticStore PrecisionTactic = new PrecisionTacticStore { Changed = PrecisionChanged };
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Planner);
    private static State S => StateOf(AIAgent.Cur);
    internal static State Cur => S;   // AIPlanReport reads the report state through this

    // Puts a report into a NAMED character's inbox; safe outside a character scope (it does not use AIAgent.Cur).
    // The planner sends it from that character's tick like any waiting report. Nothing calls it yet (feature work 3).
    public static void Post(AIAgent owner, PlanTrigger t) => StateOf(owner).Inbox.Put(t);

    public const string DefaultBridgeUrl = "http://127.0.0.1:8331";
    private static string _bridgeUrl;
    public static string BridgeUrl
    {
        get { if (_bridgeUrl == null) ReloadBridgeUrl(); return _bridgeUrl; }
    }

    public static void ReloadBridgeUrl()
    {
        string aiPlayersDir = Path.Combine(Application.persistentDataPath, "AIPlayers");
        string bridgeHome = Environment.GetEnvironmentVariable("AI_BRIDGE_HOME");
        if (string.IsNullOrWhiteSpace(bridgeHome))
            bridgeHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoreKeeperAIBridge");
        string bridgeConfigPath = Environment.GetEnvironmentVariable("AI_BRIDGE_CONFIG");
        if (string.IsNullOrWhiteSpace(bridgeConfigPath)) bridgeConfigPath = Path.Combine(bridgeHome, "config.json");
        int port = AIBridgeConfig.ResolvePort(aiPlayersDir, bridgeConfigPath, out string src);
        _bridgeUrl = AIBridgeConfig.UrlForPort(port);
        if (port != AIBridgeConfig.DefaultPort) AIPlayerSpikeMod.LogInfo($"PLANNER: bridge url {_bridgeUrl} ({src})");
    }

    // The world's recent talk (host mentions and every member's say), shared by all characters (AIChatLog).
    public static readonly AIChatLog Chat = new AIChatLog();
    private static float Period => AIBrain.Settings().upperPeriodSeconds;
    // Asked now: auto is on, a goal is running (no goal is not a goal), a plan step is about to start, or a hold put a
    // goal or the host's instruction down (asked again later, 검수 B1). AIPlanRules.Watching.
    // 사용자 플레이 3 A: the ① idle work (a stopped plan's answer awaited) is watched too — with auto off it now
    // runs, and a keep answer to the stop leaves it going: the periodic look asks again, as for a plan (검수 반영 13's worry)
    private static bool Watching => AIPlanRules.Watching(Auto, AIBrain.Goal.IsReal, S._planNext || S.Plan.Paused != null, S.HeldWatch, S.Idle.Active, S.Plan.IsHeld);
    public static bool IsWatching => Watching;
    public static bool Auto { get => S.Auto; set => S.Auto = value; }
    private static int _reqReport { get => S._reqReport; set => S._reqReport = value; }
    private static string _reqTrigger { get => S._reqTrigger; set => S._reqTrigger = value; }
    private static int _reportId { get => S._reportId; set => S._reportId = value; }
    private static int _tries { get => S._tries; set => S._tries = value; }               // per report (timeouts/spawn)
    private static bool _askedAgain { get => S._askedAgain; set => S._askedAgain = value; }         // one re-ask for parse/check failures
    private static float _retryAt { get => S._retryAt; set => S._retryAt = value; }
    private static string _pendingTrigger { get => S.Inbox.HasPending ? S.Inbox.Pending.Kind : null; set { if (value == null) { S.Inbox.Clear(); S._pendingIsReask = false; S._pendingIsBackoff = false; } else PendingPut(value); } }   // a report to send when the retry time comes
    private static float _lastGoalMinutes { get => S._lastGoalMinutes; set => S._lastGoalMinutes = value; }
    private static float _holdUntil { get => S._holdUntil; set => S._holdUntil = value; }
    public static int Calls { get => S.Calls; set => S.Calls = value; }
    public static int Applied { get => S.Applied; set => S.Applied = value; }
    public static int Dropped { get => S.Dropped; set => S.Dropped = value; }
    public static int Failed { get => S.Failed; set => S.Failed = value; }
    private static List<float> _lat => S._lat;
    private static UnityWebRequest _health;

    // why: why the join ended (AIPlayerSpikeMod.ResetState: DisposeThinWorld's reason, /ai on, /ai off …).
    // 접속 끝 지시 처리 (2026-11-15, Core/AIJoinEnd; design 2판 0절·2절): first, every open host instruction closes as 접속끝 (an
    // ORDER line and an order event each: src game, trigger session_end); then the experience reset ends the open run and,
    // for a join that reached Walking, writes session_end. The joined mark goes off here whatever OnReset does, so a
    // second Reset of the same leave (two or three per leave) writes nothing again. 검수 권고 1 (HEAD 결정 3): the closing
    // runs inside AIJoinEnd.ResetStep's try — an exception there is one Player.log line and never skips the rest below.
    public static void Reset(string why = "reset")
    {
        bool joined = AIJoinEnd.ResetStep(S.Orders, S.Join, why, Time.realtimeSinceStartup, OnOrderClosedAtEnd,
            e => AIPlayerSpikeMod.LogError("PLANNER: closing the open host instructions at the join's end failed", e), out var closedIds);
        AIExperience.OnReset(why, _reportId, closedIds, joined);
        if (S.Delivery != null)
        {
            var d = S.Delivery;
            S.Delivery = null;
            if (d.Req != null) { try { d.Req.Abort(); d.Req.Dispose(); } catch { } d.Req = null; }
            if (d.FarmFixNotesTaken) AIBasePlan.FarmFixNotesSettled(AIAgent.Cur?.Id ?? "", false);
            if (d.FirstRepairCarried) AIFirstRepair.Lost(AIAgent.Cur?.Id ?? "", d.ReportId);
            AIExpedition.ReportLost(d.ReportId);
        }
        S._chestHostGen = 0; S._inAnswer = false; S._ansPartial = false; S._ansPartialRejects = null;
        S._reqReport = 0; S._reqTrigger = ""; S._reqOrderSeq = 0; S._reqSentNeed = 0;
        S.HotbarPin.Clear(); S.HotbarPinWorld = null; S.HotbarPinDirty = false;
        S.HotbarPinLastCheckAt = -100f; S.HotbarPinLastLookTurn = -1; S.HotbarTempBorrows.Clear();
        S.LastAnsweredReportId = 0; S.LastAnsweredReportUnix = 0; S.LastAnsweredEventSeq = 0;
        S.DownGoalGen = 0; S._orderCauseSeq = 0; S.SuppressedEndSeqs.Clear();
        Auto = false; S.JoinStart.Clear(); _pendingTrigger = null; _retryAt = -1f; _askedAgain = false; S._pendingIsReask = false; S._pendingIsBackoff = false; ClearEvents(resetSeq: true); _holdUntil = -1f; S._down = null; S._downTold = false;
        S._lastPlanAt = -1000f; S.LastDecision = null; S.Orders.Clear();
        S.Plan.Clear(); S.Idle.Stop("초기화"); S.PlanDrop.Clear(); S._c5Used.Clear(); S._lastShortRaw.Clear(); S._blockRepeat.Clear(); S._shareBefore.Clear(); S._shareBeforeFirst.Clear(); S._emptyUsed.Clear(); S._emptyConsumer.Clear(); S._noRouteSaid.Clear(); S._depFirstUsed.Clear(); S._shareWalkSig = ""; S._shareWalkSource = ""; S._shareWalkIndex = -1; S._shareWalkCount = -1; S.Plan.ForgetStopped(); S._planNext = false; S._startCurrent = false; S._shareFrontPending = false; S.HeldWatch = false; S.Extra.Clear(); S._pendingStop = null; S._pendingStopSent = false; S._k1Ways.Clear(); S._recipeSeen.Clear();
        S._hostAskedAgain = false; S._hostTries = 0; S._downsTold = AIVitals.Downs;
        S._owedPlanTrigger = null; S._planEndedSource = null; S._ansEnded = null; S._ansOwed = null; S._ansOwedHandled = false; S._ansAbout = null; S._orderAbout = null;
        S.GearAlert.Clear(); S.SmeltAlert.Clear();
        FindReset();   // 첫채집 검수 중요 2: the rare find words and keys go with the world (those not told stay owed in it)
        S.Failures.Clear();
        S.Gear.Clear(); S.GearSlotHistory.Clear();
        S.LastEnd = null; S.DownGoal = null; S.HoldLine = default;   // the last result (the report's goal · why_ended) is not the next join's
        if (AITestSwitches.ChestSortActive)
        {
            HostHeldRelease("reset");
            S.BagTidy.Clear();
            S.UnusedAsked.Clear();
        }
        S.Plan.RouteForget();   // 상자분류정리 K5 (review-k5b M3): the store lines waiting go with the world (empty while off)
        S.SmeltOv.Clear();
        S.OverlapAlert.Clear();
        S.CoopAlert.Clear();
        S.CoopNotices.Clear();
        S.GravePickup.Clear();
        S.ItemReceived.Clear();
        S.LightweightWake.Clear();
        _mentionWake.OnMemberLeftHold(AIAgent.Cur?.Id);
        S._coopNextAt = 0f;
        S.BossCrisis.Reset();
        S.RootPlantConfirm.Clear();
        S.DeepOn = false; S.DeepAsked.Clear();
        S.Retreat.Reset();
        S.PrecisionTactic.Clear();
        S.PlanWhy = default;
        AIFarExplore.Reset();   // its question on the way is cut off; the search, the destination and what blocked go
        AIBossTacticClient.ResetForCurrent();
        AIMoveTacticClient.ResetForCurrent();
        SmeltBoard.Remove(AIAgent.Cur.Name);
        StationIntentReset();   // 시설 계획 겹침: my row off the station board, the facts told and the credits go
    }

    // ---- secondary goals (2026-11-08 목표계층; Core/AIExtraGoals)
    // The answer's "extra": replaces the list (null = unchanged, empty = clear). Unknown items and non-positive counts are
    // left out by name (next report: last_answer_rejected and an event). No cap on the number or on the counts.
    private static void ApplyExtra(List<ExtraGoal> extra)
    {
        if (extra == null) return;
        var ok = AIExtraGoalList.Valid(extra, item => AIGoals.TryItemPublic(item, out ObjectID id, out _) ? id.ToString() : null, out var dropped);   // review 작은 것 1
        // review 작은 것 3: a list whose every entry was bad does not clear the goals (the same rule as the bridge)
        if (extra.Count > 0 && ok.Count == 0) { NoteRejected("extra의 모든 항목이 잘못되어 보조 목표를 바꾸지 않음: " + AIExtraGoalList.DropText(dropped)); return; }
        string changed = S.Extra.Replace(ok);
        if (changed != "") { AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} extra goals {changed}"); AddEventRecord(EventRecord.PolicyExtraChanged(S.Extra.Items, _reqReport, UnixNow, AIBrain.GoalRevision), force: true); }
        if (dropped.Count > 0) NoteRejected("extra에서 뺀 항목(모르는 품목·양의 정수가 아닌 count·중복): " + AIExtraGoalList.DropText(dropped));
    }

    // ---- avoid zones (실기 D7, 2026-11-09 user decision; Core/AIAvoidZones)
    // Where this character's avoid zones are kept for the world now (installed by the runtime; null: not kept on disk).
    public static Func<string> AvoidPath = () => null;
    private static long UnixNow => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // The list for the world now (loaded from disk when the world changed), pruning expired and main-base zones.
    private static AIAvoidList AvoidSync()
    {
        var s = S;
        string world = AIPlayerSpikeMod.WorldId ?? "";
        if (s.AvoidWorld == world) return s.Avoid;
        s.AvoidWorld = world; s.Avoid.Clear();
        try
        {
            string path = AvoidPath();
            if (!string.IsNullOrEmpty(path)) AIRecords.Writer.WaitPath(path, 5000);   // mainfile B2: a save of this file still queued is on disk first (no wait when none)
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
            {
                if (AvoidStore.TryRead(System.IO.File.ReadAllText(path), out var zones)) s.Avoid.Load(zones);
                else AIPlayerSpikeMod.Log("PLANNER: avoid-zone file unreadable, no zones: " + path);
            }
        }
        catch (Exception e) { s.Avoid.Clear(); AIPlayerSpikeMod.Log("PLANNER: avoid-zone file not read (" + e.GetType().Name + "), no zones"); }
        PruneAvoid(s.Avoid, checkMainBase: true);
        return s.Avoid;
    }

    private static bool AvoidBasesLoaded()
    {
        string world = AIPlayerSpikeMod.WorldId ?? "";
        return !string.IsNullOrEmpty(world) && AIBase.BasesLoaded(world);
    }

    private static bool AvoidInMainBase(int x, int y)
    {
        try
        {
            if (!AvoidBasesLoaded()) return false;
            return AIShare.InMainBase(x, y);
        }
        catch { return false; }
    }

    private static void PruneAvoid(AIAvoidList list, bool checkMainBase)
    {
        if (list == null || list.Count == 0) return;
        long now = UnixNow;
        var removed = list.PruneExpired(now);
        if (checkMainBase && AvoidBasesLoaded())
        {
            var inBase = list.PruneWhere(z => AvoidInMainBase(z.X, z.Y));
            if (inBase.Count > 0) removed.AddRange(inBase);
        }
        if (removed.Count == 0) return;
        SaveAvoid(list);
        var changes = new List<AvoidChange>(removed.Count);
        var names = new List<string>(removed.Count);
        foreach (var z in removed)
        {
            changes.Add(new AvoidChange { Kind = AvoidChange.ClearKind, Zone = z });
            names.Add($"{z.At} r{z.R}");
        }
        AIPlayerSpikeMod.Log($"PLANNER: pruned avoid zones ({string.Join(", ", names)}) -> {(list.Count == 0 ? "없음" : list.Text())}");
        AddEventRecord(EventRecord.PolicyAvoidChanged(list.Zones, -1, now, AIBrain.GoalRevision), force: true);
        AIExperience.AvoidChanged(changes, list.Count, -1, now);
        if (AIMemSql.On) AIMemSql.AvoidChanged(changes);
    }

    private static void SaveAvoid(AIAvoidList list)
    {
        try
        {
            // mainfile (2026-11-16, 주스레드-파일작업 sweep.md B2): written on the record writer thread (path.tmp, then File.Replace;
            // moved in when there is none; the folder made there): the main thread only builds the text. A write that still
            // fails after its retries is the writer's RECWRITE line (at Pump); the list in memory stays as it is.
            string path = AvoidPath(); if (string.IsNullOrEmpty(path)) return;
            AIRecords.Writer.Replace(path, AvoidStore.Write(list.Zones), AIRecordWriter.Utf8);
        }
        catch (Exception e) { AIPlayerSpikeMod.Log("PLANNER: avoid-zone file not saved (" + e.GetType().Name + ")"); }
    }

    // The answer's "avoid": replaces the list (null = unchanged, empty = clear). Bad entries are left out by name (next
    // report: last_answer_rejected and an event); a list whose every entry was bad leaves the zones as they are.
    private static void ApplyAvoid(List<AvoidInput> avoid)
    {
        if (avoid == null) return;
        var ok = AIAvoidList.Valid(avoid, out var dropped, AvoidInMainBase);
        if (avoid.Count > 0 && ok.Count == 0) { NoteRejected("avoid의 모든 항목이 잘못되어 피할 곳을 바꾸지 않음: " + AIAvoidList.DropText(dropped)); return; }
        var list = AvoidSync();
        PruneAvoid(list, checkMainBase: true);
        var before = new List<AvoidZone>(list.Zones); long now = UnixNow;   // 기록 쪽 엮기 M2 L8: the zones before, for the avoid_set / avoid_clear events
        string changed = list.Replace(ok, now);
        if (changed != "") { SaveAvoid(list); AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} avoid zones {changed}"); AddEventRecord(EventRecord.PolicyAvoidChanged(list.Zones, _reqReport, UnixNow, AIBrain.GoalRevision), force: true); }
        if (changed != "")
        {
            var changes = AvoidChange.Diff(before, new List<AvoidZone>(list.Zones));
            AIExperience.AvoidChanged(changes, list.Count, _reqReport, now);   // never throws
            if (AIMemSql.On) AIMemSql.AvoidChanged(changes);   // 기억 SQLite B11 R5 (on unless AIPlayers/memsql.off): a zone set at a named place gets its tile in the database too (events.jsonl as it is); never throws
        }
        if (dropped.Count > 0) NoteRejected("avoid에서 뺀 항목: " + AIAvoidList.DropText(dropped));
    }

    // 제작쪽 실기결함 2 (사용자 결정 2026-11-13, "전초기지 설정같은거 자연어로도 가능하지?"): the answer's "base" — the world's
    // base actions the host asked for in words (move_main · add_outpost · remove_outpost, AIWorldBaseRules). Applied only
    // while this answer follows or ends that host instruction (from); otherwise none is — the AI never sets a base by itself —
    // and the next report says why. Recorded by "호스트" (AIBase.ChangeWorldBase). at: the host's tile by default, here, a
    // name (the host or a member in the world), core, a tile or a place identifier with a tile. An outpost is removed only
    // within AIBase.StandRadius of at, and one host line removes outposts through one member only (several members answer
    // the same @모두 line). 검수 1 B3: one host instruction changes the bases once, whichever member answers it, and only an
    // instruction whose words are about a base (AIWorldBaseRules.Gate).
    private static readonly HashSet<string> _baseOrdersApplied = new HashSet<string>();
    private static readonly HashSet<string> _planPrefOrdersApplied = new HashSet<string>(StringComparer.Ordinal);
    private static bool ApplyBase(World server, Entity player, List<BaseInput> acts, HostOrder from)
    {
        if (acts == null || acts.Count == 0) return false;
        // an answer of area_redo only, to a host line that came while the mod's range notice was open: no base word needed
        bool noticeOpen = from != null && acts.TrueForAll(x => (x?.Do ?? "").Trim().ToLowerInvariant() == AIBaseAreaStop.Redo) && AIBaseArea.NoticeOpen(AIWorldBaseSet.MainId, from.At);
        var gate = AIWorldBaseRules.Gate(from, _baseOrdersApplied, noticeOpen);
        if (gate != null)
        {
            string gateText = AIWorldBaseRules.GateText(gate);
            AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} base actions NOT applied ({acts.Count}): {gateText}");
            NoteRejected(gateText);
            AIBaseAreaStopApply.Refused(acts, from, _baseOrdersApplied);   // area_stop · area_start: the mod says at once it was not applied
            return false;
        }
        bool tried = false, movedMain = false;
        foreach (var b in acts)
        {
            string act = (b.Do ?? "").Trim().ToLowerInvariant();
            string head = $"base {(act == "" ? "(do 없음)" : act)} at {(string.IsNullOrEmpty(b.At) ? "host" : b.At)}";
            if (AIBaseAreaStopApply.Is(act)) { AIBaseAreaStopApply.Apply(b, from, AddBaseAreaEvent); tried = true; continue; }   // the base range recognition stopped / started / judged again
            if (!AIWorldBaseRules.IsAction(act)) { NoteRejected($"{head}: 모르는 기지 행동(move_main·add_outpost·remove_outpost·area_stop·area_start·area_redo)"); continue; }
            if (!AIWorldBaseRules.ParseAt(b.At, out var at, out string err)) { NoteRejected($"{head}: {err}"); continue; }
            var where = ResolveBaseAt(server, player, at, from, out int2 tile);
            if (!where.Resolved) { NoteRejected($"{head}: {AIWorldBaseRules.AtText(where)}"); continue; }
            tried = true;
            var change = AIBase.ChangeWorldBase(server, player, act, tile, act == AIWorldBaseRules.MoveMain && at.Kind == "core", AIBase.StandRadius,
                $"report #{_reqReport} for host instruction #{from.Id} '{Trim(from.Text, 60)}', at {AIWorldBaseRules.AtText(where)}");
            if (!change.Changed) { AddEventRecord(EventRecord.PolicyBaseUnchanged(act, where, from.Id, change, _reqReport, UnixNow, AIBrain.GoalRevision), force: true); continue; }
            if (AIWorldBaseRules.EffectiveMainMoved(change)) movedMain = true;
            AddEventRecord(EventRecord.PolicyBaseChanged(from.Id, change, _reqReport, UnixNow, AIBrain.GoalRevision), force: true);
        }
        if (tried) _baseOrdersApplied.Add(AIWorldBaseRules.OrderKey(from));   // 검수 1 B3: that instruction has had its base change
        return movedMain;
    }

    private static void ApplyPlanPref(World server, PlanPrefInput input, HostOrder from, List<HostOrder> directCands, bool movedByThisAnswer)
    {
        if (input == null) return;
        var gate = AIBasePlanPrefs.Gate(directCands, from, _planPrefOrdersApplied);
        if (gate != null)
        {
            string gateText = AIBasePlanPrefs.GateText(gate);
            AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} plan_pref NOT applied: {gateText}");
            NoteRejected(gateText);
            return;
        }
        if (!movedByThisAnswer && S.Delivery != null && S.Delivery.HasMainBase && AIBase.BasesLoaded(AIPlayerSpikeMod.WorldId))
        {
            var mb = AIBase.WorldBase();
            int curX = mb.set ? mb.x : 0, curY = mb.set ? mb.y : 0;
            int curVer = AIBase.MainMoveVersion;
            if (AIBasePlanPrefs.MovedSinceReport(S.Delivery.HasMainBase, S.Delivery.MainBaseX, S.Delivery.MainBaseY, S.Delivery.MainBaseMoveVer, true, curX, curY, curVer, movedByThisAnswer))
            {
                string why = "보고 뒤 본 기지가 옮겨져 이전 기지의 설계 선호·재설계 요청을 적용하지 않음";
                AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} plan_pref NOT applied: {why} (report=({S.Delivery.MainBaseX},{S.Delivery.MainBaseY}) v{S.Delivery.MainBaseMoveVer}, now=({curX},{curY}) v{curVer})");
                NoteRejected(why);
                return;
            }
        }
        if (!AIBasePlan.ApplyMemberPlanPref(server, input, out var res, out var redesignNote, out var redesignTried, out var blockWhy))
        {
            if (!string.IsNullOrEmpty(blockWhy))
            {
                AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} plan_pref blocked: {blockWhy}");
                NoteRejected(blockWhy);
            }
            return;
        }
        if (res.Errors.Count > 0)
            NoteRejected("plan_pref: " + string.Join("; ", res.Errors));
        if (res.Changed || res.Tried || redesignTried)
        {
            MarkPlanPrefOrdersApplied(from, directCands);
            string summary = AIBasePlanPrefs.FormatSummary(res, redesignNote);
            AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} plan_pref applied (order #{from.Id}): {summary}");
            AddEventRecord(EventRecord.PolicyBasePlanPref(from.Id, summary, _reqReport, UnixNow, AIBrain.GoalRevision), force: true);
        }
    }

    private static void MarkPlanPrefOrdersApplied(HostOrder chosen, List<HostOrder> directCands)
    {
        string ck = AIWorldBaseRules.OrderKey(chosen);
        if (!string.IsNullOrEmpty(ck)) _planPrefOrdersApplied.Add(ck);
        if (directCands != null)
        {
            for (int i = 0; i < directCands.Count; i++)
            {
                string k = AIWorldBaseRules.OrderKey(directCands[i]);
                if (!string.IsNullOrEmpty(k)) _planPrefOrdersApplied.Add(k);
            }
        }
    }
    // 제작쪽 검수 1 S2: the host's tile when an instruction comes (a base action's default / "여기" uses it)
    private static HostOrder HostTileNow(World server, Entity player, HostOrder o)
    {
        if (o != null && o.Unix == 0) o.Unix = UnixNow;
        try { if (server != null && AIBody.HostEntity(server) != Entity.Null) { var t = AIBody.TileOf(AIBody.HostPosition(server, player)); o.HasHostTile = true; o.HostX = t.x; o.HostY = t.y; } }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: host tile of an instruction failed", e); }
        return o;
    }
    // The tile a base action's at names, and where that is (not Resolved: why it could not be read).
    private static BaseAtFact ResolveBaseAt(World server, Entity player, BaseAt at, HostOrder from, out int2 tile)
    {
        tile = int2.zero;
        string kind = at.Kind;
        if (kind == "name" && AIBody.HostName() is string hn && hn != "" && string.Equals(hn, at.Name, StringComparison.OrdinalIgnoreCase)) kind = "host";
        switch (kind)
        {
            case "host":
                if (from != null && from.HasHostTile) { tile = new int2(from.HostX, from.HostY); return new BaseAtFact(BaseAtKind.HostAtOrder, tile.x, tile.y, from.Id); }   // 검수 1 S2
                if (AIBody.HostEntity(server) == Entity.Null) return new BaseAtFact(BaseAtKind.HostAbsent);
                tile = AIBody.TileOf(AIBody.HostPosition(server, player)); return new BaseAtFact(BaseAtKind.HostNow, tile.x, tile.y);
            case "me":
                tile = AIBody.TileOf(AIBody.Pos(server, player)); return new BaseAtFact(BaseAtKind.Me, tile.x, tile.y, name: AIAgent.Cur.Name);
            case "core":
                return new BaseAtFact(BaseAtKind.Core);
            case "tile":
                tile = new int2(at.X, at.Y); return new BaseAtFact(BaseAtKind.Tile, at.X, at.Y);
        }
        var a = AIAgent.Find(at.Name);
        if (a != null && AIPlayerSpikeMod.IsJoined(a))
        {
            tile = AIBody.TileOf(AIBody.Pos(server, AIPlayerSpikeMod.ServerPlayerOf(a))); return new BaseAtFact(BaseAtKind.Member, tile.x, tile.y, name: a.Name);
        }
        return new BaseAtFact(BaseAtKind.UnknownName, name: at.Name);
    }

    // For the field rule (AIBrain) and pathfinding: active avoid zones after expiry pruning.
    public static IReadOnlyList<AvoidZone> AvoidZonesNow()
    {
        var list = AvoidSync();
        PruneAvoid(list, checkMainBase: true);
        return list.Zones;
    }
    // 기억 SQLite B6 W12: the list was read for this world already (AvoidSync loads it on its first use; the attach snapshot
    // waits for that and never reads the file earlier itself)
    internal static bool AvoidLoadedFor(string world) => world != null && S.AvoidWorld == world;

    // The bag count of an item by its ObjectID name (0 when unknown).
    private static int BagCount(Dictionary<ObjectID, int> bag, string item)
        => AIGoals.TryItemPublic(item, out ObjectID id, out _) && bag.TryGetValue(id, out int n) ? n : 0;

    private static int BagCount(World server, Entity player, string item)
        => Enum.TryParse(item ?? "", out ObjectID id) && AIBody.InventoryCounts(server, player).TryGetValue(id, out int n) ? n : 0;

    // For the candidate builder (stage 2): the current character's secondary goals with the bag now. Have = the item's
    // count in the whole carried slot buffer (AIBody.InventoryCounts: main inventory, worn gear and the slots past the main
    // inventory — like the gather goal's count, not the 가방 line's main inventory); Filled = reached once, kept until the
    // list changes.
    public static List<ExtraGoalView> ExtraGoalsNow(World server, Entity player)
    {
        if (S.Extra.Count == 0) return new List<ExtraGoalView>();
        var bag = AIBody.InventoryCounts(server, player);
        return S.Extra.View(item => BagCount(bag, item));
    }

    // What the exploration that runs is after: the secondary goals not filled, with how many are missing, then the raw materials the plan was
    // found short of (no number known). why: the words of the answer that set this goal's plan ("" the goal is of another source)
    internal static List<(string item, int? n)> ExploreNeeds(World server, Entity player, out string why)
    {
        why = S.PlanWhy.source != null && S.PlanWhy.source == AIGoals.Goal.source ? S.PlanWhy.why : "";
        var needs = new List<(string item, int? n)>();
        foreach (var x in ExtraGoalsNow(server, player)) if (!x.Filled) needs.Add((x.Item, Math.Max(1, x.Count - x.Have)));
        foreach (string raw in S._lastShortRaw) if (!needs.Exists(x => x.item == raw)) needs.Add((raw, null));
        return needs;
    }

    // The report's "extra" values (have: the whole carried slot buffer, as ExtraGoalsNow), read only; ExtraFill marks the filled ones first.
    internal static void ExtraFill(World server, Entity player) { if (S.Extra.Count > 0) { var bag = AIBody.InventoryCounts(server, player); S.Extra.Fill(item => BagCount(bag, item)); } }
    public static List<ExtraGoalView> ExtraReportFacts(World server, Entity player)
    {
        var src = S.Extra.Items;
        var list = new List<ExtraGoalView>(src.Count);
        if (src.Count == 0) return list;
        var bag = AIBody.InventoryCounts(server, player);
        for (int i = 0; i < src.Count; i++)
        {
            var g = src[i];
            list.Add(new ExtraGoalView { Item = g.Item, Count = g.Count, Have = BagCount(bag, g.Item), Filled = g.Filled, Why = g.Why });
        }
        return list;
    }

    public static string StatusText()
    {
        var l = new List<float>(_lat); l.Sort();
        string med = l.Count > 0 ? $"{l[l.Count / 2]:F1}초" : "-";
        float now = Time.realtimeSinceStartup;
        string mode = Auto ? "켬(알아서)" : Watching ? "지켜보는 중(목표·계획·미룬 지시)" : "끔";
        string down = S._down != null ? $"(지금 쓸 수 없음: {S._down}, {math.max(0f, _retryAt - now):F0}초 뒤 다시 물음)" : "";
        string pend = _pendingTrigger != null ? $", 보류 보고 {_pendingTrigger}({math.max(0f, _retryAt - now):F0}초 뒤)" : "";
        string plan = S.Plan.Active ? $", 계획 {S.Plan.Index + 1}/{S.Plan.Count}단계" : S.Plan.IsHeld ? $", 계획 {S.Plan.Held.Index + 1}/{S.Plan.Held.Steps.Count}단계 붙잡힘" : "";
        return $"위쪽 LLM {mode}{down}(호출 {Calls}, 적용 {Applied}, 버림 {Dropped}, 실패 {Failed}, 지연 중앙값 {med}{(_req != null ? ", 답 기다리는 중" : "")}{pend}{plan})";
    }

    // A host instruction changed state (합의 2; AIHostOrders): logged (ORDER), an event for the next report whatever the
    // mode (재검수 R5) and an "order" event in the experience record (검수 작은 지적 4).
    private static void OnOrderChanged(HostOrder o, string was, string why, string wasSource)
    {
        float now = Time.realtimeSinceStartup;
        if (!o.Open) o.ClosedAt = now;
        AIPlayerSpikeMod.Log($"ORDER {AIAgent.Cur.Name}: host instruction #{o.Id} '{Trim(o.Text, 100)}' {was} -> {o.State} (report #{_reqReport}, {now - o.At:F0}s after it was given): {Trim(why, 160)}");
        if (o.State == "따름" || o.State == "끝남" || o.State == "답함" || o.State == "미룸" || o.State == "막힘" || o.State == "포기" || o.State == "멈춤" || o.State == "밀려남") AddOrderEvent(o, why, wasSource);
        AIExperience.Order(o.Text, was, o.State, why, _reqReport, _reqTrigger, S._orderAbout, extra: AIJoinEnd.OrderIdExtra(o.Id));
    }

    // One instruction closed at join end (Reset): logs ORDER line without queueing an event, and writes session_end record.
    private static void OnOrderClosedAtEnd(HostOrder o, AIJoinEnd.Closed c)
    {
        AIPlayerSpikeMod.Log($"ORDER {AIAgent.Cur.Name}: host instruction #{o.Id} '{Trim(o.Text, 100)}' {c.Was} -> {o.State} (report #{_reqReport}, {c.AgoS:F0}s after it was given): {Trim(c.Why, 160)}");
        if (AIJoinEnd.ShouldRecord()) AIExperience.Order(o.Text, c.Was, o.State, c.Why, _reqReport, AIJoinEnd.Trigger, null, "game", AIJoinEnd.CloseExtra(c, _reportId), noLoad: true);
    }

    // 접속 끝 지시 처리: this join reached Walking (AIPlayerSpikeMod, as the stage becomes Walking); Reset writes session_end for it
    public static void MarkJoined() => S.Join.Set();

    private static void SetOrder(HostOrder o, string st, string note, string why) => AIHostOrders.Change(o, st, note, why, OnOrderChanged);

    // 실기 D13: the host said an open request again and the repeat took its place: the plan steps and the goal bound to the
    // earlier one's explicit limit (max_order) and the limits themselves follow the repeat's id.
    private static void OnOrderReplaced(HostOrder was, HostOrder now)
    {
        S.Plan.RenameOrder(was.Id, now.Id);
        var g = AIGoals.Goal;
        if (g != null && g.maxOrder == was.Id) g.maxOrder = now.Id;
        try { AIExpedition.OrderRenamed(was.Id, now.Id); } catch (Exception e) { AIPlayerSpikeMod.LogError("planner: order rename failed", e); }
        AIPlayerSpikeMod.Log($"ORDER {AIAgent.Cur.Name}: host instruction #{was.Id} said again as #{now.Id}: #{now.Id} takes its place ({now.State}{(now.Source != null ? $", carried by {now.Source}" : "")})");
    }

    public static void Enable(World server, Entity player)
    {
        TurnOn("/ai goal 알아서");
        AIPlayerSpikeMod.Reply($"AI 알아서 모드에서 {AIAgent.Cur.Name}이 다음 목표를 정하고 스크립트가 행동을 실행합니다. /ai stop 으로 끕니다.");
        Report(server, player, "auto_on");   // also under a goal now: the upper LLM looks at it (합의 2·3)
    }

    private static void TurnOn(string why)
    {
        Auto = true;
        S._down = null; S._downTold = false; _retryAt = -1f;
        AIPlayerSpikeMod.Log($"PLANNER: auto on ({why})");
    }

    // The host spoke to this member in chat (a line with its @mention or @모두; AIPlayerSpikeMod.TryHandleMention, which
    // put the line into Chat). Reported now whatever the mode (auto stays as it is); a goal the answer sets keeps the
    // upper LLM watching while it runs.
    public static void OnHostSaid(World server, Entity player, string text, int lineSeq = 0, bool direct = true)
    {
        float now = Time.realtimeSinceStartup;
        // TEST ONLY /ai upper off (검수 반영 5): the host's words of the off time are thrown away — no instruction is
        // kept, the line is not new for a later report, and the host is told (there is no other answer in the chat)
        if (AITestControl.UpperOff)
        {
            S._chatSeen = Chat.LastSeq;
            AIPlayerSpikeMod.Log($"TEST-ONLY upper off: host words dropped (no instruction kept, no upper-model call): '{Trim(text, 160)}'");
            AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name}: 위쪽 LLM이 꺼져 있어 이 말은 전하지 않고 버림(다시 켜도 전해지지 않음). 켜기: /ai upper on");
            return;
        }
        AIVitals.GraveHelpHeard(text, direct);   // 무덤 도움 요청 ((라) 2026-11-16): the host's line naming this member (not only @모두) is the reply to its open help requests
        S.HostOrderSeq++; S._hostAskedAgain = false; S._hostTries = 0;
        // a new instruction does not overwrite an earlier open one (재검수 R3); the same words again replace it (실기 D13)
        S.Orders.Add(HostTileNow(server, player, new HostOrder { Id = S.HostOrderSeq, Text = text, At = now, State = "받음", Line = lineSeq > 0 ? "chat#" + lineSeq : "", ChatSeq = lineSeq > 0 ? lineSeq : 0 }), OnOrderChanged, OnOrderReplaced);
        AIPlayerSpikeMod.Log($"PLANNER: host said '{Trim(text, 160)}' (instruction #{S.HostOrderSeq}, open {S.Orders.OpenAll().Count}){(_req != null ? $" (report #{_reqReport} on the way; this one waits)" : "")}");
        // the upper LLM cannot answer for now: the host hears it (검수 F7); the words wait for the retry time
        if (S._down != null && now < _retryAt)
            AIPlayerSpikeMod.Reply($"[{AIAgent.Cur.Name}] 지금 위쪽 LLM을 쓸 수 없음({Trim(S._down, 80)}). 약 {math.max(1f, math.ceil((_retryAt - now) / 60f)):F0}분 뒤 이 말에 답합니다.", ChatKind.Error);
        Report(server, player, "host_said");
    }

    // 기지범위LLM S4 C6 (설계 9.2 · 9.3): the mod's own words in a member's name (the base area's questions, 'answer received', the
    // place told again when the upper LLM cannot) — the same as that member's say (the shared talk and the chat line, whole)
    public static void SayFor(AIAgent a, string text)
    {
        if (a == null || string.IsNullOrEmpty(text)) return;
        using (AIAgent.Enter(a)) Say(text);
    }
    // 기지범위LLM S4 C6 (설계 9.3 N2): whether this member's upper LLM can take a host line now — not off (TEST ONLY /ai upper off),
    // not down before its retry time (the two cases OnHostSaid tells the host the line is dropped / answered later)
    public static bool UpperUsable() => !AITestControl.UpperOff && !(S._down != null && Time.realtimeSinceStartup < _retryAt);
    internal static bool IsUpperDown => S._down != null;

    // A member's say goes into the shared talk (and the chat window). 채팅-글자수 (2026-11-23, user: "대화는 그냥 다 잘리지
    // 않게"): the whole say everywhere — the chat window wraps a long line, and the shared talk the others read is not cut
    // (it was cut at 80 + "…" before)
    private static void Say(string say)
    {
        Chat.Add(Time.realtimeSinceStartup, AIAgent.Cur.Id, AIAgent.Cur.Name, null, false, say, AIExperience.ChatExtra(say, AIExperience.TileNow()), unix: UnixNow, timelineSeq: AITimelineSeq.Next());
        AIPlayerSpikeMod.Reply($"[{AIAgent.Cur.Name}] {say}", ChatKind.Say);
        AIExperience.ChatSaid(say, _reqTrigger, S._ansAbout);
    }

    public static void Disable(string why, World server = null, Entity player = default, long stopCauseSeq = 0, bool hadCancelledGoal = false)
    {
        S._down = null; S._downTold = false;
        _pendingTrigger = null;
        _askedAgain = false;
        S._pendingIsReask = false;
        S._pendingIsBackoff = false;
        S.JoinStart.Clear();
        S.LightweightWake.Clear();
        var st = S;
        bool hadGoal = hadCancelledGoal || (AIBrain.Goal != null && AIBrain.Goal.IsReal);
        S.Idle.Stop("호스트가 멈춤");   // 실행층 정비 ① 커밋 6: no idle work after /ai stop
        S._startCurrent = false; S._shareFrontPending = false;
        HostHeldRelease("stop");
        var stopped = AIPlanStop.Apply(st.Plan, st.Orders, why, OnOrderStopped, ref st._owedPlanTrigger, ref st._planEndedSource, ref st._planNext, ref st.HeldWatch, out bool stoppedAny);
        OnPlanEndedRetreat();
        OnPlanEndedPrecisionTactic();
        OnCoopPeerLeftHold(AIAgent.Cur?.Id);
        if (stoppedAny || hadGoal)
        {
            long seq = stopCauseSeq > 0 ? stopCauseSeq : AITimelineSeq.Next();
            AddEventRecord(EventRecord.SessionHostStopped(stopped.Why, stopped.ClosedIds, stopped.HadPlan, UnixNow, AIBrain.GoalRevision, timelineSeq: seq), force: true);
            AIPlayerSpikeMod.Log($"PLANNER: {AIAgent.Cur.Name} stopped by the host ({why}): {AIPlanStop.EventText(stopped.Why, stopped.ClosedIds, stopped.HadPlan) ?? "독립 목표 취소"}");
        }
        S.PlanDrop.Clear();
        S._fullRejected = null;
        S.RootPlantConfirm.Clear();
        S.LastDecision?.PartialRejects?.Clear();
        if (!Auto && S.Delivery == null) return;
        Auto = false;
        if (S.Delivery != null) { Dropped++; AIPlayerSpikeMod.Log($"PLANNER: request dropped ({why})"); SettleDelivery(SettleMode.Lost); }
        _pendingTrigger = null;
        AIPlayerSpikeMod.Log($"PLANNER: auto off ({why})");
    }

    // A host /ai goal (AIGoals.SetGoal source "host"): it is the host's instruction now; with the upper LLM on it is
    // reported (host_goal) so the LLM answers and keeps looking at it (it may put it off, 합의 2).
    public static void OnHostGoal(World server, Entity player, AIGoal goal)
    {
        var goalRef = StepRefFact.Of(goal.Ref); string text = goalRef.Text;   // the goal as the host set it (the event keeps these values)
        if (_hostGoOn) { AIPlayerSpikeMod.Log($"PLANNER: host store goes on to its next share ('{text}') — the same host order, no host_goal report"); return; }   // 상자분류정리 K5 재검수 B'5
        if (_req != null) AIPlayerSpikeMod.Log($"PLANNER: host set a goal ('{text}') while report #{_reqReport} is in flight; its answer will be stale");
        S.HostOrderSeq++; S._hostAskedAgain = false; S._hostTries = 0; S.HeldWatch = false;
        HostHeldRelease("host_goal");   // 안 쓰는 물건 정리 X2 (design 2-9)
        OnCoopPeerLeftHold(AIAgent.Cur?.Id);
        // the instructions the plan put down was following are put off (still open in the report); the host goal is the
        // latest now
        if (S.Plan.Keeps) S.Orders.PutOff(S.Plan.KeepsSource, null, "호스트가 /ai goal로 다른 목표를 걸어 미뤄짐", "host /ai goal", OnOrderChanged);
        foreach (var o in S.Orders.Carried("host")) SetOrder(o, "멈춤", "호스트가 새 /ai goal로 바꿈", "host /ai goal");   // the host goal it replaces
        S.Orders.Add(HostTileNow(server, player, new HostOrder { Id = S.HostOrderSeq, Text = "/ai goal " + text, At = Time.realtimeSinceStartup, State = "따름", Note = "호스트가 직접 목표로 걸었음", Source = "host", IsCmd = true, Goal = OrderGoalOf(AIGoals.Goal), Line = "cmd#" + AIPlayerSpikeMod.HostCommandSeq }), OnOrderChanged, OnOrderReplaced);   // 검수 2 N1: one /ai command, every member it named
        if (S.Plan.Active) { string stopSrc = S.Plan.Source; S.Plan.Stop("호스트가 /ai goal로 목표를 걸었음"); OnPlanEndedRetreat(stopSrc); OnPlanEndedPrecisionTactic(stopSrc); FacilityReleaseSpills(); S._planNext = false; S._startCurrent = false; S._shareFrontPending = false; }
        else if (S.Plan.IsHeld) { string heldSrc = S.Plan.Held.Source; S.Plan.ReleaseHeld(AIStepResult.DroppedWhy("호스트 /ai goal", S.Plan.Held.Result)); OnPlanEndedRetreat(heldSrc); OnPlanEndedPrecisionTactic(heldSrc); S.HoldLine = default; }
        AddEventRecord(EventRecord.OrderHostGoalSet(S.HostOrderSeq, goalRef, UnixNow, AIBrain.GoalRevision), force: false);
        Report(server, player, "host_goal");   // a goal is running now: watched whatever the mode
    }

    // A goal end that was not decided at its place (a code step passed over as done, a host store going on, a K3 decision's no): done
    // (goal_done …) or blocked (goal_stalled), through the one place (Settle)
    public static void OnGoalEnded(World server, Entity player, string trigger, string goalText, string why, string source, int goalRev = 0)
    {
        var path = trigger == "goal_stalled" ? StepPath.ExecBlocked : StepPath.Finished;
        Settle(server, player, DecideNow(new StepEndIn { Path = path, Step = goalText, Source = source, Detail = why, EndWhy = why, DoneN = -1, GroundCut = -1, HeldCut = -1, GoalRev = goalRev }));
    }

    // The upper LLM can be asked now: not down (limit, login, bridge) before its retry time, not the test hold, not
    // switched off for a test (/ai upper off).
    private static bool UpperAskable(float now) => !AITestControl.Held && !AITestControl.UpperOff && !(S._down != null && now < _retryAt);

    // 재실기 N7: the plan waiting after a step (Plan.Paused) goes on to its next step when the report sent for it was
    // answered without replacing the plan (keep, ask, a refusing hold, a set none of whose steps could be taken), when
    // that report failed or its answer was dropped, or when no answer came in time (AIPlanRules.PauseEnds). A set or a
    // stopping hold already replaced or stopped the plan (Paused is gone with it). answered: the report whose answer or
    // failure was just handled, or -1 (the per-tick time check).
    internal static void PauseSettle(int answered, float now)
    {
        if (S.Plan.Paused == null) { S._pauseReport = 0; return; }
        if (!AIPlanRules.PauseEnds(true, S._pauseReport, answered, now - S._pausedAt)) return;
        bool late = answered != S._pauseReport || S._pauseReport == 0;
        S.Plan.Resume(); S._pauseReport = 0;
        if (AIGoals.Goal.IsReal) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: the wait after step {S.Plan.Index + 1} ends; another goal runs, the plan stays"); return; }
        S._planNext = true;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: {(late ? $"no answer in {AIPlanRules.PauseMaxSeconds:F0}s" : $"report #{answered} settled without a new plan")}; next '{S.Plan.Rest()[0].Text}' starts");
        AddEventRecord(EventRecord.PlanPauseEnd(S.Plan.Index + 1, S.Plan.Count, StepRefFact.Of(S.Plan.Rest()[0]), late, S.Plan.Source, UnixNow, AIBrain.GoalRevision), force: true);
    }

    // K3, K5 and K5b N3 route the received first step on the next tick. An existing goal ends in ReceiveFailed's order.
    private static bool DeferReceivedFirstStep(World server, Entity player, float now, string endReason, string cancelReason, string stopReason)
    {
        bool ran = AIBrain.Goal.IsReal;
        foreach (var action in AIPlanReceive.FailSteps(ran))
            switch (action)
            {
                case AIPlanReceive.FailStep.EndGoal: AIGoals.ClearGoal(new GoalEnd(endReason, "cancelled") { By = EndBy.Upper, ByAnswer = true }); break;
                case AIPlanReceive.FailStep.CancelChoices: AIBrain.CancelPendingChoices(cancelReason); break;
                case AIPlanReceive.FailStep.StopBody: AIBody.Stop(server, player, now, stopReason, true); break;
            }
        S._startCurrent = true;
        return ran;
    }

    // Initial preparation for a newly advanced, moved or already selected step.
    private enum StepStart { Handled, Rejected, Ready }
    private static (StepStart outcome, string reason) PreparePlannedStep(World server, Entity player, float now, ref PlanStep st, bool restartCurrent = false)
    {
        AIStepRefusal.Clear();   // the refusal marks StepCannotStart reads are this step's check's only
        string invalidTake = TakeForInvalidUseWhy(st);
        if (invalidTake != null) return (StepStart.Rejected, invalidTake);
        if (!restartCurrent && !IsInvalidUseStep(st))
        {
            // G5 / R3: settle a departure's deposits. D-S1 rule 6: return with a full bag.
            st = ShareBeforeStep(server, player, st, S.Plan.IsFirst(st));
            st = DeferReturnBefore(server, player, st);
        }
        // K3 passes over a chest craft while another member is placing at its base, and a place left without its chest. K5 may replace st with a role chest route.
        // K5b N3 checks the resulting store for another member's share. A take the preparation before it filled is passed over.
        if (CoveredTakeGate(server, player, st) || ChestStepGate(server, player, st) || TidyGate(server, player, ref st, now)
            || StoreRouteGate(server, player, ref st, now) || OwedStoreGate(server, player, st))
            return (StepStart.Handled, null);

        // A step put in by code keeps the old walk through its goal check.
        if (!restartCurrent) S._shareWalkDirty = true;
        AIStepShort.Clear();
        AIStepRefusal.Clear();
        string bad = CheckGoal(server, player, st, st.GoalCount);
        if (bad == null) bad = TakeForInvalidUseWhy(st);
        if (restartCurrent) S._shareWalkDirty = true;
        string kind = S.Plan.KindOf(st);
        // R1: a soft deposit/tidy rejection skips the step before the caller tries C5 or holds the plan.
        if (bad != null && AIPlanShare.Soft(kind))
        {
            SoftSkip(server, player, st, kind, "시작할 수 없음 — " + bad);
            return (StepStart.Handled, null);
        }
        return bad == null ? (StepStart.Ready, null) : (StepStart.Rejected, bad);
    }

    // The next step of the plan (from Tick, the frame after the step before ended). It is checked like a goal of an
    // answer now; one that cannot start holds the plan at it and asks at once (plan_step_failed, StepCannotStart). The host
    // instructions the plan carried are stuck (막힘, still open: 실게임4 K2).
    private static void StartNextStep(World server, Entity player, float now)
    {
        if (!S.Plan.Active || AIBrain.Goal.IsReal) return;   // stopped meanwhile, or another goal came
        if (AIDetonate.LockedFor(AIAgent.Cur) || AIWarpRuntime.IsTeleportLockedFor(AIAgent.Cur)) { S._planNext = true; return; }   // 시한 잠금: the step waits (AIPlanLockGate.Tick → Wait), it starts on a tick after the lock
        if (AIGearSets.Filling) { S._planNext = true; return; }   // a gear swap waits for its confirmation: the step waits the same way
        if (AIGearSets.PickOnly(S.Plan.RestartStep) && AIBrain.IsIdleDepositInFlight()) { S._planNext = true; return; }   // the fill of its set begins when the deposit has ended
        // keep on a held step: that step starts again as at its first start (no Advance) while it is still the step now
        var restart = S.Plan.RestartStep;
        int restartDone = S.Plan.RestartDone;
        S.Plan.ClearRestart();
        bool isRestart = restart != null && ReferenceEquals(S.Plan.Current, restart);
        var st = isRestart ? S.Plan.Current : S.Plan.Advance();
        if (st == null) return;
        if (isRestart && restartDone > st.UseDone && st.Do == AIGoalKinds.Of(GoalKind.Use).WireName)
            st.UseDone = restartDone;
        var (outcome, bad) = PreparePlannedStep(server, player, now, ref st);
        if (outcome == StepStart.Handled) return;
        if (outcome == StepStart.Rejected)
        {
            // 실행층 정비 ① 커밋 5 (5-3 자리 2): a short step gets one more P1 · P2 first (C5, once); a give is short only with its recipient in view
            if (AIStepShort.Marked && C5Fill(server, player, st, bad)) { StartCurrentStep(server, player, now); return; }
            StepCannotStart(server, player, now, st, bad, false);
            return;
        }
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}' starts");
        if (st.Do == AIGoalKinds.Of(GoalKind.Pickup).WireName) FacilityClaimSpills(S.Plan.Source);
        SetGoalFrom(server, player, st, st.GoalCount, S.Plan.Source);
        ApplyStepExtras(st);   // 채집 손 규칙 K1
    }

    // The 'cannot start' branch of a plan step (StartNextStep after Advance; 커밋 5: a received plan's first step and a step put
    // in front by code, without Advance): its result (Settle) holds the plan at it and reports — queued when inside Apply (지킬 것 6)
    private static void StepCannotStart(World server, Entity player, float now, PlanStep st, string bad, bool queue, ChestBlock block = null)
    {
        BagTidyMissing(st, bad);   // 안 쓰는 물건 정리 X2b (M5): BAGTIDY-MISSING when a tidy put the item in within the hour
        var mark = AIStepRefusal.Take();   // the step's check's marks, read once (cleared)
        if (mark.Met) { StepMet(server, player, st, bad, queue); return; }   // its aim already holds: done, not blocked
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}' cannot start: {bad}");
        var r = DecideNow(new StepEndIn { Path = StepPath.CannotStart, Step = st.Text, Source = S.Plan.Source, GoalDo = st.Do, Where = st.Where,
            Why = block?.Kind ?? (mark.Kind != StepWhy.None ? mark.Kind : (mark.WhereBound ? StepWhy.WrongWhere : StepWhy.None)), Detail = bad, DoneN = -1, GroundCut = -1, HeldCut = -1,
            Ended = EndedGoal.Of(st), Shown = StepShown(st), MoveBlocked = block?.MoveBlocked ?? false, RelatedItems = mark.RelatedItems });
        AIExperience.StepNotStarted(server, player, st, r);   // a step that never started is a goal run of 0 s too (the experience shows it)
        Settle(server, player, r, queue);
    }

    // The answer's "step" with keep / ask (2026-11-08 목표계층): count changes the current gather/craft step's quantity
    // (more farming, or a lower count down to what is already acquired: the program completes the step then); stop ends
    // the current step now through the same path as a completed step (the plan goes on, the last step reports). A step the
    // game cannot take goes in the next report's last_answer_rejected. Returns what was done (for tests and the log).
    // review 막음-1 (2026-11-08): bound = the answer comes for a report (reported = the step that report showed). When the
    // plan moved on while the answer was in flight (the step completed, another step or goal started), the step answer
    // is not applied to the new step: it is named in the next report's last_answer_rejected. Direct calls (tests, no
    // report) pass bound = false.
    internal static string ApplyStep(World server, Entity player, float now, int count, bool stop, AIGoal reported = null, bool bound = false)
    {
        var g = AIGoals.Goal;
        if (bound && !ReferenceEquals(g, reported))
        {
            string then = reported != null && reported.IsReal ? $"'{reported.Text}'" : "단계 없음";
            NoteRejected($"step{(stop ? ".stop" : $".count {count}")}: 보고 뒤 단계가 바뀌어 적용하지 않음(보고 때 {then}, 지금 {(g.IsReal ? $"'{g.Text}'" : "단계 없음")})");
            return "refused: step changed";
        }
        if (stop)
        {
            if (!g.IsReal) { NoteRejected("step.stop: 지금 단계가 없음"); return "stop refused: no step"; }
            // review 고칠 것-4: like the program's completion, a stop waits through a close fight (the swing or retreat is
            // not cut); it is applied when the fight ends, and dropped if the step changes meanwhile (TickPendingStop)
            if (AIBrain.InCombatNow)
            {
                S._pendingStop = g; S._pendingStopReport = _reqReport; S._pendingStopSent = false;
                AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} step.stop for '{g.Text}' held until the close fight ends");
                AddEventRecord(EventRecord.PlanStepStopPending(StepRefFact.Of(g.Ref), g.source, _reqReport, UnixNow, AIBrain.GoalRevision), force: true);
                return "stop pending: fight";
            }
            EndByStop(server, player, now, g, _reqReport);
            return HasPendingStopFor(g) ? "stop pending" : "stopped";
        }
        if (count == -1) return "nothing";
        bool countable = AIGoals.StepAcquired(server, player, out long acquired, out _);
        string why = AIStepRules.CountCheck(g.IsReal, countable, acquired, count, g.maxCount);
        if (why != null) { NoteRejected($"step.count {count}: {why}"); return "count refused: " + why; }
        int was = g.count;
        if (was == count) return "count unchanged";
        g.count = count;
        AIBrain.GatherMoreCount(server, player, count);   // gathermore: at or under the progress the step ends at the next check, over it the keep-going waits for the new count
        if (S.Plan.Owns(g.source) && S.Plan.Current != null) S.Plan.Current.Count = count;
        AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} step.count {was} -> {count} for '{g.Text}' (acquired {acquired})");
        AddEventRecord(EventRecord.PlanStepCountChanged(StepRefFact.Of(g.Ref), was, count, acquired, g.source, _reqReport, UnixNow, AIBrain.GoalRevision), force: true);
        return $"count {was}->{count}";
    }

    internal static bool HasPendingStopFor(AIGoal g) => g != null && g.IsReal && ReferenceEquals(S._pendingStop, g);
    internal static bool HasSentPendingStopFor(AIGoal g) => HasPendingStopFor(g) && S._pendingStopSent;

    private static void EndByStop(World server, Entity player, float now, AIGoal g, int report)
    {
        if (AIBrain.IsDirectGoal(g.kind)) { EndDirectByStop(server, player, now, g, report); return; }
        var stopped = StepRefFact.Of(g.Ref); string text = stopped.Text, source = g.source;
        S._pendingStop = null; S._pendingStopSent = false;
        AIPlayerSpikeMod.Log($"PLANNER: report #{report} step.stop: '{text}' ended by the upper LLM");
        AddEventRecord(EventRecord.PlanStepStopped(stopped, source, report, UnixNow, AIBrain.GoalRevision), force: true);
        var drop = AIInventory.DropFor(g);
        if (drop != null && (drop.Pending || drop.Unconfirmed))
        {
            AIBody.Stop(server, player, now, "위쪽 LLM이 내려놓기 확인을 중단함", hard: true);
            AIGoals.EndUnconfirmedDrop(server, player, now, report);
            return;
        }
        var endIn = AIGoals.EndIn(StepPath.UpperStop, "위쪽 LLM이 이 단계를 끝냄(step.stop)", ExpRun.UpperStopWhy);
        endIn.AnswerReport = report;
        AIGoals.EndGoal(server, player, now, endIn, EndOrder.ClearStopReport, "위쪽 LLM이 단계를 끝냄");
    }

    // Cancels only the running direct skill of a direct goal and settles through craft; defers while combat, another skill, or a closing tail runs.
    // A look / sort_chest goal walking toward its chest by the destination approach: that walk is let go first, so the stop settles now.
    private static void EndDirectByStop(World server, Entity player, float now, AIGoal g, int report)
    {
        bool directRunning = AIBrain.IsDirectSkillRunningFor(g.kind, AIGoals.GoalRevision);
        if (!directRunning) AIBrain.ReleaseDirectChestApproach(server, player, now);
        bool otherRunning = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running && !directRunning;
        if (AIBrain.InCombatNow || AICombatChoices.On || otherRunning)
        {
            if (!ReferenceEquals(S._pendingStop, g))
            {
                S._pendingStop = g; S._pendingStopReport = report; S._pendingStopSent = false;
                AIBrain.CancelPendingChoices("step.stop pending");
                AIBrain.StepScriptDropPicks("step.stop pending");
                AIPlayerSpikeMod.Log($"PLANNER: report #{report} step.stop for '{g.Text}' held until the running skill ends");
                AddEventRecord(EventRecord.PlanStepStopPending(StepRefFact.Of(g.Ref), g.source, report, UnixNow, AIBrain.GoalRevision), force: true);
            }
            return;
        }
        AIBrain.CancelPendingChoices("step.stop");
        AIBrain.StepScriptDropPicks("step.stop");
        if (directRunning)
        {
            if (!S._pendingStopSent)
            {
                S._pendingStop = g; S._pendingStopReport = report; S._pendingStopSent = true;
                AIBody.Stop(server, player, now, "상위 중단", hard: false);
            }
            if (AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running) return;
        }
        var stopped = StepRefFact.Of(g.Ref); string text = stopped.Text, source = g.source;
        S._pendingStop = null; S._pendingStopSent = false;
        AIPlayerSpikeMod.Log($"PLANNER: report #{report} step.stop: '{text}' ended by the upper LLM");
        AddEventRecord(EventRecord.PlanStepStopped(stopped, source, report, UnixNow, AIBrain.GoalRevision), force: true);
        AIBrain.CraftScriptSettleDirectStop(server, player, now, report);
    }

    // What a hold answer means (AIPlanRules.Hold, 재실기 N6), read before the answer's order changes the latest
    // instruction (Apply): was that instruction still new, and does a goal or plan run?
    private static HoldMeaning HoldMeaningNow(string order)
    {
        var lo = S.Orders.Latest;
        // 검수 G3: the ① idle work is work running too — a hold declining the host's new request leaves it going (as keep)
        return AIPlanRules.Hold(order, lo != null && AIPlanRules.OrderApplies(S._reqOrderSeq, lo.Id), lo?.State, AIGoals.Goal.IsReal || S.Plan.Active || S.Plan.IsHeld || S._planNext || S.Idle.Active);
    }

    // A hold answer. Refuse: the host's new request is declined (the answer's order field already made it 미룸 / 포기);
    // the goal / plan that was running before it goes on, untouched. Stop (검수 B1): the current goal / plan is put down
    // and the member stands; the host's instruction is not wiped, it stays put off (미룸). Either way the member stays
    // watched (2-minute look and triggers) so it can come back to the put-off request (every hold, on purpose: 재검수 R4,
    // user decision 3d).
    private static void ApplyHold(World server, Entity player, float now, PlanAnswerJ a, HoldMeaning meaning, HostOrder lo, float secs, string recall, PlanAnswer an = null)
    {
        if (meaning == HoldMeaning.Refuse)
        {
            OwedSettle("keep", false, now);   // the goal / plan goes on, as with keep
            Applied++;
            AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, "hold-refuse", "", a.why, a.say, "", secs, recall, S._ansAbout);
            var rk = AIGoals.Goal.IsReal ? HoldRunningKind.Goal : S.Plan.Active ? HoldRunningKind.Plan : HoldRunningKind.Other;
            AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} hold declines host instruction #{lo?.Id} (now {lo?.State}); {(rk == HoldRunningKind.Goal ? $"'{AIGoals.Goal.Text}'" : rk == HoldRunningKind.Plan ? $"계획 {S.Plan.Index + 1}/{S.Plan.Count}단계" : "하던 일")} goes on");
            AddEventRecord(EventRecord.OrderHoldRefused(lo, _reqReport, a.why, rk, rk == HoldRunningKind.Goal ? StepRefFact.Of(AIGoals.Goal.Ref) : StepRefFact.None, rk == HoldRunningKind.Plan ? S.Plan.Index + 1 : 0, rk == HoldRunningKind.Plan ? S.Plan.Count : 0, UnixNow, AIBrain.GoalRevision), force: true);
            ApplySurfaceTactic(server, player, an, S.Plan.KeepsSource ?? (AIGoals.Goal.IsReal ? AIGoals.Goal.source : null), false);
            S.HeldWatch = true;
            return;
        }
        OwedSettle(a.decision, false, now);
        Applied++;
        AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, "", a.why, a.say, "", secs, recall, S._ansAbout);
        string planSrc = S.Plan.KeepsSource, goalSrc = AIGoals.Goal.IsReal ? AIGoals.Goal.source : null;
        if (S.Plan.Active) { S.Plan.Stop($"hold: {a.why}", _reqReport, "hold"); FacilityReleaseSpills(); }   // plan.stopped.why points to this answer in last_decision
        else if (S.Plan.IsHeld) { S.Plan.ReleaseHeld(AIStepResult.DroppedWhy("hold", S.Plan.Held.Result)); S.HoldLine = default; }
        OnPlanEndedRetreat();
        OnPlanEndedPrecisionTactic();
        S._startCurrent = false; S._shareFrontPending = false;
        if (AIGoals.Goal.kind != GoalKind.None)
        {
            AIGoals.ClearGoal(new GoalEnd(ExpRun.UpperHoldWhy + a.why, "cancelled") { By = EndBy.Hold, Said = "", ByAnswer = true });
        }
        else
        {
            AIBrain.CancelPendingChoices("upper LLM hold");
            AIBrain.StepScriptDropPicks("upper LLM hold");
        }
        AIBody.Stop(server, player, now, "위쪽 LLM이 멈춤", true);
        if (AIBrain._sd) { AIBrain._sd = false; AIBrain.Revision++; }
        bool loFollows = lo != null && AIPlanRules.OrderApplies(S._reqOrderSeq, lo.Id) && !AIPlanRules.HoldPutsOff(a.order);
        S._orderAbout = S._ansAbout;   // the hold's own instruction changes (the goal end above carried none)
        long prevHoldCauseSeq = S._orderCauseSeq;
        if (S.LastDecision != null && S.LastDecision.AppliedSeq > 0) S._orderCauseSeq = S.LastDecision.AppliedSeq;
        try
        {
            if (lo != null && AIPlanRules.OrderApplies(S._reqOrderSeq, lo.Id) && AIPlanRules.HoldPutsOff(a.order) && (lo.State == "받음" || lo.State == "따름"))
                AIHostOrders.Change(lo, "미룸", OrderNoteValue.OfAnswer(_reqReport, a.why), "hold: " + a.why, OnOrderChanged);   // the note: this answer
            // the other followed instructions the goal / plan put down carried are put off too (they stay open to come back to)
            S.Orders.PutOff(planSrc, loFollows ? lo : null, OrderNoteValue.OfAnswer(_reqReport, a.why), "hold", OnOrderChanged);   // the note: this answer
            S.Orders.PutOff(goalSrc, loFollows ? lo : null, OrderNoteValue.OfAnswer(_reqReport, a.why), "hold", OnOrderChanged);
        }
        finally { S._orderCauseSeq = prevHoldCauseSeq; S._orderAbout = null; }
        ApplySurfaceTactic(server, player, an, "llm:hold#" + _reqReport, true);
        S.HeldWatch = true;   // every hold, on purpose (재검수 R4, user decision 3d): asked again every 2 minutes until a set or /ai stop
    }

    // review 고칠 것-4: the held step.stop — applied once the close fight is over; dropped when the step changed meanwhile.
    // Called every brain tick next to AIGoals.CheckDone. True when it ended the step.
    public static bool TickPendingStop(World server, Entity player, float now)
    {
        var p = S._pendingStop;
        if (p == null) return false;
        if (!ReferenceEquals(AIGoals.Goal, p) || !p.IsReal)
        {
            S._pendingStop = null; S._pendingStopSent = false;
            AIPlayerSpikeMod.Log($"PLANNER: held step.stop of report #{S._pendingStopReport} dropped: the step changed");
            return false;
        }
        if (AIBrain.InCombatNow) return false;
        EndByStop(server, player, now, p, S._pendingStopReport);
        return !HasPendingStopFor(p);
    }

    // review 작은 것 2: rejection notes of one answer are joined, never overwritten
    internal static string AppendRejected(string was, string why) => string.IsNullOrEmpty(why) ? was : string.IsNullOrEmpty(was) ? why : was + " / " + why;

    private static void NoteRejected(string why)
    {
        NotePartialReject(why);
        AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} not applied: {why}");
    }

    // Back up after a down: report (the goal keeps running meanwhile). A host goal is questioned too now: the upper LLM
    // may put the host's instruction off after dying on it (합의 2). One down is told once (검수 F4): not again when its
    // fight already called (fight_end).
    public static void OnBackUp(World server, Entity player)
    {
        if (!Watching) return;
        if (AIPlanRules.DownTold(AIVitals.Downs, S._downsTold)) { AIPlayerSpikeMod.Log($"PLANNER: back_up not reported (down #{AIVitals.Downs} already told by fight_end)"); return; }
        S._downsTold = AIVitals.Downs;
        string capturedDownGoal = AIVitals.LastDown?.Goal;
        var g = AIBrain.Goal;
        S.DownGoal = !string.IsNullOrEmpty(capturedDownGoal) && capturedDownGoal != AIDownCause.NoGoal
            ? capturedDownGoal
            : (g.IsReal ? g.Text : null);
        S.DownGoalGen++;   // monotonic generation for settlement comparison
        Report(server, player, "back_up");
    }

    // A fight AIExperience recorded ended (no enemy within 7 tiles on screen for 5 s). It is reported once when it ended
    // below half health or with a down in it (AIFightLog.ShouldReport); other fights are not (they reach the next
    // report as recent_fights). The fight itself is the action model's; the upper LLM decides what to do after it.
    public static void OnFightEnded(World server, Entity player, FightRecord f)
    {
        AIBrain.GatherMoreFight(f);   // gathermore: a fight of fight_end's kind stops a step going on past its count (watched or not)
        bool downTold = f.Downs > 0 && AIPlanRules.DownTold(AIVitals.Downs, S._downsTold);
        LowHpFightEnded(server, player, Watching && AIFightLog.ShouldReport(f, downTold));   // a fight_end that goes does low_hp's part
        LowHungerFightEnded(server, player, Watching && AIFightLog.ShouldReport(f, downTold));
        if (!Watching || !AIFightLog.ShouldReport(f, downTold)) { if (Watching && downTold) AIPlayerSpikeMod.Log("PLANNER: fight_end not reported (its down was told by back_up)"); return; }
        if (f.Downs > 0) S._downsTold = AIVitals.Downs;
        S.FightCalls++;
        AIPlayerSpikeMod.Log($"PLANNER: fight_end trigger #{S.FightCalls} (downs {f.Downs}, health {f.EndHp}/{f.MaxHp}, damage {f.Damage}){(_req != null ? $" (report #{_reqReport} on the way; this one waits)" : "")}");
        Report(server, player, "fight_end");
    }

    private static readonly List<GearItem> _gearScratch = new List<GearItem>(16);

    // 2026-11-08 장비 상태 (user: "내구도 30퍼센트 정도에서 하고 부서졌을때도 하고"): a mining tool or melee weapon going under 30%
    // durability calls the upper LLM once (gear_worn), reaching 0 once (gear_broken); repaired back to 30% re-arms it
    // (Core/AIGearWear GearWatch). In a fight the call waits for the fight's end. Not watched: nobody to ask, dropped.
    private static void TickGear(World server, Entity player, float now)
    {
        if (now < S._gearNextAt) return;
        S._gearNextAt = now + 1f;
        try { if (!AIGearState.TryReadInto(server, player, _gearScratch, includeDamage: false)) _gearScratch.Clear(); }
        catch (Exception e) { _gearScratch.Clear(); AIPlayerSpikeMod.LogError("planner: gear read failed", e); return; }
        S.Gear.Observe(_gearScratch, UnixNow);
        if (!S.Gear.HasPendingOrSuppressed) return;
        if (!Watching) { AIPlayerSpikeMod.Log($"PLANNER: gear call not sent (not watching): {S.Gear.PendingCount} pending, {S.Gear.SuppressedCount} held"); S.Gear.DropPending(); return; }
        ReportGearAlerts(server, player, _gearScratch);
    }

    private static void ReportGearAlerts(World server, Entity player, List<GearItem> items)
    {
        if (!S.Gear.TakeWakeEvents(AIBrain.InCombatNow, items, evItem => IsGearCoveredByRepairPlan(evItem.Slot, evItem.ItemId, items), out string trigger, out var evItems, out var newlySuppressed))
        {
            if (S.Gear.Deferred && !S._gearDeferLogged) { S._gearDeferLogged = true; AIPlayerSpikeMod.Log("PLANNER: gear call waits for the fight to end"); }
            if (newlySuppressed != null && newlySuppressed.Count > 0)
            {
                string skipped = string.Join(", ", newlySuppressed.ConvertAll(x => $"{x.ItemId}[슬롯 {x.Slot}] {AIGearWear.Percent(x.AmountAtEvent, x.MaxAtEvent)}%{(x.Broken ? " 부서짐" : " 닳음")}"));
                AIPlayerSpikeMod.Log($"PLANNER: gear alert held (repair planned or healthy spare): {skipped}");
            }
            return;
        }
        S._gearDeferLogged = false;
        if (newlySuppressed != null && newlySuppressed.Count > 0)
        {
            string skipped = string.Join(", ", newlySuppressed.ConvertAll(x => $"{x.ItemId}[슬롯 {x.Slot}] {AIGearWear.Percent(x.AmountAtEvent, x.MaxAtEvent)}%{(x.Broken ? " 부서짐" : " 닳음")}"));
            AIPlayerSpikeMod.Log($"PLANNER: gear alert held (repair planned or healthy spare): {skipped}");
        }
        var ev = new GearAlertEvent { Id = ++S._gearAlertSeq, Unix = UnixNow, TimelineSeq = AITimelineSeq.Next(), GoalRev = AIBrain.GoalRevision, Trigger = trigger, Items = evItems };
        S.GearAlert.Add(ev);
        string summary = string.Join(", ", evItems.ConvertAll(x => $"{x.ItemId}[슬롯 {x.Slot}] {AIGearWear.Percent(x.AmountAtEvent, x.MaxAtEvent)}%{(x.Broken ? " 부서짐" : " 닳음")}"));
        AIPlayerSpikeMod.Log($"PLANNER: {trigger} trigger: {summary}{(_req != null ? $" (report #{_reqReport} on the way; this one waits)" : "")}");
        Report(server, player, trigger);
    }
    private static bool IsGearCoveredByRepairPlan(int slot, string itemId, IList<GearItem> currentItems)
    {
        var g = AIGoals.Goal;
        bool goalIsRepair = g != null && g.IsReal && g.kind == GoalKind.Maintenance && AIMaintenanceRules.InPlace(g.mode);   // both restore the piece
        string goalItem = goalIsRepair && g.item != ObjectID.None ? g.item.ToString() : null;
        int[] activeRepairSlots = goalIsRepair ? AIMaintenance.RemainingRepairSlots() : null;
        var steps = S.Plan.Active ? S.Plan.KeepsSteps() : null;
        int from = S.Plan.Active ? S.Plan.Index : 0;
        return AIGearWear.RepairPlanCovers(slot, itemId, goalIsRepair, goalIsRepair && g.all, goalIsRepair ? g.slot : -1, goalIsRepair ? g.slots : null, goalItem, steps, from, activeRepairSlots, currentItems, goalReinforces: goalIsRepair && g.mode == "reinforce");
    }
    internal static List<GearAlertEvent> TakeGearAlertEvents() => S.GearAlert.Take();

    // 실기 D8: the report on the way was answered and the answer taken (its alerts are done), or it was lost (dropped
    // answer, failure, a cut request): its alerts go back to the next report.
    private static void AlertsSettled(int reportId, bool taken)
    {
        if (taken) S.Failures.Answered(); else S.Failures.Lost();
        AIVitals.GraveHelpAnswered(taken);   // 무덤 도움 요청 ((라) review fix): a reply the report carried closes only with a taken answer
        if (S.PlanDrop.Settled(reportId, taken)) AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: plan_dropped cleared after report #{reportId} (plan ended|stopped)");
        if (taken)
        {
            FindTold(S.FindAlert.Answered());
            S.GearAlert.Answered();
            S.SmeltAlert.Answered();
            S.OverlapAlert.Answered();
            S.CoopAlert.Answered();
            return;
        }
        bool back = S.GearAlert.HasInFlight || S.SmeltAlert.HasInFlight || S.FindAlert.HasInFlight || S.OverlapAlert.HasInFlight || S.CoopAlert.HasInFlight;
        S.GearAlert.Lost();
        S.SmeltAlert.Lost(e => e.DedupKey);
        S.FindAlert.Lost();
        S.OverlapAlert.Lost(UnixNowF);
        S.CoopAlert.Lost();
        if (back) AIPlayerSpikeMod.Log($"PLANNER: report #{reportId} not taken: its gear/smelt/find/overlap/coop alert goes again with the next report");
    }

    // Checks stalled smelt takes and completed smelt loads every 2 seconds.
    private static void TickSmelt(World server, Entity player, float now)
    {
        if (now < S._smeltNextAt) return;
        S._smeltNextAt = now + 2f;
        if (!Watching || AIBrain.InCombatNow) return;
        SmeltStallFact stall = null;
        try { stall = AISmelt.TakeStallReport(); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt stall failed", e); }
        if (stall != null) RequestReplan(server, player, EventRecord.ReplanSmeltTakeStall(stall), aboutGoal: false);
        List<SmeltAlertEvent> ready;
        try { ready = SmeltReadyEvents(server, player); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt ready failed", e); return; }
        if (ready == null || ready.Count == 0) return;
        int goalRev = AIBrain.GoalRevision;
        for (int i = 0; i < ready.Count; i++)
        {
            var ev = ready[i];
            ev.Id = ++S._smeltAlertSeq;
            ev.TimelineSeq = AITimelineSeq.Next();
            ev.GoalRev = goalRev;
            S.SmeltAlert.Add(ev, e => e.DedupKey);
        }
        string text = AIReportWorld.RenderSmeltAlert(ready);
        AIPlayerSpikeMod.Log($"PLANNER: {AISmeltRules.Trigger} trigger: {text}{(_req != null ? $" (report #{_reqReport} on the way; this one waits)" : "")}");
        Report(server, player, AISmeltRules.Trigger);
    }
    internal static List<SmeltAlertEvent> TakeSmeltAlertEvents() => S.SmeltAlert.Take(e => e.Clone(), e => e.DedupKey);

    // ---- 첫채집 3 (user 2026-11-27, work/2026-11/2026-11-27-첫채집-설계.md 3): the host keeps the TellOnly rare finds to break
    // himself; the first sighting in a world is told once (finds-told.json shared by every member), a break on a dug way each time.
    // The words are facts only (user: "말투나 그런거 강제하지 말고"): the upper LLM says them its own way. With the upper LLM off
    // (TEST ONLY /ai upper off) a plain fixed line is said in the member's name instead (HEAD Q2).
    private static readonly Dictionary<string, AIFindTold> _findTold = new Dictionary<string, AIFindTold>();
    private static readonly HashSet<string> _findToldDirtyWorlds = new HashSet<string>(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> _findToldRetryMs = new Dictionary<string, long>(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> _findToldLoadRetryMs = new Dictionary<string, long>(StringComparer.Ordinal);
    private static readonly List<string> _findToldRetryList = new List<string>();
    private static AIReadAhead<AIFindTold> _findToldAhead;
    private static string FindToldPath(string w) => System.IO.Path.Combine(Application.persistentDataPath, "AIPlayers", w ?? "", AIFindTold.FileName);

    internal static void ReadAhead()
    {
        string w = AIPlayerSpikeMod.WorldId ?? "";
        if (string.IsNullOrEmpty(w)) return;
        FindToldReadAhead(w);
        if (AITestSwitches.ChestSortActiveFromFiles()) UnusedReadAhead(w);
    }
    internal static bool ReadAheadSettled(out string why)
    {
        bool ok = AIReadAhead<AIFindTold>.Settle(ref _findToldAhead, AIRecords.Writer, out why);
        ok &= AIReadAhead<GearJudged>.Settle(ref _unusedAhead, AIRecords.Writer, out string why2);
        why = why ?? why2;
        return ok;
    }
    internal static void DropReadAhead()
    {
        _findToldAhead = null;
        _unusedAhead = null;
    }
    private static void FindToldReadAhead(string w)
    {
        if (string.IsNullOrEmpty(w) || _findTold.ContainsKey(w)) return;
        string p = FindToldPath(w);
        if (_findToldAhead != null && _findToldAhead.Key == w && string.Equals(_findToldAhead.Path, p, StringComparison.Ordinal)) return;
        try { _findToldAhead = AIReadAhead<AIFindTold>.StartWork(AIRecords.Writer, w, p, () => ReadFindToldOffMain(p)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: finds-told read could not be started", e); }
    }
    internal static AIFindTold ReadFindToldOffMain(string p)
        => AIFindTold.Parse(AIReadAheadFiles.ReadPrimaryOrTmp(p, AICharLoad.LooksWhole));

    private static AIFindTold FindToldOf(string w)
    {
        w = w ?? "";
        if (_findTold.TryGetValue(w, out var cached)) return cached;
        if (string.IsNullOrEmpty(w)) return AIFindTold.Parse(null);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_findToldLoadRetryMs.TryGetValue(w, out long retryAt) && nowMs < retryAt) return AIFindTold.Parse(null);
        string p = FindToldPath(w);
        FindToldReadAhead(w);   // unless its read runs already
        bool taken = AIReadAheadFiles.TryTakeFor(ref _findToldAhead, AIRecords.Writer, w, p, out var told, out var failed);
        if (!taken && _findToldAhead != null) return AIFindTold.Parse(null);   // still read
        if (told == null)
        {
            _findToldLoadRetryMs[w] = nowMs + 5000;
            AIPlayerSpikeMod.LogError("planner: finds-told read failed (read again in 5 s)", failed);
            return AIFindTold.Parse(null);
        }
        _findToldLoadRetryMs.Remove(w);
        _findTold[w] = told;
        return told;
    }
    private static void FindToldSave(string w, AIFindTold t)
    {
        if (string.IsNullOrEmpty(w) || t == null) return;
        if (!_findTold.TryGetValue(w, out var loaded) || !ReferenceEquals(loaded, t)) return;
        try
        {
            string p = FindToldPath(w);
            string json = t.ToJson();
            _findToldDirtyWorlds.Remove(w);
            _findToldRetryMs.Remove(w);
            AIRecords.Writer.Replace(p, json, AIRecordWriter.Utf8, null, failedPath =>
            {
                if (_findTold.TryGetValue(w, out var cur) && ReferenceEquals(cur, t) && string.Equals(p, failedPath, StringComparison.Ordinal))
                {
                    _findToldDirtyWorlds.Add(w);
                    _findToldRetryMs[w] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000;
                }
            });
        }
        catch (Exception e)
        {
            _findToldDirtyWorlds.Add(w);
            _findToldRetryMs[w] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000;
            AIPlayerSpikeMod.LogError("planner: finds-told write failed", e);
        }
    }
    // Marks confirmed rare-find keys as told and persists finds-told.json once.
    private static void FindTold(List<(int id, int x, int y)> keys)
    {
        if (keys == null || keys.Count == 0) return;
        string w = S.FindAlert.World ?? AIPlayerSpikeMod.WorldId;
        var t = FindToldOf(w);
        if (t.Done(keys, UnixNow)) { FindToldSave(w, t); AIPlayerSpikeMod.Log($"PLANNER: rare_find told: {keys.Count} place(s) written to {AIFindTold.FileName}"); }
    }
    // Drops all unsettled rare-find keys back to their world and clears the member's find queue.
    private static void FindReset()
    {
        var s = S;
        var keys = s.FindAlert.ReleaseAll(out string prevWorld);
        if (keys.Count > 0) { FindToldOf(prevWorld ?? AIPlayerSpikeMod.WorldId).Drop(keys); AIPlayerSpikeMod.Log($"PLANNER: rare_find dropped at the reset, {keys.Count} place(s) owed"); }
        s._findFirstAt = -1f; s._findWaitLogged = false; s._findHoldSince = -1f;
    }

    // Records a first-seen or owed host-kept rare find sighting for this member.
    internal static void FindSeen(ObjectID id, int2 tile, int2 size, bool isNew)
    {
        try
        {
            if (!AIRareKinds.TellOnly(id)) return;
            string w = AIPlayerSpikeMod.WorldId;
            var told = FindToldOf(w);
            var s = S;
            if (s.FindAlert.World != null && s.FindAlert.World != (w ?? "")) FindReset();
            if (!AIRareFinds.TryTake(told, (int)id, tile, isNew, Watching || AITestControl.UpperOff)) return;
            var key = ((int)id, tile.x, tile.y);
            FindAlertEvent ev = null;
            try
            {
                var b = AIBase.WorldBase();
                ev = FindAlertEvent.CreateSeen((int)id, id.ToString(), tile.x, tile.y, size.x, size.y, b.set, b.x, b.y, hasToldKey: true, id: ++s._findAlertSeq, unix: UnixNow, goalRev: AIBrain.GoalRevision, timelineSeq: AITimelineSeq.Next());
                s.FindAlert.World = w ?? "";
                FindQueue(ev);
            }
            catch (Exception e) { s.FindAlert.RemoveStaged(ev); told.Drop(new[] { key }); AIPlayerSpikeMod.LogError("planner: rare find tell failed (the place stays owed)", e); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: rare find tell failed", e); }
    }

    // Records a host-kept rare find broken on a dug route with localized positive bag gains.
    internal static void FindGot(ObjectID id, int2 tile, IReadOnlyList<(ObjectID id, int count)> gains, bool droppedNear)
    {
        try
        {
            var gainFacts = new List<FindGainFact>();
            if (gains != null)
            {
                for (int i = 0; i < gains.Count; i++)
                {
                    if (gains[i].count <= 0) continue;
                    string itemKey = gains[i].id.ToString();
                    gainFacts.Add(new FindGainFact(itemKey, gains[i].count, ItemKo(itemKey)));
                }
            }
            var ev = FindAlertEvent.CreateGot((int)id, id.ToString(), tile.x, tile.y, gainFacts, droppedNear, id: ++S._findAlertSeq, unix: UnixNow, goalRev: AIBrain.GoalRevision, timelineSeq: AITimelineSeq.Next());
            FindQueue(ev);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: rare find got tell failed", e); }
    }

    // Resolves an item's Korean display name at the Unity boundary with fixed-table and ObjectID fallbacks.
    private static string ItemKo(string item)
    {
        try { string t = I2.Loc.LocalizationManager.GetTranslation("Items/" + item, overrideLanguage: "Korean"); if (!string.IsNullOrEmpty(t)) return t; } catch { }
        string g = AIRareFinds.GiveKoOf(item);
        if (g != null) return g;
        string n = AIBasePlanAsk.NameOf(item);
        return string.IsNullOrEmpty(n) ? item : n;
    }
    private static void FindQueue(FindAlertEvent ev)
    {
        var s = S;
        if (s.FindAlert.StagedCount == 0) s._findFirstAt = Time.realtimeSinceStartup;
        s.FindAlert.Stage(ev);
        AIPlayerSpikeMod.Log($"PLANNER: rare_find queued: {AIRareFinds.FormatEventFact(ev)}");
    }

    // Advances staged and pending rare-find alerts on each planner tick.
    private static void TickFinds(World server, Entity player, float now)
    {
        if (_findToldDirtyWorlds.Count > 0)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _findToldRetryList.Clear();
            foreach (string dw in _findToldDirtyWorlds)
                if (!_findToldRetryMs.TryGetValue(dw, out long due) || nowMs >= due)
                    _findToldRetryList.Add(dw);
            for (int i = 0; i < _findToldRetryList.Count; i++)
            {
                string dw = _findToldRetryList[i];
                if (_findTold.TryGetValue(dw, out var ft)) FindToldSave(dw, ft);
                else { _findToldDirtyWorlds.Remove(dw); _findToldRetryMs.Remove(dw); }
            }
        }
        var s = S;
        bool watching = Watching;
        if (s.FindAlert.HasPendingSeenKeys && !watching && !AITestControl.UpperOff) { if (s._findHoldSince < 0f) s._findHoldSince = now; } else s._findHoldSince = -1f;
        if (AIRareFinds.HoldRelease(watching, AITestControl.UpperOff, s._findHoldSince, now))
        {
            var keys = s.FindAlert.DropPendingOnHoldRelease();
            FindToldOf(s.FindAlert.World ?? AIPlayerSpikeMod.WorldId).Drop(keys);
            s._findHoldSince = -1f;
            AIPlayerSpikeMod.Log($"PLANNER: rare_find words waited {AIRareFinds.HoldReleaseSecs:F0}s with nobody watching; {keys.Count} place(s) owed again for a member that can tell");
        }
        var step = AIRareFinds.Next(s.FindAlert.StagedCount, s._findFirstAt, now, AIBrain.InCombatNow, AITestControl.UpperOff, watching);
        if (step == AIRareFinds.TellStep.None || step == AIRareFinds.TellStep.Wait) return;
        if (step == AIRareFinds.TellStep.Combat)
        {
            if (!s._findWaitLogged) { s._findWaitLogged = true; AIPlayerSpikeMod.Log("PLANNER: rare_find waits for the fight to end"); }
            return;
        }
        s._findWaitLogged = false;
        if (step == AIRareFinds.TellStep.Say)
        {
            var keys = s.FindAlert.FlushStagedForSay(out var sayBundle);
            s._findFirstAt = -1f;
            string say = AIRareFinds.FormatBundleSay(sayBundle);
            SayFor(AIAgent.Cur, say);
            AIPlayerSpikeMod.Log($"PLANNER: rare_find said as a fixed line (TEST-ONLY upper off): {say}");
            FindTold(keys);
            return;
        }
        var bundle = s.FindAlert.FlushStagedToPending();
        s._findFirstAt = -1f;
        string text = AIReportWorld.RenderFindBundle(bundle);
        if (step == AIRareFinds.TellStep.Keep) { AIPlayerSpikeMod.Log($"PLANNER: rare_find not reported now (not watching); it goes with the next report: {text}"); return; }
        AIPlayerSpikeMod.Log($"PLANNER: rare_find trigger: {text}{(_req != null ? $" (report #{_reqReport} on the way; this one waits)" : "")}");
        Report(server, player, "rare_find");
    }
    internal static FindEventFacts TakeFindAlertEvents() => new FindEventFacts(S.FindAlert.Take());

    // ---- 실행층 정비 ① 커밋 7 (design 5-6): the steps a set answer left out of the original plan, as a fact (Core/AIPlanDropped)
    internal sealed class DropView { public List<PlanStep> O; public HashSet<PlanStep> ByCode; public List<PlanStep> N; public string From, Progress; public StepRefFact HostGoal = StepRefFact.None; public PlanStep Running; }
    private static DropView DropSnapshot(List<PlanStep> steps)
    {
        var v = new DropView { N = new List<PlanStep>(steps), ByCode = new HashSet<PlanStep>(S.Plan.ByCode) };
        var g = AIBrain.Goal;
        if (S.Plan.Active)
        {
            v.From = AIPlanDropped.FromPlan; v.O = new List<PlanStep>();
            if (S.Plan.Paused == null && S.Plan.Current != null) { v.O.Add(S.Plan.Current); v.Running = S.Plan.Current; }
            v.O.AddRange(S.Plan.Rest());
            if (AITestSwitches.ChestSortActive) { v.O = S.Plan.RouteBack(v.O); if (v.Running != null) v.Running = S.Plan.RouteOriginStep(v.Running); }   // 상자분류정리 K5 재검수 B'6: the LLM's store step, not its route steps
            // a running smelt · take · give · store · drop step's progress (gather · craft: recent_ended, goalcount)
            try
            {
                if (v.Running != null && g.IsReal && S.Plan.Owns(g.source))
                {
                    if (g.kind == GoalKind.Smelt) { AISmelt.StepProgress(out int put, out int got); v.Progress = g.mode == "put" ? $"{put}개분 넣음" : $"{got}개 꺼냄"; }
                    else if (g.kind == GoalKind.Take || g.kind == GoalKind.Give || g.kind == GoalKind.Store || g.kind == GoalKind.Drop)
                    { int n = AIInventory.MovedForGoal(g); v.Progress = $"{n}개 {(g.kind == GoalKind.Take ? "꺼냄" : g.kind == GoalKind.Give ? "건넴" : g.kind == GoalKind.Store ? "넣음" : "내려놓음")}"; }
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("planner: dropped step progress failed", e); }
        }
        else if (S.Plan.IsHeld)
        {
            // a held plan replaced by this set: the held step and the rest (from stopped_plan)
            v.From = AIPlanDropped.FromStopped; v.O = new List<PlanStep> { S.Plan.HeldStep };
            v.O.AddRange(S.Plan.HeldRest());
            if (AITestSwitches.ChestSortActive) v.O = S.Plan.RouteBack(v.O);
        }
        else if (g.IsReal && GoalSource.IsHost(g.source))
        {
            string d = g.kind == GoalKind.Grave ? "recover_grave" : g.kind == GoalKind.Maintenance ? "maintain" : g.kind.ToString().ToLowerInvariant();
            v.From = AIPlanDropped.FromHostGoal; v.HostGoal = StepRefFact.Of(g.Ref);
            v.O = new List<PlanStep> { new PlanStep(d, g.item == ObjectID.None ? null : g.item.ToString(), g.count, g.where, slot: g.slot, mode: g.mode) { Slots = g.slots != null ? (int[])g.slots.Clone() : null, All = g.all } };
        }
        return v;
    }
    private static void DropNote(DropView v, int cut, string src)
    {
        if (v.O == null)
        {
            // nothing to compare with: a new set counts again
            if (S.PlanDrop.Has) AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: plan_dropped cleared after report #{_reqReport} (new set)");
            S.PlanDrop.Clear();
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: dropped by set: none");
            return;
        }
        var dropped = AIPlanDropped.DroppedBySet(v.O, v.ByCode, v.N, cut, out int codeSkipped, out int cutSkipped);
        var texts = dropped.ConvertAll(x => x.Text + (ReferenceEquals(x, v.Running) && v.Progress != null ? $" ({v.Progress})" : ""));
        if (texts.Count == 0)
        {
            S.PlanDrop.Clear();
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: dropped by set: none (from {v.From}) code-steps-skipped={codeSkipped} cut-tail-skipped={cutSkipped}");
            return;
        }
        S.PlanDrop.Set(v.From, _reqReport, dropped, v.Running, v.Progress, src);   // the steps as values (the report draws them; texts: the event and the log)
        AddEventRecord(EventRecord.PlanDropped(v.From, S.PlanDrop.StepRefs(), S.PlanDrop.RunningAt(), S.PlanDrop.Progress, v.HostGoal, src, _reqReport, UnixNow, AIBrain.GoalRevision), force: true);   // the steps as plan_dropped says them
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: dropped by set: {string.Join(" → ", texts)} (from {v.From.Replace('_', ' ')}) code-steps-skipped={codeSkipped} cut-tail-skipped={cutSkipped}");
    }
    // ---- 실행층 정비 ① 커밋 8 (design 5-7): the time a plan stands beside a smelting station, as a fact (Core/AIPlanSmeltWait)
    private static void SmeltWaitNote(World server, Entity player, List<PlanStep> steps)
    {
        List<SmeltWait> waits;
        try
        {
            waits = AIPlanSmeltWait.Waits(steps,
                (st, o) => AISmelt.WaitFacts(server, player, st, o, out float sec, out _, out _, out _) ? sec : 0f,
                (st, o) => AISmelt.WaitFacts(server, player, st, o, out _, out float left, out int coming, out _) ? (left, coming) : (0f, 0),
                (st, o) => AISmelt.WaitFacts(server, player, st, o, out _, out _, out _, out int outNow) ? outNow : 0,
                st => GatherNeed(server, player, st));   // a gather between: 0 s when it has nothing to add (total, NeedToAdd 0)
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt wait failed", e); return; }
        foreach (var w in waits)
        {
            if (w.W < 0f) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: {w.Line} filled({w.NotCounted})"); continue; }
            bool tell = w.W > AIPlanSmeltWait.TellSeconds;
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: {w.Line} {(tell ? "told" : $"under {AIPlanSmeltWait.TellSeconds:F0}s")}");
            if (tell)
            {
                bool canDoOk = CanDoNow(server, player, steps.GetRange(w.TakeIndex + 1, steps.Count - w.TakeIndex - 1), w.Output, out int bagOut, out var canDo);
                AddEventRecord(EventRecord.CraftSmeltWaitInfo(w.TakeIndex, w.Output, w.W, w.Count, w.PerSecond, bagOut, canDoOk, canDo, _reqReport), force: true);
            }
        }
    }
    // Computes which later craft steps can run now on a single bag snapshot.
    private static bool CanDoNow(World server, Entity player, List<PlanStep> later, string output, out int bagOut, out List<SmeltWaitCanDoItem> canDo)
    {
        bagOut = 0; canDo = null;
        try
        {
            var inv = AIBody.InventoryCounts(server, player);
            Enum.TryParse(output ?? "", out ObjectID outId); inv.TryGetValue(outId, out bagOut);
            var crafts = new List<(string, string, int, IList<(string, int)>)>(); var bag = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in inv) bag[kv.Key.ToString()] = kv.Value;
            foreach (var st in later)
            {
                if (st == null || st.Do != "craft" || !Enum.TryParse(st.Item ?? "", out ObjectID it)) continue;
                if (AICraft.IsLockedByInactiveBossStatue(server, player, it)) continue;
                int cnt = Math.Max(1, st.Count);
                var m = AICraft.Materials(server, player, it, cnt);
                crafts.Add((st.Do, st.Item, cnt, m.ConvertAll(x => (x.id.ToString(), x.need))));
            }
            canDo = AIPlanSmeltWait.ComputeCanDo(crafts, bag);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: can-do-now failed", e); return false; }
    }
    // the take step's wait: 제작 Celeris K1 (AIPlanner.CraftAsk.cs TickSmeltWait) — the upper LLM call that stood here (TakeText) is gone
    // the report's plan_dropped marked with its report; the owner plan still running or held keeps it alive
    internal static void DroppedMark(int reportId) => S.PlanDrop.Mark(reportId, S.PlanDrop.OwnerLive(S.Plan));

    // 실행층 정비 ① 커밋 6 (design 4장): a plan held at its blocked step is reported — while the answer is awaited the character
    // does the idle work, with no goal (4-0): inside the base the deposit / tidy / sort, outside a visible ore (AIBrain.IdleInCharge picks it). A set or hold answer ends it (Apply), so do a new goal,
    // /ai stop and a reset.
    internal static IdleWorkState Idle => S.Idle;
    internal static bool PlanActive => S.Plan.Active;
    internal static bool PlanKeeps => S.Plan.Keeps;   // a running or held plan (it keeps its member: not an idle one for work handed out)
    private static void IdleStart(World server, Entity player, string why, bool afterDone = false, bool endReport = true)
    {
        // Watching includes idle work even with auto off.
        if (S.Plan.Active || AIBrain.Goal.IsReal) return;
        HostHeldRelease("idle");
        S.Idle.Start(why, Time.realtimeSinceStartup, S._lastShortRaw);   // 커밋 5: the raw materials P1 found short go first outside the base
        AIShare.IdleWorkNow = IdleNowText;   // 공용생활 §11: team.members.now "대기 작업: …" (read in each member's own scope)
        AIPlayerSpikeMod.Log(!afterDone ? $"IDLE {AIAgent.Cur.Name}: the answer to the held plan is awaited with the idle work (no goal)"
            : endReport ? $"IDLE {AIAgent.Cur.Name}: ended well with auto off — the idle work goes on, watched (the end report first, then the periodic look)"
            : $"IDLE {AIAgent.Cur.Name}: the plan closed by the answer that accepted its last step — the idle work goes on, watched (no end report: the periodic look)");
        AIBrain.IdleWake();   // 실기 6 K9: the first pick at once (the brain's idle gate lets the idle work's builds through)
    }

    internal static List<PlanStep> PlanDoneSteps => S.Plan.Done();
    internal static bool PlanOwns(string source) => S.Plan.Owns(source);

    // 제련 겹침 (검수 중1): nothing waits but (maybe) a smelt_overlap — the lowest kind with periodic: a trigger that goes only when nothing
    // waits goes over it (the overlap words ride on that report), so a smelt_overlap not sent after its count never takes another along
    private static bool PendingFree => _pendingTrigger == null || _pendingTrigger == SmeltOverlap.Trigger || _pendingTrigger == StationIntentParams.Trigger || _pendingTrigger == CoopTrigger || _pendingTrigger == GravePickupTrigger || _pendingTrigger == ItemReceivedTrigger || _pendingTrigger == ChatWakeTrigger;
    // 2026-11-09 공용 자원 반영: the steps after the running one of the plan the current goal belongs to (AISmelt's
    // keep-or-store words after a take); empty when the goal is not a plan step.
    public static List<PlanStep> PlanRest() => S.Plan.Owns(AIGoals.Goal?.source) ? S.Plan.Rest() : new List<PlanStep>();

    // ------------------------------------------------------------------ per tick

    public static void Tick(World server, Entity player, float now)
    {
        LockSync();
        HotbarPinSync();
        try { using (AIFrameProf.S("exp")) AIExperience.Tick(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("exp: tick failed", e); }
        using (AIFrameProf.S("pl.join")) JoinStartTick(server, player, now);   // a join that has settled starts on its own (AIPlanner.JoinStart.cs)
        using (AIFrameProf.S("pl.sharewalk")) ShareWalkTick(server, player, now);   // 공용생활 (A4): a plan changed outside this tick (a goal end inserted a deposit) is walked again before AIShare reads it
        if (_health != null && _health.isDone)
        {
            AIPlayerSpikeMod.Log($"PLANNER: health GET {BridgeUrl}/v1/health -> result={_health.result} code={_health.responseCode} error='{_health.error}' body={(_health.downloadHandler?.text ?? "").Substring(0, Math.Min(400, (_health.downloadHandler?.text ?? "").Length))}");
            AIPlayerSpikeMod.Reply($"[시험용] 브리지 health: {_health.result} {_health.responseCode} {_health.error}");
            _health.Dispose(); _health = null;
        }
        // a report waiting or on the way is handled whatever the mode (a mention with auto off, an answer that arrives
        // after the goal ended); new reports only while watching
        using (AIFrameProf.S("pl.pause")) PauseSettle(-1, now);   // 재실기 N7: a plan waiting too long for its answer goes on
        using (AIFrameProf.S("pl.heldresume")) HeldResumeTick(server, player, now);   // a keep on a step blocked again and again starts it again after its wait
        if (S._planNext) { S._planNext = false; using (AIFrameProf.S("pl.next")) StartNextStep(server, player, now); }
        using (AIFrameProf.S("pl.sharewalk")) ShareWalkTick(server, player, now);   // 공용생활 (A4): the step that just started (and what was put before it) — the same frame AIShare publishes
        // Defers a received plan's ShareSetFront and step 1 while an in-flight IDLE deposit completes.
        if (PrepareDeferredCurrentStep(server, player)) StartCurrentStep(server, player, now);
        using (AIFrameProf.S("pl.deposit")) DepositFirstRecheck(server, player, now, "tick");   // 공용 검수 B-2 (impl-6): a press stopped for another's share in the bag — the owed deposit before the running step
        // a plan whose goal was cleared outside it (three failed decisions, the cost cap, no API key): held like a blocked
        // step
        using (AIFrameProf.S("pl.orphan"))
        if (AIPlanRules.PlanOrphaned(S.Plan.Active, S._planNext || S._startCurrent || S.Plan.Paused != null, AIBrain.Goal.IsReal, AIBrain.Goal.source, S.Plan.Source))
        {
            {
                // the step's goal was cleared outside the plan: its result is the end it was cleared with
                var cur = S.Plan.Current; var lc = AIGoals.LastCleared; bool mine = lc.Source == S.Plan.Source;
                bool sameCleared = mine && lc.Result != null && ReferenceEquals(LastEnd, lc.Result);
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{cur?.Text}' lost its goal outside the plan{(mine ? $" ({lc.Outcome})" : "")}");
                Settle(server, player, DecideNow(new StepEndIn { Path = StepPath.Orphaned, Step = cur?.Text ?? "", Source = S.Plan.Source, GoalDo = cur?.Do, Detail = "목표가 계획 밖에서 지워짐",
                    ClearedOutcome = mine ? lc.Outcome : null, ClearedCls = mine ? lc.Cls : null, EndWhy = mine ? lc.Why : null, ClearedBy = mine ? lc.By : EndBy.None, DoneN = -1, GroundCut = -1, HeldCut = -1, GoalRev = sameCleared ? lc.GoalRev : 0 }));
            }
        }
        using (AIFrameProf.S("pl.gear")) TickGear(server, player, now);
        using (AIFrameProf.S("pl.smelt")) TickSmelt(server, player, now);
        using (AIFrameProf.S("pl.finds")) TickFinds(server, player, now);   // 첫채집 3: rare_find (a TellOnly find first seen / broken on a dug way)
        TickLowHp(server, player, now);   // low_hp: health ≤35 % and no healing food, out of a fight (AIPlanner.LowHp.cs)
        TickBossCrisis(server, player, now);
        TickLowHunger(server, player, now);
        { var rp = AIBody.Pos(server, player); TickRetreatBaseLatch(rp.x, rp.z, now); TickPrecisionTacticBaseLatch(rp.x, rp.z, now); }
        using (AIFrameProf.S("pl.craftscript"))
        {
        TickSmeltBatches(server, player, now);   // 제련 겹침 (2-5 묶음 키): the smelt batches, every 2 s (nothing while its switches are off)
        TickOverlap(server, player, now);   // 제련 겹침 3-1 ②: my row on the board, my takes' waits again when another member's plan changed
        TickCoop(server, player, now);
        TickGravePickup(server, player, now);
        TickItemReceived(server, player, now);
        TickDirectChatWake(now);
        TickStationIntent(server, player, now);   // 시설 계획 겹침: my row of base stations taken, the facts told that are gone
        TickSmeltWait(server, player, now);   // 실행층 정비 ① 커밋 8 (5-7 2)
        TickChestPlacing(server, player);   // 상자분류정리 2-3: my chest placing mark on the board ends with the goal / plan that led to it
        }
        bool watching = Watching;
        if (S.Delivery == null)
        {
            if (ReportTurnTaken) return;   // another member's report was built in this frame: what waits is looked at in the next one
            // 재실기 N7: a waiting plan_step_unused whose wait already ended (a set replaced the plan, it went on) is not sent
            if (_pendingTrigger != null && AITestControl.ReturnHoldsReport) return;
            if (_pendingTrigger != null && now >= _retryAt) { if (AIWarpRuntime.HoldsReport) return; string t = _pendingTrigger; bool reask = S._pendingIsReask; bool backoff = S._pendingIsBackoff; _pendingTrigger = null; if (t == AIPlanRules.PauseTrigger && S.Plan.Paused == null) AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: {t} not sent (the plan no longer waits)"); else if (t == SmeltOverlap.Trigger && !OverlapSendNow(server, player, now)) { } else if (t == CoopTrigger && !CoopSendNow(server, now)) { } else if ((t == GravePickupTrigger || t == ItemReceivedTrigger) && !LightweightCombatSendNow(t, now)) { } else if (t == ChatWakeTrigger && !ChatWakeSendNow(now)) { } else Report(server, player, t, reask, backoff); }
            // the periodic look (합의 3) while watching; it replaces the old 2-minute re-ask after a hold
            else if (watching && PlanInbox.PeriodicDue(now, S._lastPlanAt, Period, _pendingTrigger != null, S._down != null)) Report(server, player, "periodic");
            return;
        }
        using (AIFrameProf.S("pl.held"))
        if (S.Delivery != null && S.Delivery.Held)
        {
            TickHeldRequest(now);
            return;
        }
        if (!S.Delivery.Req.isDone)
        {
            // 실기 D14: once per request (a time window held on several frames with the same time)
            if (AIPlanRules.ThinkingNotice(now - S.Delivery.StartAt, S.Delivery.ThinkTold)) { S.Delivery.ThinkTold = true; AIPlayerSpikeMod.Reply($"[{AIAgent.Cur.Name}] (다음 할 일을 생각하는 중…)", ChatKind.Status); }
            return;
        }
        if (AIGearSets.Filling) return;   // a gear swap waits for its confirmation: the answer is checked and begun on the slots it leaves
        FinishAnswer(server, player, now);
    }

    // The answer (or failure) of the report that was on the way.
    private static void Answer(World server, Entity player, float now, InFlightReport d)
    {
        float ms = (now - d.StartAt);
        var req = d.Req;
        d.Req = null;
        string text = req.downloadHandler != null ? req.downloadHandler.text : "";
        var result = req.result; long code = req.responseCode; string err = req.error;
        req.Dispose();
        if (result == UnityWebRequest.Result.ConnectionError && code == 0)
        {
            // bridge down or silent (BridgeProbeFrame): auto stays on and asks again in 2 minutes (was: auto off for good)
            Failed++;
            AIPlayerSpikeMod.LogInfo($"PLANNER: bridge not reachable ({err}) after {ms:F1}s frame={Time.frameCount}");
            Down(now, "브리지에 닿지 않음(꺼져 있음?)", 120f, d.Trigger, d.IsReask, d.IsBackoff);
            return;
        }
        // the bridge's reply, read once (AIPlanProtocol: top-level keys, JSON escapes undone; the *Raw values are what
        // the old hand reader gave, e.g. "null" for a JSON null)
        PlanReply reply; using (AIFrameProf.S("pa.parse")) reply = AIPlanProtocol.Read(text);   // 기록쓰기분리 (answer-stall.md 7): planner.answer's parts
        string error = reply.ErrorRaw;
        AIPlayerSpikeMod.Log($"PLANNER: report #{d.ReportId} answer after {ms:F1}s code={code} error={error ?? "none"} frame={Time.frameCount} body={text.Substring(0, Math.Min(900, text.Length))}");
        // 기억 SQLite B10 (design-v3 3.3 D7): the bridge's note on its memory database read ("[기억] Claude: …"), only when its state
        // changed for this member with the read switch on — shown as a notice (ChatKind.Memsql; the world chat file's line is
        // notice_kind memsql, never read back as heard)
        if (!string.IsNullOrEmpty(reply.MemDbNoteRaw) && reply.MemDbNoteRaw != "null") AIPlayerSpikeMod.Reply(reply.MemDbNoteRaw, ChatKind.Memsql);
        if (code == 409) { if (_pendingTrigger != "boss_crisis" || d.Trigger == "boss_crisis") _pendingTrigger = d.Trigger; if (_pendingTrigger == d.Trigger) { S._pendingIsReask = d.IsReask; S._pendingIsBackoff = d.IsBackoff; _retryAt = now + 5f; } return; }
        if (code == 200 && reply.Parsed && !reply.PrecisionTacticReady && S.PrecisionTactic.Active != null)
            ClearPrecisionTacticOnBridgeNotReady();
        DeepGearApply(server, player, reply.Deep);
        AIFarExplore.TakeDeep(reply.Deep);
        TakeDeepRetreat(reply.Deep);
        AIHubPolicyGame.TakeBridgeHub(server, reply.Hub);
        if (!string.IsNullOrEmpty(error) && error != "null")
        {
            Failed++;
            AIExperience.PlanResult("failed", d.ReportId, d.Trigger, "", "", "", "", error + ": " + reply.DetailRaw, ms, reply.RecallSummaryRaw);
            if (error == "limit" || error == "auth" || error == "login")
            {
                // usage over the bridge's limit (it re-reads usage every 10 min and says retry_after_s), or login/auth
                // that needs a person: auto stays on and asks again later (was: auto off for good)
                float after = error == "limit" && float.TryParse(reply.RetryAfterRaw, out float ra) && ra > 0f ? math.clamp(ra, 120f, 3600f) : 600f;
                Down(now, $"{error}: {reply.DetailRaw}", after, d.Trigger, d.IsReask, d.IsBackoff);
                return;
            }
            if (error == "parse" && !_askedAgain)
            {
                _askedAgain = true; SetFullRejected("답 형식 오류: " + reply.DetailRaw, d.ReportId); AskAgainNow(now); return;
            }
            _tries++;
            if (_tries >= 3) { _tries = 0; Down(now, $"세 번 실패({error})", 300f, d.Trigger, d.IsReask, true); return; }
            if (KeepForRetry(d.Trigger, error)) { if (_pendingTrigger != "boss_crisis" || d.Trigger == "boss_crisis") _pendingTrigger = d.Trigger; if (_pendingTrigger == d.Trigger) { S._pendingIsReask = d.IsReask; S._pendingIsBackoff = true; _retryAt = now + (30f * (1 << (_tries - 1))); } }
            return;
        }
        AIPrecisionTacticRuntime.OnPlanSuccess?.Invoke();
        _lat.Add(ms);
        _tries = 0;
        if (S._down != null) { AIPlayerSpikeMod.LogInfo($"PLANNER: upper LLM answers again (was: {S._down})"); S._down = null; S._downTold = false; }
        try { Apply(server, player, now, reply, ms); }
        finally { ClearCoopTxn(); }
    }

    private static void Apply(World server, Entity player, float now, PlanReply reply, float secs)
    {
        AIExpedition.UpperAnswered(_reqReport);
        // the answer object inside the bridge's reply (AIPlanProtocol; JsonUtility leaves nested custom classes empty in
        // mod-compiled code, U.json-fallback)
        PlanAnswerJ a = null;
        var an = reply.Answer;
        S._ansAbout = an?.About;   // cleared when this answer's handling ends (Tick's finally)
        if (an != null)
        {
            a = new PlanAnswerJ { decision = an.Decision, say = AIPlanRules.Text(an.Say), why = AIPlanRules.Text(an.Why), order = AIPlanRules.Text(an.Order), problem = AIPlanRules.Text(an.Problem), orders = an.Orders };
            if (an.HasFor) a.@for = new PlanForJ { report = an.ForReport, goal_rev = an.ForGoalRev };
            if (an.HasGoal) a.goal = new PlanGoalJ { @do = an.GoalDo, item = an.GoalItem, count = an.GoalCount, @where = an.GoalWhere, keep = an.GoalKeep, slot = an.GoalSlot, mode = an.GoalMode, second = an.GoalSecond, max_count = an.GoalMaxCount, max_order = an.GoalMaxOrder, slots = an.GoalSlots != null ? (int[])an.GoalSlots.Clone() : null, all = an.GoalAll, from = an.GoalFrom, slotsInvalid = an.GoalSlotsInvalid, allInvalid = an.GoalAllInvalid, allGiven = an.GoalAllGiven, countGiven = an.GoalCountGiven, fromInvalid = an.GoalFromInvalid, gearSet = an.GoalGearSet, gearSetInvalid = an.GoalGearSetInvalid };
        }
        // the steps of a set answer: "plan" (합의 3e) or the one "goal"
        List<PlanStep> steps = null;
        if (a != null && a.decision == "set")
        {
            if (an.Plan != null && an.Plan.Count > 0) steps = new List<PlanStep>(an.Plan);
            else if (a.goal != null) steps = new List<PlanStep> { new PlanStep(a.goal.@do, a.goal.item, a.goal.count, a.goal.@where, a.goal.keep, a.goal.slot, a.goal.mode, a.goal.second, a.goal.max_count, a.goal.max_order) { CountIs = an?.GoalCountIs, Slots = a.goal.slots != null ? (int[])a.goal.slots.Clone() : null, All = a.goal.all, From = a.goal.from, FromInvalid = a.goal.fromInvalid, GearSet = a.goal.gearSet, GearSetInvalid = a.goal.gearSetInvalid, SlotsInvalid = a.goal.slotsInvalid, AllInvalid = a.goal.allInvalid, AllGiven = a.goal.allGiven, CountGiven = a.goal.countGiven, OtherField = an != null && an.GoalOtherField } };   // 목표 수 규칙
        }
        string reject, staleWhy, cutWhy, firstShort; int cut;
        if (steps != null) StoreRouteMark(server, player, steps);   // 상자분류정리 K5 4-3-2 1: the stores into the main base marked, their where as written (off: nothing)
        if (steps != null) PinSlots(steps);
        using (AIFrameProf.S("pa.check")) reject = CheckReason(server, player, a, steps, secs, out staleWhy, out cut, out cutWhy, out firstShort);
        // a stale answer (검수 B2): the host's words are never lost — see AIPlanRules.OnStale
        var act = reject == null ? AIPlanRules.OnStale(staleWhy != null, _reqTrigger, a?.decision, S._hostAskedAgain) : StaleAction.Apply;
        if (reject != null || act == StaleAction.Drop || act == StaleAction.AskAgain)
        {
            string why = reject ?? staleWhy;
            bool stale = reject == null;
            Dropped++;
            AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} answer DROPPED: {why}{(act == StaleAction.AskAgain ? " (the host's words: asked again now)" : "")}");
            AIExperience.PlanResult("dropped", _reqReport, _reqTrigger, a?.decision ?? "", steps == null || steps.Count == 0 ? "" : steps[0].Text, a?.why, a?.say, why, secs, reply.RecallSummaryRaw, S._ansAbout);
            // refactor S2b: the kind decides; with the test switch, the sentence is compared (REJECT-MISMATCH)
            if (AITestSwitches.Test)
            {
                string mm = AIOutcomes.Mismatch("reject-stale", AIOutcomes.StaleRejectText(why), stale, $"reject='{Trim(why, 120)}'");
                if (mm != null) AIPlayerSpikeMod.Log("REJECT-MISMATCH " + mm);
            }
            if (act == StaleAction.AskAgain) { S._hostAskedAgain = true; _pendingTrigger = _reqTrigger; _retryAt = now; return; }
            if (stale) { if (Auto && !AIBrain.Goal.IsReal && PendingFree) { _pendingTrigger = "retry"; _retryAt = now + 30f; } return; }
            if (!_askedAgain) { _askedAgain = true; SetFullRejected(AIPlanRules.RejectedStart(why, reply.ShapeDroppedRaw), _reqReport); AskAgainNow(now); }
            return;
        }
        if (act == StaleAction.Apply && a.decision == "set" && steps != null && steps.Count > 0 && cut != 0)
        {
            // the kept gear first: the root-seed check forgets what it asked once it lets a plan pass
            int taken = cut < 0 ? steps.Count : cut;
            string confirmWhy = DeepKeepConfirm(server, player, steps, taken), confirmOf = "deep-kept gear";
            if (confirmWhy == null) { confirmWhy = CheckFarmRootConfirm(server, steps, taken); confirmOf = "root-seed"; }
            if (confirmWhy != null)
            {
                Dropped++;
                AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} answer HELD ({confirmOf} confirm): {confirmWhy}");
                AIExperience.PlanResult("dropped", _reqReport, _reqTrigger, a.decision, steps[0].Text, a.why, a.say, confirmWhy, secs, reply.RecallSummaryRaw, S._ansAbout);
                SetFullRejected(AIPlanRules.RejectedStart(confirmWhy, reply.ShapeDroppedRaw), _reqReport);
                AskAgainNow(now);
                return;
            }
        }
        bool askedBefore = _askedAgain;   // a re-ask already went since the last answer that was taken (K1: once)
        // 실행층 정비 ① 커밋 7 (design 5-6, 지킬 것 2): O (with the code's steps), the held plan's steps and N as written are
        // noted here, before the stopped plan is forgotten and before the cut
        DropView drop = a.decision == "set" && steps != null ? DropSnapshot(steps) : null;
        // 재실기 N6: what a hold means is read before the answer's order changes the instruction (AIPlanRules.Hold)
        var holdMeaning = HoldMeaningNow(a.order);
        // 실게임4 K1: a set answer whose step cannot be taken is not thrown away. No step can be taken (cut 0): the say and
        // order are kept, the goal is left as it is (a follow is not taken: nothing carries it). Some can: those are set.
        bool refusedAll = act != StaleAction.TalkOnly && a.decision == "set" && cut == 0;
        bool dropRetrySay = AIPlanRules.DropRefusedRetrySay(refusedAll, _reqTrigger, a.order, a.orders, a.problem,
            AIVitals.HasHelpGrave(), an != null && an.HelpGrave, cut, AIBrain.Goal.IsReal, S.Plan.Active, S._planNext, askedBefore, PendingFree, S._ansOwed != null);
        bool suppressDirectChatWake = S.Delivery != null && S.Delivery.IsDirectChatWakeOrigin;
        using var coopChatWake = !string.IsNullOrEmpty(a.say) && !dropRetrySay && AIAgent.Cur != null
            ? new CoopChatWakeScope(AIAgent.Cur.Id, AIAgent.Cur.Name, a.say, suppressDirectChatWake, now)
            : default;
        var replanEffect = ReplanLetGo.Effect(a.decision, act == StaleAction.TalkOnly, refusedAll, holdMeaning == HoldMeaning.Stop);   // the replan waiting from the old goal: let go where the plan is set or the goal put down
        string cutNote = a.decision == "set" && cut >= 0 ? AIPlanRules.RefusedNote(steps, cut, cutWhy, dropRetrySay && !string.IsNullOrEmpty(a.say)) : null;
        // 제작쪽 실기결함 2: the host instruction the answer's base actions come from (read before the answer changes the instructions)
        HostOrder baseOrder = an?.Base != null ? AIWorldBaseRules.OrderFor(a.order, a.orders, S.Orders, S._reqOrderSeq, _baseOrdersApplied) : null;   // K1 실기 결함 2: the open base instruction the report carried when the named ones are not about a base
        List<HostOrder> prefDirectCands = null;
        HostOrder prefOrder = an?.PlanPref != null ? AIBasePlanPrefs.OrderFor(a.order, a.orders, S.Orders, S._reqOrderSeq, out prefDirectCands, _planPrefOrdersApplied) : null;
        _askedAgain = false; S._fullRejected = null; S._ansPartialRejects = new List<string>();
        S.RootPlantConfirm.Clear();
        { string dropped = AIPlanRules.RejectedStart(null, reply.ShapeDroppedRaw); if (dropped != null) NoteRejected(dropped); }
        if (AIPlanRules.IsHostTrigger(_reqTrigger)) { S._hostAskedAgain = false; S._hostTries = 0; }
        S.Plan.ForgetStopped();   // a stopped plan was shown in this answer's report
        // 무덤 도움 요청 ((라) 2026-11-16), 무덤도움판정 (2026-11-23 user decision): host replies and grave-help says go out at once;
        // autonomous set-refused answers that immediately queue a `retry` re-ask (no owed plan_done/goal_done blocking PendingFree) discard the premature first say.
        if (!string.IsNullOrEmpty(a.say) && !dropRetrySay)
        {
            S._ansTaken = true;
            Say(a.say);
            try { AIVitals.GraveHelpSaid(a.decision, a.say, an != null && an.HelpGrave); }   // 검수 1-2: a failure here never stops the rest of the answer
            catch (Exception e) { AIPlayerSpikeMod.LogError("GRAVE: asking whether the say is a help request failed; the answer is applied as it is", e); }
            if (S.Delivery != null && AIAgent.Cur != null) OnCoopAnswerApplied(AIAgent.Cur.Id, S.Delivery.TimelineSeqAtGather, now);
        }
        using var coopNotifyScope = ApplyCoop(server, player, an?.Coop, a.decision, act == StaleAction.TalkOnly, refusedAll, now);
        AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} APPLY trigger={_reqTrigger} decision={a.decision}{(steps != null ? $" plan=[{string.Join(" → ", steps.ConvertAll(x => x.Text))}]" : "")} order={a.order ?? "-"}{(act == StaleAction.TalkOnly ? " (stale twice: say and order only)" : staleWhy != null ? $" (stale but kept: {staleWhy})" : "")} why='{Trim(a.why, 120)}' after {secs:F1}s frame={Time.frameCount}");
        if (cutNote != null) AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: report #{_reqReport} step {cut + 1}/{steps.Count} '{steps[cut].Text}' not taken: {cutWhy}{(cut > 0 ? $"; steps 1-{cut} are set" : "; the goal stays as it is")}");
        S._ansTaken = true;
        long decisionSeq = AITimelineSeq.Next();
        List<HostOrder> followed; AIHostOrders.KeepFollowTargets explicitFollow; OrderCompletionConflictReplanPayload completionConflict; string completionConflictKey;
        S._orderAbout = S._ansAbout;   // the instruction changes this answer itself makes
        long prevOrderCauseSeq = S._orderCauseSeq;
        S._orderCauseSeq = decisionSeq;
        try { followed = OnOrder(server, player, now, a, act == StaleAction.TalkOnly || refusedAll, refusedAll, cutNote, out explicitFollow, out completionConflict, out completionConflictKey); }
        finally { S._orderCauseSeq = prevOrderCauseSeq; S._orderAbout = null; }
        // valuable kinds (user decision 2026-11-08): the upper LLM's additions/removals stay until it changes them again
        string valuableChanged = AIExpedition.SetValuable(an?.Valuable);
        UnusedGearPending(an, act == StaleAction.TalkOnly);
        BagTidyAskAnswer(a.decision, act == StaleAction.TalkOnly, refusedAll);
        ApplyLock(server, player, an);
        ApplyGone(an, a.decision == "set" && act == StaleAction.Apply && !refusedAll ? cut > 0 ? steps.GetRange(0, cut) : steps : null);
        if (valuableChanged != "") AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} valuable kinds {valuableChanged}");
        // secondary goals (2026-11-08 목표계층): the answer's "extra" replaces the list; omitted = unchanged
        ApplyExtra(an?.Extra);
        // avoid zones (실기 D7): the answer's "avoid" replaces the list; omitted = unchanged; 30m automatic expiry
        ApplyAvoid(an?.Avoid);
        // the world's bases (제작쪽 실기결함 2): the answer's "base" actions, only for a host instruction it follows or ends
        bool movedByThisAnswer = ApplyBase(server, player, an?.Base, baseOrder);
        ApplyPlanPref(server, an?.PlanPref, prefOrder, prefDirectCands, movedByThisAnswer);
        ApplyFarmPlanAsk(server, player, an, act == StaleAction.TalkOnly);   // "farm_plan": "again" — any member asks the farm plan made again
        // "step" belongs to keep / ask (a set carries its own count; hold puts the goal down)
        if (an != null && an.HasStep && a.decision != "keep" && a.decision != "ask")
            NoteRejected($"step은 keep·ask와 함께만 씀: {a.decision} 답의 step은 적용하지 않음");
        // problem report (user decision 6): the answer's "problem" field is the one path to the record; the host hears it
        // through say. Empty or the string "null": none.
        if (!string.IsNullOrWhiteSpace(a.problem))
        {
            AIPlayerSpikeMod.Log($"PROBLEM {AIAgent.Cur.Name} (report #{_reqReport}, trigger {_reqTrigger}): {Trim(a.problem, 200)} | say: {Trim(a.say, 100)}");
            AIExperience.Problem(a.problem, a.say, _reqReport, _reqTrigger);
        }
        var preRejects = S._ansPartialRejects;
        S._ansPartialRejects = null;
        S.LastDecision = new DecisionFacts { Decision = a.decision ?? "", Steps = DecisionFacts.CopySteps(steps), Order = a.order, Why = a.why ?? "", Report = _reqReport, At = now, Unix = UnixNow, AppliedSeq = decisionSeq, PartialRejects = preRejects != null && preRejects.Count > 0 ? preRejects : null };
        if (act == StaleAction.TalkOnly)
        {
            // asked again once already and still stale: the say and order are kept, the goal is left as it is now
            OwedSettle(a.decision, true, now);
            Applied++; S._hostAskedAgain = false;
            AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, "talk-only", "", a.why, a.say, staleWhy, secs, reply.RecallSummaryRaw, S._ansAbout);
            MarkCoopNotifyOutcome(false, false);
            return;
        }
        if (refusedAll)
        {
            // 실게임4 K1: no step can be taken. The goal / plan goes on as it is, the why goes in the next report
            // (last_answer_rejected). Asked again at once when nothing runs or it answered the host (실기 D3), and once (AIPlanRules.RefusedAskAgain).
            OwedSettle("keep", false, now);
            Applied++;
            NotePartialReject(completionConflict == null ? cutNote : cutNote + " " + AIReportEventsReplan.RenderOrderCompletionConflict(completionConflict));
            _askedAgain = true;   // until an answer is taken, no second re-ask for this
            StationIntentTaken(server, player, now, SiAt.Refused, ref cutNote);   // 시설 계획 겹침: the station steps taken out are told (the re-ask below stays one)
            AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, "set-refused", string.Join(" → ", steps.ConvertAll(x => x.Text)), a.why, dropRetrySay ? "" : a.say, cutNote, secs, reply.RecallSummaryRaw, S._ansAbout);
            ReportCompletionConflict(server, player, completionConflict, completionConflictKey);
            // 실기 D3: a refused plan for the host's request is asked again at once even under a goal (follow …), once
            var latestOrder = S.Orders.Latest;
            bool hasOpenLatest = latestOrder != null && latestOrder.Open && AIPlanRules.OrderApplies(S._reqOrderSeq, latestOrder.Id);
            bool hasOpenEarlier = false;
            if (a.orders != null)
            {
                foreach (var kv in a.orders)
                {
                    if (AIPlanRules.OrderState(kv.Value) != "따름") continue;
                    var eo = S.Orders.Find(kv.Key);
                    if (eo != null && eo != latestOrder && eo.Open && AIPlanRules.EarlierOrderApplies(kv.Key, S._reqOrderSeq))
                    { hasOpenEarlier = true; break; }
                }
            }
            bool forHost = AIPlanRules.RefusedForHost(_reqTrigger, a.order, a.orders, hasOpenLatest, hasOpenEarlier);
            if (AIPlanRules.RefusedAskAgain(cut, AIBrain.Goal.IsReal, S.Plan.Active, S._planNext, askedBefore, forHost))
            {
                bool queued = false;
                if (forHost && AIPlanRules.IsHostTrigger(_reqTrigger))
                {
                    if (_pendingTrigger == null || PlanInbox.Priority(_reqTrigger) >= PlanInbox.Priority(_pendingTrigger))
                    {
                        // First refusal only: rewind chat target so host words stay new:true on re-ask.
                        if (S.Delivery != null) S.Delivery.ChatSeenTarget = S.Delivery.ChatSeenBefore;
                        _pendingTrigger = _reqTrigger;
                        _retryAt = now;
                        S._pendingIsReask = true;
                        queued = true;
                    }
                }
                else if (PendingFree) { _pendingTrigger = "retry"; _retryAt = now; S._pendingIsReask = true; queued = true; }
                if (queued)
                {
                    S.LightweightWake.ReaskDirectChatOrigin = S.Delivery != null && S.Delivery.IsDirectChatWakeOrigin;
                    AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: no step was taken{(forHost ? " for the host's request" : ", nothing runs")}: asked again now ({_pendingTrigger}){(AIBrain.Goal.IsReal ? $"; '{AIBrain.Goal.Text}' goes on meanwhile" : "")}");
                }
                else
                    AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: no step was taken{(forHost ? " for the host's request" : ", nothing runs")}: waiting report ({_pendingTrigger}) kept");
            }
            else if (forHost)
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: no step was taken for the host's request, asked again already: the next report carries the why");
            MarkCoopNotifyOutcome(false, false);
            return;
        }
        if (a.decision != "set") AIExpedition.Accepted(_reqReport, a.why);
        if (a.decision == "keep" || a.decision == "ask")
        {
            // keep: go on with the current goal / plan (or stay as you are); ask: a question in say, the goal goes on
            OwedSettle(a.decision, false, now);
            Applied++;
            // 검수 반영 3: two keeps in a row to the periodic look while the idle work runs → it stands instead of mining outside the base
            if (!S.Plan.IsHeld && _reqTrigger == "periodic" && S.Idle.PeriodicAnswer(a.decision, IdleWorkParams.Default)) AIPlayerSpikeMod.Log($"IDLE {AIAgent.Cur.Name}: lowered to standing ({S.Idle.PeriodicKeeps} keeps in a row to the periodic look)");
            AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, "", a.why, a.say, "", secs, reply.RecallSummaryRaw, S._ansAbout);
            var heldOutcome = S.Plan.IsHeld ? HeldAnswer(server, player, now, a.decision, an) : HeldAnswerOutcome.NotHandled;
            string stepRes = heldOutcome == HeldAnswerOutcome.NotHandled && an != null && an.HasStep
                ? ApplyStep(server, player, now, an.StepCount, an.StepStop, S.Delivery?.Goal, true)
                : null;
            MarkCoopNotifyOutcome((heldOutcome == HeldAnswerOutcome.Resumed && !S.Plan.IsHeld)
                || heldOutcome == HeldAnswerOutcome.AcceptedNext || heldOutcome == HeldAnswerOutcome.AcceptedClosed
                || stepRes == "stopped", false);
            string bindSrc = heldOutcome == HeldAnswerOutcome.Resumed || heldOutcome == HeldAnswerOutcome.AcceptedNext ? S.Plan.KeepsSource
                : heldOutcome == HeldAnswerOutcome.NotHandled ? (S.Plan.Active ? S.Plan.Source : AIBrain.Goal.IsReal ? AIBrain.Goal.source : S.Plan.IsHeld ? S.Plan.Held.Source : null) : null;
            { var kp = AIBody.Pos(server, player); ApplySurfaceRetreatOnKeep(an, bindSrc, kp.x, kp.z, S.Delivery, AIVitals.Downs); }
            if (heldOutcome != HeldAnswerOutcome.AcceptedClosed) ApplySurfaceTactic(server, player, an, bindSrc, false);
            long prevKeepCauseSeq = S._orderCauseSeq;
            S._orderCauseSeq = decisionSeq;
            try { S.Orders.BindKeepFollow(explicitFollow, heldOutcome, bindSrc, OnOrderChanged, NoteRejected); }
            finally { S._orderCauseSeq = prevKeepCauseSeq; }
            BagTidyAfterAnswer(a.decision, false);
            return;
        }
        if (a.decision == "hold")
        {
            bool wasAlreadyHold = !S.Plan.Active && !AIBrain.Goal.IsReal && !S.Idle.Active;
            // 실행층 정비 ① 커밋 6 (4-0); 검수 G3: a hold that declines (Refuse) is a keep for the idle work — it goes on, so a build of
            // it on the way is still the idle work's (no decision-model call out of a fight)
            if (holdMeaning == HoldMeaning.Refuse && _reqTrigger == "periodic") S.Idle.PeriodicAnswer("hold", IdleWorkParams.Default);   // 검수 반영 3: not a keep (the count starts over)
            if (holdMeaning == HoldMeaning.Refuse) { if (S.Idle.Active) AIPlayerSpikeMod.Log($"IDLE {AIAgent.Cur.Name}: goes on (the hold of report #{_reqReport} declines a request)"); }
            else if (S.Idle.Answer("hold")) AIPlayerSpikeMod.Log($"IDLE {AIAgent.Cur.Name}: ended by the hold answer of report #{_reqReport}");
            MarkCoopNotifyOutcome(holdMeaning == HoldMeaning.Stop && !wasAlreadyHold, false);
            LetGoReplanOfOldGoal(replanEffect);
            ApplyHold(server, player, now, a, holdMeaning, S.Orders.Latest, secs, reply.RecallSummaryRaw, an);
            BagTidyAfterAnswer("hold", holdMeaning == HoldMeaning.Stop);
            return;
        }
        // set: a goal, or a plan of steps (합의 3e). Step 1 starts now; the others start one by one without a call.
        // A step that cannot be taken (실게임4 K1): the steps before it are set, the rest and why go in the next report.
        if (cut > 0) { steps.RemoveRange(cut, steps.Count - cut); NotePartialReject(cutNote); }
        string src = $"llm:{AIAgent.Cur.Id}#{_reqReport}";
        // the instructions this answer follows, and those the replaced plan was carrying, are carried by the new plan
        var carry = new List<HostOrder>(followed);
        if (S.Plan.Keeps) foreach (var o in S.Orders.Carried(S.Plan.KeepsSource)) if (!carry.Contains(o)) carry.Add(o);   // the running plan, or the held one (a keep waiting too)
        var limitReject = AIExpedition.BindPlanLimits(steps, carry);
        if (limitReject != null)
        {
            RollbackCoopCommit(now);
            S._ansTaken = false;
            S._ansPartial = true;  // Say/OnOrder/LastDecision already applied -> settle events/chat, restore alerts only
            string limitNote = PlanLimitRejection.NoteText(limitReject);
            NotePartialReject(limitNote);
            bool retryQueued = !askedBefore && PendingFree;
            _askedAgain = true;
            if (retryQueued)
            {
                _pendingTrigger = "retry"; _retryAt = now; S._pendingIsReask = true;
                S.LightweightWake.ReaskDirectChatOrigin = S.Delivery != null && S.Delivery.IsDirectChatWakeOrigin;
            }
            StationIntentTaken(server, player, now, retryQueued ? SiAt.LimitAsk : SiAt.LimitStop);
            return;
        }
        AIExpedition.Accepted(_reqReport, a.why);
        OwedSettle(a.decision, false, now);
        S.HeldWatch = false;
        OnCoopPeerLeftHold(AIAgent.Cur?.Id);
        // 제련 겹침 4-1 (M2 · M4): an answer whose report carried smelt_overlap words (whatever its trigger) is checked before it is set —
        // G2: the puts this plan did already come off — so P1 · P2 and step 1's check below see the plan as it is set
        bool overlapAnswer = OverlapOn && S.OverlapAlert.HasInFlight;
        if (overlapAnswer) steps = OverlapCheckBeforeSet(server, player, steps);
        if (overlapAnswer && steps.Count == 0)
        {
            // 검수 하3: every step was a put this plan did already — the plan stays as it is (keep), not the steps as given (put again)
            AddEventRecord(EventRecord.CraftSmeltAllCredited(_reqReport, S.Plan.Source), force: true);
            BagTidyAskTaken();
            Applied++;
            AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, "keep", "", a.why, a.say, "겹침 답: 이미 한 넣기뿐이라 계획 그대로", secs, reply.RecallSummaryRaw, S._ansAbout);
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: report #{_reqReport} overlap answer: every step was done already — kept as keep");
            StationIntentTaken(server, player, now, SiAt.OverlapKeep);   // 시설 계획 겹침: the station steps taken out are told
            MarkCoopNotifyOutcome(false, false);
            return;
        }
        MarkCoopNotifySetOutcome(server, player, steps);
        LetGoReplanOfOldGoal(replanEffect);
        HostHeldRelease("set"); BagTidyAskTaken();
        RouteFlushIdle(true);   // 상자분류정리 K5 검수 F1: the plan replaced — its store lines told go now, once (off: nothing)
        if (!AIPlanHoldRules.SameLine(S.Plan.HeldStep, steps[0])) S.HoldLine = default;   // a set from the held step goes on with its line
        S.Plan.Set(src, steps); S.PlanTrigger = _reqTrigger;
        S.PlanWhy = (src, a.why ?? "");
        K1CloseWaitOnPlanSet(now);
        StationIntentTaken(server, player, now, SiAt.Set, ref cutNote);   // 시설 계획 겹침: my row on the board now; the station steps taken out are told with the steps set
        FacilityClaim(src);   // the base facilities its place steps put back are this plan's
        FacilityReleaseSpills();
        S._planNext = false; S._startCurrent = false; S._shareFrontPending = false;   // _planNext: a next step of the plan before may still wait (StartNextStep)
        AIGearSets.PlanReceived(src);
        S._shareBefore.Clear(); S._shareBeforeFirst.Clear(); S._emptyUsed.Clear(); S._emptyConsumer.Clear(); S._noRouteSaid.Clear(); S._depFirstUsed.Clear(); S._c5Used.Clear(); S._shareWalkDirty = true; S._sameUseHandoff = false;
        { var sp = AIBody.Pos(server, player); ApplySurfaceRetreatOnSet(an, src, sp.x, sp.z, S.Delivery, AIVitals.Downs); }
        ApplySurfaceTactic(server, player, an, src, true);
        try { AIShare.BindShown(src); } catch (Exception e) { AIPlayerSpikeMod.LogError("planner: share snapshot bind failed", e); }   // 공용생활 3-2: the plan keeps the team.base its report showed
        if (S.Idle.Answer("set")) AIPlayerSpikeMod.Log($"IDLE {AIAgent.Cur.Name}: ended by the set answer of report #{_reqReport}");   // 실행층 정비 ① 커밋 6 (4-0)
        var previousGoal = AIGoals.Goal;
        try
        {
            if (previousGoal != null && previousGoal.IsReal && !string.IsNullOrEmpty(previousGoal.source)
                && previousGoal.source != src && carry.Exists(o => o.Source == previousGoal.source))
                previousGoal.ordersBeforeTransfer = CarriedIds(previousGoal.source);
            foreach (var o in carry) o.Source = src;
            // 실행층 정비 ① 커밋 5 (5-1 · 5-2, 지킬 것 1): P1 · P2 on the plan just set, then step 1 (Plan.Current, Index 0) checked again
            var first = S.Plan.Current; EventRecord p2Event = null, p1Event = null; string recheck = null;
            using (AIFrameProf.S("pa.fill")) { ReceiveFill(server, player, first, out p2Event, out p1Event); }   // 기록쓰기분리: planner.answer's parts
            bool deferFirst = AIPlanLockGate.DeferFirstStep(AIDetonate.LockedFor(AIAgent.Cur) || AIWarpRuntime.IsTeleportLockedFor(AIAgent.Cur));   // 시한 잠금: step 1 is neither checked nor started now
            if (!deferFirst && AIPlanReceive.Recheck(firstShort != null, !ReferenceEquals(S.Plan.Current, first)))
            {
                var c0 = S.Plan.Current;
                AIStepRefusal.Clear(); recheck = CheckGoal(server, player, c0, c0.Count);
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step 1 {(firstShort != null ? $"short ({Trim(firstShort, 80)}): not cut, " : "")}P1/P2 then recheck -> {(recheck != null ? "hold" : ReferenceEquals(c0, first) ? "start" : "prep inserted")}");
            }
            if (!deferFirst && recheck == null) recheck = TakeForInvalidUseWhy(S.Plan.Current);
            // the events before the branch (지킬 것 1·3): P2 put in, P1 shortage, the dropped steps (5-6), the wait beside a station (5-7)
            if (p2Event != null) AddEventRecord(p2Event, force: true);
            if (p1Event != null) AddEventRecord(p1Event, force: true);
            if (drop != null) DropNote(drop, cut, src);   // 실행층 정비 ① 커밋 7 (5-6): after BindPlanLimits passed and the plan is set (지킬 것 3)
            SmeltWaitNote(server, player, S.Plan.Steps());   // 실행층 정비 ① 커밋 8 (5-7 2): the wait beside a station, as a fact (P2's pairs too)
            if (overlapAnswer) OverlapNotesAfterSet();   // 제련 겹침 G3 · G4: an overlap answer set — words only
            OverlapOwnPlan(server, player, overlapAnswer);   // 제련 겹침 3-1 ①: my row on the board and my takes' waits (smeltoverlap.on); queued, never sent here (M5)
            if (previousGoal != null && previousGoal.IsReal && previousGoal.kind == GoalKind.Use
                && steps.Count > 0 && steps[0] != null && steps[0].Do == AIGoalKinds.Of(GoalKind.Use).WireName)
            {
                AIBrain.TryDeclaredItemPublic(steps[0].Item ?? "", out ObjectID nextUseId, out _);
                int nextUseCount = AILifeGoalForm.CountFor(steps[0].Do, AIInventoryGoalForm.CountFor(GoalKind.Use, steps[0].Count));
                if (previousGoal.item == nextUseId && previousGoal.slot == GoalSlot(server, player, steps[0]) && previousGoal.count == nextUseCount)
                {
                    int carried = Math.Max(0, AIInventory.MovedForGoal(previousGoal));
                    if (carried > steps[0].UseDone) steps[0].UseDone = carried;
                }
            }
            if (deferFirst)
            {
                // 시한 잠금: taken — step 1 starts on a later tick once the lock is gone (not the cannot-start branch now)
                S._startCurrent = true;
                Applied++;
                AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, string.Join(" → ", steps.ConvertAll(x => x.Text)), a.why, a.say, "받음, 1단계는 다음 틱에 시작(시한 잠금)", secs, reply.RecallSummaryRaw, S._ansAbout);
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: report #{_reqReport} set taken under the detonate lock: step 1 '{S.Plan.Current?.Text}' starts on a later tick");
                AIPlayerSpikeMod.Reply($"AI 계획(위쪽 LLM) 받음, 1단계는 다음 틱에 시작(시한 잠금)", ChatKind.Status);
                return;
            }
            if (ChestFirstSkip(server, player, now))
            {
                // 상자분류정리 K3 3-6 (재검수 새5): step 1 passed over by the chest check — taken; the goal that ran ended; StartCurrentStep passes it next tick
                Applied++;
                AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, string.Join(" → ", steps.ConvertAll(x => x.Text)), a.why, a.say, "받음, 1단계는 상자 검사로 건너뜀", secs, reply.RecallSummaryRaw, S._ansAbout);
                AIPlayerSpikeMod.Reply("AI 계획(위쪽 LLM) 받음, 1단계는 상자 검사로 건너뜀", ChatKind.Status);
                return;
            }
            if (recheck != null && AIGearSets.PickOnly(S.Plan.Current) && AIGearSets.CanReady(server, player, S.Plan.Current.GearSet))
            {
                // step 1 wears a gear set the bag completes: what ran ends (an idle deposit first ends by itself), the fill runs, then StartCurrentStep checks the step again
                if (!DeferForIdleDeposit(server, player))
                {
                    DeferReceivedFirstStep(server, player, now, "새 계획 1단계 세팅 채우기", "received plan: gear set fill", "세팅 채우기");
                    FillGearSetNow(server, player, now);
                }
                Applied++;
                AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, string.Join(" → ", steps.ConvertAll(x => x.Text)), a.why, a.say, "받음, 세팅을 채운 뒤 1단계 시작", secs, reply.RecallSummaryRaw, S._ansAbout);
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: report #{_reqReport} set taken: step 1 '{S.Plan.Current.Text}' waits for the gear set's fill ({recheck})");
                AIPlayerSpikeMod.Reply("AI 계획(위쪽 LLM) 받음, 세팅을 채운 뒤 1단계 시작", ChatKind.Status);
                return;
            }
            if (AIPlanReceive.After(recheck) == AIPlanReceive.Branch.Hold)
            {
                // 지킬 것 4~6: whatever the error, taken and held at step 1 (Settle); the goal that ran ends first; the report queued
                ReceiveFailed(server, player, now, recheck);
                Applied++;
                AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, string.Join(" → ", steps.ConvertAll(x => x.Text)), a.why, a.say, "받음, 1단계 시작 못 함: " + recheck, secs, reply.RecallSummaryRaw, S._ansAbout);
                AIPlayerSpikeMod.Reply($"AI 계획(위쪽 LLM) 받음, 1단계 시작 못 함: {Trim(recheck, 80)}", ChatKind.Status);
                return;
            }
            if (DeferForIdleDeposit(server, player))
            {
                Applied++;
                AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, string.Join(" → ", steps.ConvertAll(x => x.Text)), a.why, a.say, "받음, 진행 중인 대기 맡기기 완료 후 1단계 시작", secs, reply.RecallSummaryRaw, S._ansAbout);
                AIPlayerSpikeMod.Reply("AI 계획(위쪽 LLM) 받음, 진행 중인 대기 맡기기 완료 후 1단계 시작", ChatKind.Status);
                return;
            }

            // 공용생활 큐 (R3 2a, 검수 G6): at the base the owed deposit goes first — only after step 1 was checked (a step 1 that cannot start
            // holds the plan there, above), only steps that can start now, never in a plan answering the host's own words
            ShareSetFront(server, player);
            DeferReturnFront(server, player);   // 상자분류정리 D-S1 규칙 6: a new plan while carrying outside every base with the bag full — the role chest steps first (off: nothing)
            if (StoreRouteFirst(server, player, now))
            {
                // 상자분류정리 K5 4-3-2: step 1 a store with nothing to put / no chest — taken; the goal that ran ended; StartCurrentStep acts on it next tick
                Applied++;
                string accepted = IsPlannedTidy(S.Plan.Current) ? "받음, 다음 틱에 본 기지 가방 정리 시작" : "받음, 1단계 보관은 다음 틱에 용도 상자로 정함";
                AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, string.Join(" → ", steps.ConvertAll(x => x.Text)), a.why, a.say, accepted, secs, reply.RecallSummaryRaw, S._ansAbout);
                AIPlayerSpikeMod.Reply("AI 계획(위쪽 LLM) " + accepted, ChatKind.Status);
                return;
            }
            if (OwedStoreFirst(server, player, now))
            {
                // K5b N3 (상자분류정리 K5 StoreRouteFirst's place): step 1 a store with no where holding another's share, no base chest reachable —
                // taken; the goal that ran ended; StartCurrentStep ends it as held next tick (a base chest found: its where set, SetGoalFrom below)
                Applied++;
                AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, string.Join(" → ", steps.ConvertAll(x => x.Text)), a.why, a.say, _owedFirstSplit ? "받음, 1단계 보관은 품목별로 나눠 다음 틱에 용도 상자로 정함" : "받음, 1단계 보관은 남의 몫이라 기지 상자에 닿을 때까지 들고 있음", secs, reply.RecallSummaryRaw, S._ansAbout);
                AIPlayerSpikeMod.Reply(_owedFirstSplit ? "AI 계획(위쪽 LLM) 받음, 1단계 보관은 품목별로 나눠 다음 틱에 용도 상자로 정함" : "AI 계획(위쪽 LLM) 받음, 1단계 보관은 남의 몫이라 기지 상자에 닿을 때까지 들고 있음", ChatKind.Status);   // review-bs Q3
                return;
            }
            using (AIFrameProf.S("pa.goal"))   // answer-stall.md: the end of the goal that ran and the new goal's start (their records) were here
            {
                if (ReferenceEquals(S.Plan.Current, steps[0]))
                { SetGoalFrom(server, player, steps[0], steps[0].Count, src); ApplyStepExtras(steps[0]); }   // 채집 손 규칙 K1
                else { var s0 = S.Plan.Current; SetGoalFrom(server, player, s0, s0.Count, src); ApplyStepExtras(s0); }   // 커밋 5: P2 put a step first (its CountIs: null = the default)
            }
        }
        finally
        {
            if (previousGoal != null) previousGoal.ordersBeforeTransfer = null;
        }
        Applied++;
        using (AIFrameProf.S("pa.result")) AIExperience.PlanResult("accepted", _reqReport, _reqTrigger, a.decision, string.Join(" → ", steps.ConvertAll(x => x.Text)), a.why, a.say, cutNote ?? "", secs, reply.RecallSummaryRaw, S._ansAbout);
        AIPlayerSpikeMod.Reply($"AI 목표(위쪽 LLM): {AIBrain.Goal.Text}{(steps.Count > 1 ? $" (계획 1/{steps.Count})" : "")}", ChatKind.Status);
    }

    private static bool DeferForIdleDeposit(World server, Entity player)
    {
        if (AIBrain.Goal.IsReal || IsInvalidUseStep(S.Plan.Current)) return false;
        if (AIPlanRules.IsHostTrigger(S.PlanTrigger) || !AtAnyBase(server, player)) return false;
        if (!AIBrain.TryRunningIdleDeposit(out ObjectID item, out int count)) return false;
        S._startCurrent = true;
        S._shareFrontPending = true;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: report #{_reqReport} set deferred while IDLE deposit runs ({item} {count}) — ShareSetFront and step 1 '{S.Plan.Current?.Text}' wait until it ends");
        return true;
    }

    private static bool CarrySameUse(World server, Entity player, AIGoal previous, PlanStep step)
    {
        if (previous == null || !previous.IsReal || previous.kind != GoalKind.Use
            || step == null || step.Do != AIGoalKinds.Of(GoalKind.Use).WireName) return false;
        AIBrain.TryDeclaredItemPublic(step.Item ?? "", out ObjectID item, out _);
        int count = AILifeGoalForm.CountFor(step.Do, AIInventoryGoalForm.CountFor(GoalKind.Use, step.Count));
        if (previous.item != item || previous.slot != GoalSlot(server, player, step) || previous.count != count) return false;
        step.UseDone = Math.Max(step.UseDone, AIInventory.MovedForGoal(previous));
        return true;
    }

    private static bool PrepareDeferredCurrentStep(World server, Entity player)
    {
        if (AIGearSets.Filling) return false;   // a gear swap waits for its confirmation
        if (S._startCurrent && AIPlanLockGate.Tick(AIDetonate.LockedFor(AIAgent.Cur) || AIWarpRuntime.IsTeleportLockedFor(AIAgent.Cur), false, true) == AIPlanLockGate.Go.CurrentStep)
        {
            if (S._shareFrontPending && AIBrain.IsIdleDepositInFlight()) return false;
            S._startCurrent = false;
            bool runFront = S._shareFrontPending;
            S._shareFrontPending = false;
            S._sameUseHandoff = false;
            if (S.Plan.Active)
            {
                var current = S.Plan.Current;
                if (CarrySameUse(server, player, AIBrain.Goal, current) && AIBrain.Goal.source != S.Plan.Source)
                {
                    // 같은 사용은 실행 중인 핫바 복원이나 이미 확정된 결과를 새 단계로 넘긴다.
                    S._sameUseHandoff = true;
                    return true;
                }
                if (AIBrain.Goal.IsReal && AIBrain.Goal.source != S.Plan.Source)
                    AIGoals.ClearGoal(new GoalEnd("시한 잠금 해제 후 새 계획 1단계를 시작하기 위해 이전 목표를 정리함", "replaced") { By = EndBy.Upper, ByAnswer = true });
                if (!AIBrain.Goal.IsReal)
                {
                    if (runFront) ShareSetFront(server, player);
                    return true;
                }
            }
        }
        return false;
    }

    // 채집 손 규칙 K1 (handrule-design 제작 쪽 K1, H5): a plan step's K3 extras (max_s, by, 위에서정함) onto the goal it just set —
    // after each SetGoalFrom of a plan step (StartNextStep, ApplyAnswer's two, AIPlanner.Materials); a step without them: the defaults
    internal static void ApplyStepExtras(PlanStep st)
    {
        var g = AIGoals.Goal; if (st == null || g == null) return;
        g.maxSeconds = st.MaxSeconds; g.by = st.By ?? ""; g.fromAbove = st.FromAbove; g.endWhy = ""; g.stepText = StepShown(st); g.byCode = S.Plan.ByCode.Contains(st) || st.WhereByCode;
    }

    private static int GoalSlot(World server, Entity player, PlanStep st)
        => AISlotPins.GoalSlot(st, AIBody.Current is InventorySkill running ? running.UseSwap(server, player) : (-1, -1));

    // The goal of a plan step. count: the step's own count (st.Count) or what is left of it after the preparation before it
    // (st.GoalCount) — the caller names which.
    private static void SetGoalFrom(World server, Entity player, PlanStep st, int count, string source)
    {
        string d = st.Do, item = st.Item;
        if (!AIGoalKinds.TryWire(d, out GoalKind kind)) kind = GoalKind.Follow;
        ObjectID id = ObjectID.None; string nm = "";
        if (kind == GoalKind.Use) AIBrain.TryDeclaredItemPublic(item ?? "", out id, out nm);
        else if (kind == GoalKind.Hunt && !string.IsNullOrEmpty(item) && item != "null") AIBrain.TryDeclaredItemPublic(item, out id, out nm);
        else if (kind == GoalKind.Gather || kind == GoalKind.Craft || kind == GoalKind.Place || kind == GoalKind.Farm || kind == GoalKind.Cook || kind == GoalKind.Maintenance || kind == GoalKind.Smelt || AIGoalKinds.IsInventory(kind) || ((kind == GoalKind.Store || kind == GoalKind.ClearFloor) && !string.IsNullOrEmpty(item) && item != "null")) AIBrain.TryItemPublic(item ?? "", out id, out nm);
        bool keepUnusedCount = d == "maintain" && AIMaintenanceRules.IsUnusedSalvage(AILifeGoalForm.Text(st.Mode), st.From);
        if (!keepUnusedCount)
            count = AILifeGoalForm.CountFor(d, AIInventoryGoalForm.CountFor(kind, count));
        var pins = AISlotPins.ForGoal(st);   // given: the goal follows its pieces from the slots the step names; else it is set at their slots now
        AIGoals.SetGoal(server, player, kind, id, nm, kind == GoalKind.Place && count < 1 ? 1 : count, source, st.Where, st.Keep, pins != null ? st.Slot : GoalSlot(server, player, st), st.Mode, st.Second, st.MaxCount, st.MaxOrder, st.CountIs, slots: pins != null ? st.Slots : AISlotPins.SlotsNow(st), all: st.All, from: st.From, pins: pins, gearSet: st.GearSet);
        if (kind == GoalKind.Use && st.UseDone > 0)
        {
            AIInventory.CarryUseProgress(AIGoals.Goal, st.UseDone);
            AIExperience.NoteUseCarried(AIGoals.Goal, st.UseDone);
        }
        else if (kind == GoalKind.Maintenance && st.CarriesDone && st.UseDone > 0) AIMaintenance.CarrySalvageDone(st.UseDone);
        if (!S.Plan.ByCode.Contains(st)) LinkEscortGrave(server);
    }

    // What the answer does with the host's instructions (합의 2; AIHostOrders.ApplyAnswer): "order" for the latest, if the
    // answer's report carried it (검수 F1), "orders" for earlier open ones (재검수 R3). Fields only (재검수 R2): no order, no
    // change. Returns the instructions this answer follows (a set answer's source carries them).
    private static List<HostOrder> OnOrder(World server, Entity player, float now, PlanAnswerJ a, bool talkOnly,
        bool refusedAll, string cutNote, out AIHostOrders.KeepFollowTargets explicitFollow, out OrderCompletionConflictReplanPayload completionConflict, out string completionConflictKey)
    {
        completionConflict = null; completionConflictKey = null;
        string order = a.order;
        IDictionary<int, string> orders = a.orders;
        if (refusedAll && S.Plan.Active && AIGoals.Goal.IsReal && AIGoals.Goal.source == S.Plan.Source)   // a set refused whole while this plan's step runs: an order the answer calls ended stays open while steps are left or the goal is not done
        {
            string pending = "";
            bool unfinished = S.Plan.HasNext;
            if (unfinished) pending = $"현재 계획에 아직 {S.Plan.Rest().Count}개 후속 단계가 남아 있음";
            else unfinished = AIGoals.CompletionPending(server, player, now, out pending);
            if (unfinished)
            {
                var blocked = new List<int>();
                foreach (var carried in S.Orders.Carried(S.Plan.Source))
                {
                    if (carried == S.Orders.Latest)
                    {
                        if (AIPlanRules.OrderApplies(S._reqOrderSeq, carried.Id) && AIPlanRules.OrderState(order) == "끝남")
                        { order = null; blocked.Add(carried.Id); }
                    }
                    else if (AIPlanRules.EarlierOrderApplies(carried.Id, S._reqOrderSeq) && orders != null &&
                        orders.TryGetValue(carried.Id, out string state) && AIPlanRules.OrderState(state) == "끝남")
                    {
                        if (ReferenceEquals(orders, a.orders)) orders = new Dictionary<int, string>(a.orders);
                        orders.Remove(carried.Id);
                        blocked.Add(carried.Id);
                    }
                }
                if (blocked.Count > 0)
                {
                    completionConflictKey = $"{S.Plan.Source}|{AIGoals.GoalRevision}|{string.Join(",", blocked)}|{pending}";
                    completionConflict = new OrderCompletionConflictReplanPayload(blocked, S.Plan.Source, pending, cutNote);
                    AIPlayerSpikeMod.Log("ORDER completion unconfirmed: " + AIReportEventsReplan.RenderOrderCompletionConflict(completionConflict));
                }
            }
        }
        return S.Orders.ApplyAnswer(order, orders, _reqTrigger, S._reqOrderSeq, talkOnly,
            OrderNoteValue.OfAnswer(_reqReport, a.why), a.why, OnOrderChanged,
            m => AIPlayerSpikeMod.Log($"ORDER {AIAgent.Cur.Name} (report #{_reqReport}): {m}"), out explicitFollow);
    }

    private static void ReportCompletionConflict(World server, Entity player, OrderCompletionConflictReplanPayload conflict, string key)
    {
        if (conflict == null) return;
        string scope = $"{S.Plan.Source}|{AIGoals.GoalRevision}";
        if (S.CompletionConflictScope != scope)
        {
            S.CompletionConflictScope = scope;
            S.ReportedCompletionConflicts.Clear();
        }
        if (!S.ReportedCompletionConflicts.Add(key)) return;
        RequestReplan(server, player, EventRecord.ReplanOrderCompletionConflict(conflict));
    }

    // null when the answer can be applied. staleWhy (not a rejection by itself): the answer came too late or for another
    // state; AIPlanRules.OnStale decides what that means for this trigger. cut / cutWhy (실게임4 K1, not a rejection
    // either): the first step of a set answer that cannot be taken now and why, -1 when all can; the steps before it are
    // set, the say and order are applied anyway (AIPlanRules.PlanCut).
    private static string CheckReason(World server, Entity player, PlanAnswerJ a, List<PlanStep> steps, float secs, out string staleWhy, out int cut, out string cutWhy, out string firstShort)
    {
        staleWhy = null; cut = -1; cutWhy = null; firstShort = null;
        if (a == null || string.IsNullOrEmpty(a.decision)) return "답 JSON이 없음";
        int reqRev = S.Delivery?.Rev ?? 0;
        int reqDowns = S.Delivery?.Downs ?? AIVitals.Downs;
        string reqPlanSource = S.Delivery?.PlanSource;
        if (a.@for == null || a.@for.report != _reqReport || a.@for.goal_rev != reqRev) return $"답의 for가 보낸 보고와 다름(report {a.@for?.report}/{_reqReport}, goal_rev {a.@for?.goal_rev}/{reqRev})";
        // the goal revision moves with every plan step too; steps of the same plan going on, or that plan ending well while
        // nothing else came, are not a new state (실게임2 N1, 실게임3 M1)
        bool heldView = AIPlanRules.HeldView(S.Plan.IsHeld, AIBrain.Goal.IsReal);   // a held plan with no other goal: its key
        if (AIPlanRules.RevStale(reqRev, AIBrain.GoalRevision, reqPlanSource, AIPlanRules.PlanNow(S.Plan.Active || heldView, AIPlanRules.PlanKey(S.Plan.Active, S.Plan.Source, heldView, S.Plan.Held?.Source), S._ansEnded, AIBrain.Goal.IsReal))) staleWhy = $"오래된 답: 목표 수정 번호가 바뀜({reqRev}→{AIBrain.GoalRevision})";
        else if (AIVitals.Downs != reqDowns) staleWhy = "오래된 답: 기다리는 동안 쓰러짐";
        // A slow answer still applies when the goal, down state and current conditions agree.
        if (a.decision == "hold" || a.decision == "ask" || a.decision == "keep") return null;
        if (a.decision != "set") return $"모르는 decision '{a.decision}'";
        if (steps == null || steps.Count == 0) return "set에 goal이나 plan이 없음";
        // step 1 starts now: checked against the world now; later steps only for their form (the world will differ)
        int max = steps.Count;
        AIStepShort.Clear();
        if (StationIntentFilter(server, player, steps, staleWhy != null, out cutWhy)) { cut = 0; return null; }   // 시설 계획 겹침: the base station steps taken first out (every step out: refused)
        AIStepRefusal.Clear();
        var errs = new List<string> { CheckGoal(server, player, steps[0], steps[0].Count) };
        if (errs[0] != null && IsFirstStepTakeForInvalidUse(steps)) errs[0] = StepForm(steps[0]);
        // a step 1 whose aim already holds (a goto / home where it stands) is not cut: taken, its goal ends done at its first check
        if (AIStepRefusal.Take().Met && errs[0] != null) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: report #{_reqReport} step 1/{steps.Count} '{steps[0].Text}' already met — {errs[0]}; taken, its goal ends done at once"); errs[0] = null; }
        // 실행층 정비 ① 커밋 5 (5-1 R1, 지킬 것 1·7): a first step that is only short is not cut — P1 · P2 then a second check (Apply)
        if (errs[0] != null && AIStepShort.Marked) { firstShort = errs[0]; errs[0] = null; }
        for (int i = 1; i < steps.Count && i < max; i++)
        {
            string formErr = StepForm(steps[i]) ?? CraftRefused(server, steps[i]);
            errs.Add(formErr);
        }
        cut = AIPlanRules.PlanCut(errs);
        cutWhy = cut >= 0 ? errs[cut] : null;
        if (cut == 0) cutWhy = AIStepResult.WithFacility(FacilityFact(steps[0].Do, steps[0].Item, steps[0].Where, steps[0].Mode), cutWhy);
        return null;
    }

    // What my bag's slots hold now, pouches too (null: not readable).
    private static Dictionary<int, SlotPin> BagSlotsNow(World server, Entity player)
    {
        try
        {
            var bag = new Dictionary<int, SlotPin>();
            foreach (int slot in AIInventory.CarriedSlots(server, player)) if (SlotNow(server, player, slot) is SlotPin at) bag[slot] = at;
            return bag;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the bag slots of a report could not be read", e); return null; }
    }
    private static SlotPin SlotNow(World server, Entity player, int slot)
        => !AIInventory.Read(server, player, slot, out var x) ? null : x.objectID == ObjectID.None ? new SlotPin(slot, "", 0) : new SlotPin(slot, x.objectID.ToString(), x.variation, (int)x.objectID, x.auxDataIndex);
    // The answer's steps that name bag slots keep what these held in the report it answers.
    private static void PinSlots(List<PlanStep> steps)
    {
        AISlotPins.Pin(steps, S.Delivery?.BagShown, item => AIBrain.TryItemPublic(item ?? "", out ObjectID id, out _) ? id.ToString() : null);
    }
    private static string SlotPinWhy(World server, Entity player, PlanStep st) => AISlotPins.Why(st, slot => SlotNow(server, player, slot), AIMaintenance.InStation);
    // The bag changed (AIInventory.WatchSlots): the pins of the report on its way, of the plan's steps, of the stopped plan's and of the steps an answer left out follow their pieces.
    internal static void FollowPins(SlotLook look)
    {
        var bag = S.Delivery?.BagShown;
        if (bag != null) foreach (var kv in bag) kv.Value.Follow(look);
        var holders = S._pinSteps; holders.Clear();
        S.Plan.KeepsSteps(holders);
        if (S.Plan.StoppedAt != null) holders.Add(S.Plan.StoppedAt);
        var rest = S.Plan.StoppedRest;
        if (rest != null) for (int i = 0; i < rest.Count; i++) holders.Add(rest[i]);
        var dropped = S.PlanDrop.Steps;
        if (dropped != null) for (int i = 0; i < dropped.Count; i++) holders.Add(dropped[i]);
        for (int i = 0; i < holders.Count; i++)
        {
            var pins = holders[i]?.SlotPins;
            if (pins != null) for (int k = 0; k < pins.Count; k++) pins[k].Follow(look);
        }
        holders.Clear();
    }

    private static string CheckFarmRootConfirm(World server, List<PlanStep> steps, int maxCount)
    {
        if (server == null || steps == null || steps.Count == 0 || maxCount <= 0) return null;
        var farmPlan = AIBasePlan.MainFarmPlan();
        var dec = S.RootPlantConfirm.Evaluate(
            steps,
            maxCount,
            raw => AIBrain.TryItemPublic(raw ?? "", out ObjectID sid, out _) && sid != ObjectID.None
                && AIFarm.IsSeed(server, sid) && AIFarm.IsRootPlantSeed(server, sid)
                ? sid.ToString() : null,
            farmPlan);
        return dec.Hold ? dec.Reason : null;
    }

    private static bool IsFirstStepTakeForInvalidUse(IList<PlanStep> steps)
    {
        if (!AIPlanRules.IsTakeFollowedBySameItemUse(steps, 0)) return false;
        return AIBrain.TryDeclaredItemPublic(steps[0].Item ?? "", out ObjectID id, out _)
            && AIInventory.InvalidUseWhy(id, 0) != null;
    }

    // Blocks a take step before walking when it is immediately followed by a use of the same non-usable item.
    private static string TakeForInvalidUseWhy(PlanStep st)
    {
        if (st == null) return null;
        var plan = S.Plan.Steps();
        int idx = plan.IndexOf(st.Origin);
        if (!AIPlanRules.IsTakeFollowedBySameItemUse(plan, idx)) return null;
        if (!AIBrain.TryDeclaredItemPublic(st.Item ?? "", out ObjectID id, out _)) return null;
        string invalidUseWhy = AIInventory.InvalidUseWhy(id, 0);
        return invalidUseWhy == null ? null : AIInventoryRules.TakeForInvalidUseReason(st.Item, invalidUseWhy);
    }

    private static bool IsInvalidUseStep(PlanStep st)
    {
        if (st == null) return false;
        if (TakeForInvalidUseWhy(st) != null) return true;
        if (st.Do == AIGoalKinds.Of(GoalKind.Use).WireName
            && AIBrain.TryDeclaredItemPublic(st.Item ?? "", out ObjectID uid, out _))
            return AIInventory.InvalidUseWhy(uid, 0) != null;
        return false;
    }

    // 사용자 플레이 3 F (2부 882.6 ChatGPT craft WaterCan, blocked at every workbench "대체 재료 또는 출력 규칙 미확인"): a craft step
    // whose recipe the executor cannot make at any station is a step that cannot be taken — cut there like any other, said in
    // last_answer_rejected, so the upper LLM mends the plan in its next answer.
    private static string CraftRefused(World server, PlanStep s)
    {
        if (s == null || s.Do != AIGoalKinds.Of(GoalKind.Craft).WireName || !AIBrain.TryItemPublic(s.Item ?? "", out ObjectID cid, out _)) return null;
        string why = AICraft.ExecutorRefuses(server, cid);
        return why == null ? null : $"craft {s.Item}: {why}";
    }

    // A later plan step: a known kind, a known item where one is needed, a count in range.
    private static string StepForm(PlanStep s)
    {
        string d = s.Do;
        if (AIInventoryGoalForm.GearSetForm(s) is string setForm) return setForm;
        if ((s.From != null || s.FromInvalid) && (d != "maintain" || AILifeGoalForm.Text(s.Mode) != "salvage"))
            return "from은 maintain salvage에서만 사용 가능";
        string limitForm = AIGatheringRules.LimitForm(d, s.Count, s.MaxCount, s.MaxOrder);
        if (limitForm != null) return limitForm;
        string lifeForm = AILifeGoalForm.Check(s);
        if (lifeForm != null) return lifeForm;
        if (d == "maintain")
            return AILifeGoalForm.Text(s.Item) == null || AIBrain.TryItemPublic(s.Item, out _, out _) ? null : $"모르는 품목 '{s.Item}'";
        if (d == AIGoalKinds.Of(GoalKind.Smelt).WireName)   // 2026-11-08 자동 가공 (form checked in AILifeGoalForm.Check)
            return AILifeGoalForm.Text(s.Item) == null || AIBrain.TryItemPublic(s.Item, out _, out _) ? null : $"모르는 품목 '{s.Item}'";
        if (d == "farm" || d == "cook")
        {
            if (AILifeGoalForm.Text(s.Item) != null && !AIBrain.TryItemPublic(s.Item, out _, out _)) return $"모르는 품목 '{s.Item}'";
            if (AILifeGoalForm.Text(s.Second) != null && !AIBrain.TryItemPublic(s.Second, out _, out _)) return $"모르는 품목 '{s.Second}'";
            return null;
        }
        if (d == AIGoalKinds.Of(GoalKind.Sleep).WireName)
            return AILifeGoalForm.Text(s.Item) != null || AILifeGoalForm.Text(s.Where) != null || s.Count != -1 || s.Keep != -1 || s.Slot != -1
                || s.Slots != null || s.AllGiven || s.SlotsInvalid || s.AllInvalid ? "잠자기는 인자를 받지 않음" : null;
        if (d == AIGoalKinds.Of(GoalKind.Use).WireName)
            return AIInventoryGoalForm.Check(s) ?? (AIBrain.TryDeclaredItemPublic(s.Item ?? "", out _, out _) ? null : $"모르는 품목 '{s.Item}'");
        if (AIChestPointRules.IsVerbWire(d)) return AIChestPointRules.Form(s);
        if (AIGoalKinds.TryWire(d, out var ik) && (AIGoalKinds.IsInventory(ik) || ik == GoalKind.Store))
        {
            string form = AIInventoryGoalForm.Check(s);
            if (form != null) return form;
            return AIInventoryGoalForm.NoItem(s.Item) || AIBrain.TryItemPublic(s.Item, out _, out _) ? null : $"모르는 품목 '{s.Item}'";
        }
        if (d == AIGoalKinds.Of(GoalKind.Gather).WireName || d == AIGoalKinds.Of(GoalKind.Craft).WireName)
        {
            if (!AIBrain.TryItemPublic(s.Item ?? "", out _, out _)) return $"모르는 품목 '{s.Item}'";
            int hi = AIGoalKinds.Of(d == AIGoalKinds.Of(GoalKind.Gather).WireName ? GoalKind.Gather : GoalKind.Craft).PlannerMaxCount;
            if (s.Count < 1 || s.Count > hi) return $"개수 범위 밖({s.Count})";
            return null;
        }
        if (d == AIGoalKinds.Of(GoalKind.Home).WireName || d == AIGoalKinds.Of(GoalKind.Farm).WireName || d == AIGoalKinds.Of(GoalKind.Cook).WireName || d == AIGoalKinds.Of(GoalKind.Explore).WireName || d == AIGoalKinds.Of(GoalKind.Follow).WireName) return null;
        // 제작대-놓기 §2.3: the where's form; place also a known item and a count in range
        if (d == AIGoalKinds.Of(GoalKind.Goto).WireName) return AIPlaces.WhereForm(d, s.Where);
        // 실기 D9: recover_grave takes a where (the grave tile) only; left out = the latest grave of lost_on_down
        if (d == AIGoalKinds.Of(GoalKind.Grave).WireName)
            return AILifeGoalForm.Text(s.Item) != null || s.Count >= 0 || s.Keep >= 0 || s.Slot >= 0 ? "recover_grave는 where만 받음(item·count·keep·slot 없음)" : AIGraveRules.WhereForm(s.Where);
        if (d == AIGoalKinds.Of(GoalKind.Hunt).WireName)
            return AIBossHunt.CheckForm(s);
        if (d == AIGoalKinds.Of(GoalKind.Place).WireName)
        {
            if (!AIBrain.TryItemPublic(s.Item ?? "", out _, out _)) return $"모르는 품목 '{s.Item}'";
            if (s.Count > AIGoalKinds.Of(GoalKind.Place).PlannerMaxCount) return $"개수 범위 밖({s.Count})";
            return AIPlaces.WhereForm(d, s.Where);
        }
        if (d == AIGoalKinds.Of(GoalKind.Pickup).WireName)
        {
            if (s.OtherField) return "pickup은 where(tile:x,y)만 받음";
            if (string.IsNullOrWhiteSpace(s.Where)) return "pickup에는 where가 필요함(tile:x,y 꼴)";
            if (!AIPlaces.Parse(s.Where, out var pr, out _) || pr == null || pr.Kind != "tile") return "pickup의 where는 tile:x,y 꼴이어야 함";
            return null;
        }
        if (d == AIGoalKinds.Of(GoalKind.ClearFloor).WireName)
        {
            if (s.OtherField || s.Count != -1) return "clear_floor는 where와 선택 item만 받음";
            if (string.IsNullOrWhiteSpace(s.Where) || s.Where == AILifeGoalForm.InvalidSelector) return "clear_floor에는 where가 필요함(tile:x,y · rect:x1,y1,x2,y2 · line:x1,y1,x2,y2)";
            if (!AIPlaces.Parse(s.Where, out var pr, out string pwhy) || pr == null || (pr.Kind != "tile" && pr.Kind != "rect" && pr.Kind != "line"))
                return AIStepRefusal.WhereWords(string.IsNullOrEmpty(pwhy) ? "clear_floor의 where는 tile:x,y · rect:x1,y1,x2,y2 · line:x1,y1,x2,y2 꼴이어야 함" : pwhy);
            if (s.Item == AILifeGoalForm.InvalidSelector) return $"모르는 품목 '{s.Item}'";
            if (!string.IsNullOrEmpty(s.Item) && s.Item != "null" && !AIBrain.TryItemPublic(s.Item, out _, out _)) return $"모르는 품목 '{s.Item}'";
            return null;
        }
        return $"모르는 goal.do '{d}'";
    }

    // One goal against the world now (an answer's goal, or a plan step when it starts). count: the step's own count (st.Count)
    // or what is left of it after the preparation before it (st.GoalCount) — the caller names which. Each form check below
    // builds its own step from the fields that check reads.
    private static string CheckGoal(World server, Entity player, PlanStep st, int count)
    {
        if (AIInventoryGoalForm.GearSetForm(st) is string setForm) return setForm;
        if (AIInventoryGoalForm.IsTidy(st)) return StepForm(st);
        string d = st.Do, item = st.Item, where = st.Where, mode = st.Mode, second = st.Second;
        int keep = st.Keep, slot = st.Slot, maxCount = st.MaxCount, maxOrder = st.MaxOrder;
        int[] slots = st.Slots;
        bool all = st.All, slotsInvalid = st.SlotsInvalid, allInvalid = st.AllInvalid, allGiven = st.AllGiven, countGiven = st.CountGiven;
        if ((st.From != null || st.FromInvalid) && (d != "maintain" || AILifeGoalForm.Text(mode) != "salvage"))
            return "from은 maintain salvage에서만 사용 가능";
        string limitForm = AIGatheringRules.LimitForm(d, count, maxCount, maxOrder);
        if (limitForm != null) return limitForm;
        var formStep = new PlanStep(d, item, count, where, keep, slot, mode, second) { Slots = slots, All = all, From = st.From, FromInvalid = st.FromInvalid, SlotsInvalid = slotsInvalid, AllInvalid = allInvalid, AllGiven = allGiven, CountGiven = countGiven, OtherField = st.OtherField };
        string lifeForm = AILifeGoalForm.Check(formStep);
        if (lifeForm != null) return lifeForm == AILifeGoalForm.FarmWhereForm ? AIStepRefusal.WhereWords(lifeForm) : lifeForm;   // a farm where of a wrong form: the where is the cause
        if (d == "maintain")
        {
            string form = StepForm(formStep);
            if (form != null) return form;
            ObjectID maintenanceItem = ObjectID.None;
            if (AILifeGoalForm.Text(item) != null) AIBrain.TryItemPublic(item, out maintenanceItem, out _);
            if (st.CarriesDone && st.UseDone >= st.Count) return AIStepRefusal.MetWords($"이미 {st.UseDone}개를 분해함");
            // a piece gone from the bag is said before anything about what its old slot holds now
            string gone = AISlotPins.AnyOut(st) ? SlotPinWhy(server, player, st) : null;
            if (gone != null) return gone;
            slot = AISlotPins.SlotNow(st); slots = AISlotPins.SlotsNow(st);   // where its pieces are now
            return AIMaintenance.CheckGoal(server, player, maintenanceItem, slot, mode, where, slots, all, st.From) ?? SlotPinWhy(server, player, st);
        }
        if (d == AIGoalKinds.Of(GoalKind.Smelt).WireName)
        {
            string form = StepForm(new PlanStep(d, item, count, where, keep, slot, mode, second));
            if (form != null) return form;
            ObjectID smeltItem = ObjectID.None;
            if (AILifeGoalForm.Text(item) != null) AIBrain.TryItemPublic(item, out smeltItem, out _);
            return AISmelt.CheckGoal(server, player, AILifeGoalForm.Text(mode), smeltItem, count, where);
        }
        if (d == "farm" || d == "cook")
        {
            string form = StepForm(new PlanStep(d, item, count, where, keep, slot, mode, second));
            if (form != null) return form;
            if (d == "farm" && AIFarmPlotBook.OutsideFarmRoom(where, mode) is string room) return AIStepRefusal.WhereWords(room);   // the where rule (the farm room) holds for explicit selectors too
            if (d == "farm" && AIFarm.CanHarvestNow(server, player, AILifeGoalForm.Text(mode), where) is string harvestWhy) return harvestWhy;
            // Explicit selectors are narrowed in the tree; physical validity is checked at execution.
            if (AILifeGoalForm.Text(mode) != null || AILifeGoalForm.Text(item) != null || AILifeGoalForm.Text(second) != null || AILifeGoalForm.Text(where) != null) return null;
        }
        // sleep and use check form only (and that the piece a use's slot meant is in the bag); non-usable items block immediately at execution with a clear reason.
        if (d == AIGoalKinds.Of(GoalKind.Sleep).WireName) return StepForm(formStep);
        int useAt = AISlotPins.SlotNow(st);   // the running use has emptied the hotbar slot it swapped the piece into: the same use taken again ends with it
        if (d == AIGoalKinds.Of(GoalKind.Use).WireName && GoalSlot(server, player, st) != useAt && SlotNow(server, player, useAt)?.Item == "") return StepForm(formStep);
        if (d == AIGoalKinds.Of(GoalKind.Use).WireName) return StepForm(formStep) ?? SlotPinWhy(server, player, st);
        // look / sort_chest: the form, then only whether the where names a chest this member knows (the way, the contents: when the step runs)
        if (AIChestPointRules.IsVerbWire(d)) return StepForm(formStep) ?? AIStepRefusal.WhereWords(AIInventory.ChestPointKnownWhy(server, player, where));
        if (AIGoalKinds.TryWire(d, out var ik) && (AIGoalKinds.IsInventory(ik) || ik == GoalKind.Store && (!AIInventoryGoalForm.NoItem(item) || keep >= 0 || slot >= 0 || count > 0 || !string.IsNullOrEmpty(where))))
        {
            string form = StepForm(new PlanStep(d, item, count, where, keep, slot) { GearSet = st.GearSet, GearSetInvalid = st.GearSetInvalid });
            if (form != null) return form;
            if (ik == GoalKind.Drop && AIInventory.DropUnconfirmed(st)) return null;
            ObjectID iid = ObjectID.None;
            if (!AIInventoryGoalForm.NoItem(item)) AIBrain.TryItemPublic(item, out iid, out _);
            return AIInventory.CheckGoal(server, player, ik, iid, AIInventoryGoalForm.CountFor(ik, count), where, keep, slot, st.GearSet) ?? SlotPinWhy(server, player, st);
        }
        if (d == AIGoalKinds.Of(GoalKind.Gather).WireName)
        {
            if (!AIBrain.TryItemPublic(item ?? "", out ObjectID id, out _)) return $"모르는 품목 '{item}'";
            if (!AIKnowledge.KnownItems(server, player).Contains(id)) return $"아직 알게 되지 않은 품목 '{item}'";
            if (count < 1 || count > AIGoalKinds.Of(GoalKind.Gather).PlannerMaxCount) return $"개수 범위 밖({count})";
            return null;
        }
        if (d == AIGoalKinds.Of(GoalKind.Craft).WireName)
        {
            if (!AIBrain.TryItemPublic(item ?? "", out ObjectID cid, out _)) return $"모르는 품목 '{item}'";
            if (AICook.IsCookedFood(server, cid, 0)) return $"요리한 음식 '{item}'은 craft가 아니라 cook 목표로 만든다";
            // 2026-11-08 자동 가공: a result only a ProcessResources station makes (CopperBar), or a craft aimed at such a
            // station, is refused with the smelt form to use instead
            string craftAt = AILifeGoalForm.Text(where);
            bool autoWhere = craftAt != null && craftAt.StartsWith("station:", StringComparison.Ordinal) && Enum.TryParse(craftAt.Substring(8, Math.Max(0, craftAt.IndexOf('@') - 8)), out ObjectID whereId) && AISmelt.IsProcessStation(server, whereId);
            if (AISmelt.IsSmeltOnly(server, player, cid) || autoWhere)
            {
                string skey = autoWhere ? craftAt : null;
                if (skey == null && AISmelt.Resolve(server, player, "put", cid, null, out string resolved) == null) skey = resolved;
                var kinds = AISmelt.StationKindsFor(server, cid);
                string why = AISmeltRules.CraftRejected(item, kinds.Count > 0 ? string.Join("/", kinds) : "", skey);
                AIPlayerSpikeMod.Log($"PLAN: craft {item}{(craftAt != null ? " at " + craftAt : "")} refused — auto processing: {why}");
                AIStepRefusal.AddItems(kinds.ConvertAll(x => x.ToString()));
                return why;
            }
            string noWay = string.IsNullOrEmpty(craftAt) ? AICraft.CraftWayRefusal(server, player, cid) : AICraft.KnownRecipe(server, player, cid, out _) ? null : AICraft.ChainFact(server, player, cid); if (noWay != null) return noWay;   // no place to make it: the chain to it; a where (F15) checks the recipe only
            string heldOut = string.IsNullOrEmpty(craftAt) ? AIBasePlanPlace.CraftHeld(server, player, cid) : null;
            if (heldOut != null) return heldOut;
            string refused = CraftRefused(server, new PlanStep(d, item, count, where));   // 사용자 플레이 3 F: a recipe the executor cannot make
            if (refused != null) return refused;
            if (count < 1 || count > AIGoalKinds.Of(GoalKind.Craft).PlannerMaxCount) return $"개수 범위 밖({count})";
            return null;
        }
        if (d == AIGoalKinds.Of(GoalKind.Store).WireName)
        {
            ObjectID sid = ObjectID.None;
            if (!string.IsNullOrEmpty(item) && item != "null" && !AIBrain.TryItemPublic(item, out sid, out _)) return $"모르는 품목 '{item}'";
            if (AIBase.Storable(server, player, sid).Count == 0) return sid != ObjectID.None ? $"가방에 넣을 것이 없음(bag_storable 참고): {sid}" : "가방에 넣을 것이 없음(bag_storable 참고, 잠근 품목 제외)";
            return null;
        }
        if (d == AIGoalKinds.Of(GoalKind.Home).WireName) return AIBase.BaseDist(AIBody.Pos(server, player)) > AIBase.HomeArrive ? null : AIStepRefusal.MetWords("이미 기지에 있음");
        if (d == AIGoalKinds.Of(GoalKind.Farm).WireName)
        {
            string refusal = AIFarm.CanFarm(server, player, out var shovelItems);
            if (refusal != null) AIStepRefusal.AddItems(shovelItems);
            return refusal;
        }
        if (d == AIGoalKinds.Of(GoalKind.Cook).WireName) return AICook.CanCook(server, player);
        if (d == AIGoalKinds.Of(GoalKind.Explore).WireName) return null;
        if (d == AIGoalKinds.Of(GoalKind.Follow).WireName) return CheckFollowGoal(server, player, where);
        if (d == AIGoalKinds.Of(GoalKind.Goto).WireName) return AIPlaceGoal.CheckGoto(server, player, where);   // 제작대-놓기 §2.3
        if (d == AIGoalKinds.Of(GoalKind.Place).WireName) return AIPlaceGoal.CheckPlace(server, player, item, count, where);
        if (d == AIGoalKinds.Of(GoalKind.Pickup).WireName) return StepForm(formStep) ?? AIPlaceGoal.CheckPickup(server, player, where);
        if (d == AIGoalKinds.Of(GoalKind.ClearFloor).WireName)
        {
            string form = StepForm(formStep);
            if (form != null) return form;
            if (!string.IsNullOrEmpty(item) && item != "null")
            {
                if (!AIBrain.TryItemPublic(item, out ObjectID cfId, out _)) return $"모르는 품목 '{item}'";
                if (!AIHoeFloor.IsNaturalFloorItem(server, cfId)) return $"'{item}'은(는) 괭이로 치우는 자연 바닥이 아님";
            }
            return null;
        }
        if (d == AIGoalKinds.Of(GoalKind.Grave).WireName)   // 실기 D9: the form, then whether that grave is known / still there / mine
            return StepForm(new PlanStep(d, item, count, where, keep, slot)) ?? AIGrave.CheckGoal(server, player, where);
        if (d == AIGoalKinds.Of(GoalKind.Hunt).WireName)
        {
            string formErr = AIBossHunt.CheckForm(formStep, out StepWhy formFailKind);
            if (formErr != null) return AIStepRefusal.WhyWords(formErr, formFailKind);
            string huntErr = AIBossHunt.CheckGoal(server, player, item, where, out StepWhy goalFailKind);
            return AIStepRefusal.WhyWords(huntErr, goalFailKind);
        }
        return $"모르는 goal.do '{d}'";
    }

    // TEST ONLY: one GET /v1/health from inside the game (does the game allow plain http to localhost?).
    public static void HealthProbe()
    {
        _health = UnityWebRequest.Get(BridgeUrl + "/v1/health");
        _health.timeout = 10;
        _health.SendWebRequest();
        AIPlayerSpikeMod.Log($"PLANNER: health probe sent to {BridgeUrl}/v1/health");
    }

    // cut at n characters without splitting a surrogate pair
    private static string Trim(string s, int n) => string.IsNullOrEmpty(s) ? s : AIJoinEnd.Cut(s, n);
}
