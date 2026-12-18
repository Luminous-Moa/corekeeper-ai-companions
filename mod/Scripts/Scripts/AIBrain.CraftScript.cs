// AIBrain — the ① rules' wiring (실행층 정비 ① 설계 2장·6장, 커밋 3; the rules and their numbers are Core/AICraftScript.cs).
// Craft steps and idle work choose from the current rows and recheck their picks at the next tick.
// What the rules change while they are in charge:
//  - rows loaded into the build (design 2-6): the give / drop rows, the equip / hold direct leaf (whatever the menu's hold),
//    the chest errand of a store / take naming no chest — added after the bag surface (InventoryChoiceSurface) left the
//    ordinary per-item rows out, so they stay;
//  - an open bag menu, life list or gather list is closed when a ① step starts or a fight ends (2-7);
//  - the give skill's limits (approach 20 s, receipt 6 s, AIGiveLimits) hold for the step's give (2-5 3);
//  - a blocked step ('막힘' 후보) ends not done (AIGoals.EndBlocked): the plan is held at it and reported;
//  - a running pick is reviewed every CraftScriptHeartbeatSeconds.
// Lines: "DECISION #n SCRIPT rule=… area=craft" per pick, "SCRIPT-BLOCKED step='…' why='…' recheck=none area=craft" per
// blocked step (recheck: the plan's C5 — 커밋 5), "SCRIPT-STATS (60s|end) … area=craft".
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBrain
{
    public const float CraftScriptHeartbeatSeconds = 5f;
    private sealed class CraftScriptRun : StepPickRun<CraftScriptState>
    {
        public CraftScriptRun() : base(CraftPickWords) { }
        public int GoalRev = -1;
        public AICandidate Pick; public CraftPick Decision; public CraftRow Row; public bool Pending;
        public float Standing, LastFrame = -1f, LastStats = -1f;
        public float StallSeenAt = -1f;      // a stalled smelt wait was first seen (the stall alert goes up within 2 s: AIPlanner.TickSmelt)
        public bool Closed;                  // the open views were closed for this step
        public StepPickMemo Pick0;   // 검수 반영 2 · 반영 확인 N9: what the rules started (its own target tile; Core value)
        public string ShortItem = "";      // 커밋 5: the step's first short material (5-4 repeat words)
        public IdleDecision IdleD; public string IdleRunKey = "", IdleLine = ""; public float IdleLineAt = -999f;   // 커밋 6: the idle work's pick
        public string IdleDepositKey = "";   // 공용생활 R3 2b: the idle work's owed deposit errand in flight
        public string IdleSortKey = "";      // 상자분류정리 K7: the idle work's sort take errand in flight
        // 공용생활 C4 (검수 G4): the team station the walk was loaded for, and those walked to in this step (not offered again — gone
        // from the board's memory or not seen on arrival: the place goes ahead)
        public string TeamLoaded = ""; public readonly HashSet<string> TeamTried = new HashSet<string>(StringComparer.Ordinal); public int TeamTriedRev = -1;
        public float IdleRetryAt = -1f;   // 반영 확인 G2-a: the idle work looks again then (a stale pick thrown away)
        public int CookWork;              // 요리 스크립트 검수 M1: the confirmed pairs / dishes of this cook step (its life results' ConfirmedWork, as AILife records them)
        // 안 쓰는 물건 정리 X2: the idle work's tidy errand (T3); the 정리 전용 대기 ⑥'s pick, its errand and its own look-again time
        public string IdleTidyKey = "";
        public IdleDecision TidyD; public string TidyRunKey = ""; public float TidyRetryAt = -1f;
        public NoneIssueState ReflexSt; public int IdleReflexRun, ObsIssueSeq;
        public int StoreWhyRev = -1; public AIGoal StoreWhyGoal; public bool StoreWhyNoWay;
        public DirectEndKind DirectEnd;
        public string DirectEndReason = "";
        public string DirectSupplyWhy = "";
        // a look / sort_chest goal's chest, picked once for its goal revision (DirectChestPin), and how many of its walks a fight,
        // a hazard step or a meal cut in that revision
        public int ChestPinRev = -1; public int2 ChestPinTile;
        public int DirectInterruptsRev = -1, DirectInterrupts;
    }
    // the keys of the rows this build loaded (2-6, per build, CraftScriptLoad)
    private static readonly HashSet<string> _csLoaded = new HashSet<string>(StringComparer.Ordinal);
    private static readonly Dictionary<string, CraftScriptRun> _csRuns = new Dictionary<string, CraftScriptRun>(StringComparer.Ordinal);
    // 전투 사건 등록 (2026-11-14, 전투 impl-2a2 6절): the combat script's Taken / Released tell this member's ① rules Away (the
    // clocks start over after the fight; Core/AICraftScript.cs CraftCombatHold). Registered once, when AIBrain's statics are made —
    // before any brain tick.
    private static readonly CraftCombatHold _csCombat = CraftCombatHold.Listening(CraftScriptCombatAway);
    private static void CraftScriptCombatAway(string member) { if (_csRuns.TryGetValue(member ?? "", out var c) && c.St != null) c.St.Away(); }
    private static CraftScriptRun CsRun
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            if (!_csRuns.TryGetValue(id, out var r)) _csRuns[id] = r = new CraftScriptRun();
            return r;
        }
    }

    internal static bool CraftScriptReleaseDefer(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (!_csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) || run.St == null || run.GoalRev != AIGoals.GoalRevision) return false;
        return run.St.ReleaseFailRest(key);
    }

    internal static int CraftScriptPlaceFails()
        => _csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) && run.St != null && run.GoalRev == AIGoals.GoalRevision ? run.St.PlaceFails : 0;

    internal static HashSet<string> CraftScriptTeamTried()
        => _csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) && run.TeamTriedRev == AIGoals.GoalRevision ? run.TeamTried : null;
    // 기지 선택 base 범위 (재검수 사소 D): the picked-base store's blocked words, worked out once per goal (revision · the goal itself — another
    // member's goal is another reference, so it is worked out again for it)
    private static int _storeWhyRev = -1; private static AIGoal _storeWhyGoal; private static string _storeWhyNote = "";
    internal static bool CraftScriptGoal => Goal.IsReal && CraftStepRules.It.Owns(Goal.kind);
    internal static bool CraftScriptInCharge => CraftScriptGoal && !DestApproachOn && !AICombatChoices.On && !S._inCombat && !AITestControl.Held;
    // 안 쓰는 물건 정리 X2 (design 2-9 ⑥): the 정리 전용 대기 — active chest sorting, no goal, no idle work, the wait open, the host's stop not open, and
    // the rest of IdleInCharge's stops (no fight, no open list, no test hold). False with chest sorting inactive: every gate below that
    // reads 'IdleInCharge || TidyWaitInCharge' is as before
    internal static bool TidyWaitInCharge => AITestSwitches.ChestSortActive && !Goal.IsReal && !AIPlanner.Idle.Active && AIPlanner.TidyWaitOpen && !AIPlanner.HostHoldOpen && !AICombatChoices.On && !S._inCombat && !AITestControl.Held;
    internal const string TidyWaitWakeReason = "정리 전용 대기 시작";
    internal static void TidyWaitWake() { _needCall = true; _needReason = TidyWaitWakeReason; }
    // its own wait after a stale pick (the idle work's IdleRetryAt untouched)
    internal static bool TidyWaitRetryHold(float now) => TidyWaitInCharge && _csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && now < r.TidyRetryAt;
    // 실행층 정비 ① 커밋 6 (design 4장): the idle work while the answer to a stopped plan's report is awaited — no goal, the
    // planner's IdleWorkState; the same conditions as the ① rules (no fight, no open list, no test hold)
    internal static bool IdleInCharge => !Goal.IsReal && AIPlanner.Idle.Active && !AICombatChoices.On && !S._inCombat && !AITestControl.Held;
    // 실기 6 K9 (seg-k-k9a 486~499: 19 s, no build): the idle work's start asks its first build at once (AIPlanner.IdleStart;
    // nothing runs then, so no heartbeat, and the stop left no other reason to call). Its later builds: the heartbeat of what it
    // started, a skill end, the retry after standing (IdleApply).
    internal const string IdleWakeReason = "대기 작업 시작";
    internal static void IdleWake() { _needCall = true; _needReason = IdleWakeReason; }
    // 반영 확인 G2-a: after a stale idle pick the next idle build waits LeaveSeconds — only while the idle work is in charge (a fight,
    // an open list or a goal ends that at once, so their calls are never held by it)
    internal static bool IdleRetryHold(float now) => IdleInCharge && _csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && now < r.IdleRetryAt;
    // the give skill's limits (design 2-5 3): the current give step while the ① rules run it
    internal static bool CraftScriptGive(AIGoal g) => (g != null && ReferenceEquals(g, Goal) && g.kind == GoalKind.Give && CraftScriptInCharge);   // 검수 반영 18: only while the rules run it

    private static CraftScriptState CsState(CraftScriptRun run, float now)
    {
        int rev = AIGoals.GoalRevision;
        if (run.St != null && run.GoalRev == rev) { run.St.Way = AIWayLayer.Memory.Of(); return run.St; }
        if (run.St != null) CraftScriptStats(run, now, "end");
        uint seed = run.St != null ? run.St.Seed * 1664525u + 1013904223u : (uint)Environment.TickCount ^ (uint)(AIAgent.Cur.Id ?? "").GetHashCode();
        run.St = new CraftScriptState(seed) { Way = AIWayLayer.Memory.Of() }; run.GoalRev = rev; run.Standing = 0f; run.LastStats = now; run.Pending = false; run.Pick = null; run.StallSeenAt = -1f; run.CookWork = 0;
        run.DirectEnd = DirectEndKind.None; run.DirectEndReason = ""; run.DirectSupplyWhy = "";
        AIPlayerSpikeMod.Log($"SCRIPT ① rules in charge of goal '{Goal.Text}' (rev {rev}); seed={run.St.Seed} area=craft");
        return run.St;
    }

    internal static bool IsDirectGoal(GoalKind k) => k == GoalKind.Sleep || k == GoalKind.Use || k == GoalKind.Look || k == GoalKind.SortChest;

    // the skill of a direct goal's run: bound to that goal revision and of the goal's own kind (an errand by its mode and the
    // kind of the goal its move is bound to — a goal set again is another object, so the goal itself is not compared)
    private static bool DirectSkillMatches(AISkill s, GoalKind kind, int goalRev)
        => s != null && goalRev >= 0 && s.ObservationGoalRevision == goalRev
            && (kind == GoalKind.Sleep ? s is SleepSkill
                : kind == GoalKind.Use ? s is InventorySkill u && u.DirectUse
                : kind == GoalKind.Look ? s is InventorySkill l && l.ErrandMode == "errand_look" && l.MoveGoalKind == GoalKind.Look
                : kind == GoalKind.SortChest && s is InventorySkill e && e.ErrandMode == "errand_sort" && e.MoveGoalKind == GoalKind.SortChest);

    // The chest a look / sort_chest goal goes to: picked at the first ask of a goal revision (AIInventory.PickChestPoint) and kept
    // for it — the approach probe and the errand row of one build, and of every later build, name the same chest. An area goal's
    // picked chest is said in the goal's note. false with why: no chest is picked (nothing is kept).
    internal static bool DirectChestPin(World server, Entity player, int goalRev, out int2 tile, out string why)
    {
        var run = CsRun;
        tile = default; why = "";
        if (run.ChestPinRev == goalRev) { tile = run.ChestPinTile; return true; }
        var pick = AIInventory.PickChestPoint(server, player, Goal.kind, Goal.where);
        if (!pick.Found) { why = pick.Why ?? ""; return false; }
        tile = new int2(pick.X, pick.Y);
        SetDirectChestPin(run, goalRev, tile, Goal);
        AIPlayerSpikeMod.Log($"SCRIPT direct chest picked: goal='{Goal.Text}' chest=({tile.x},{tile.y}) rev={goalRev} area=craft");
        return true;
    }

    internal static bool TryDirectChestPinTile(out int2 tile)
    {
        tile = default;
        if (Goal == null || !Goal.IsReal || !AIChestPointRules.IsVerb(Goal.kind)) return false;
        if (!_csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run)) return false;
        if (run.ChestPinRev != AIGoals.GoalRevision) return false;
        tile = run.ChestPinTile;
        return true;
    }

    private static void SetDirectChestPin(CraftScriptRun run, int goalRev, int2 tile, AIGoal g)
    {
        run.ChestPinRev = goalRev; run.ChestPinTile = tile;
        if (g != null && g.where != $"chest:{tile.x},{tile.y}") g.note = AIChestPointRules.PickedNote(tile.x, tile.y);
    }

    // The same look / sort_chest goal set again: its picked chest and its count of cut walks go on under the new revision.
    internal static void CarryDirectChestRun(int prevGoalRev, int newGoalRev, AIGoal newGoal)
    {
        if (newGoal == null || !AIChestPointRules.IsVerb(newGoal.kind) || !_csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run)) return;
        if (run.ChestPinRev == prevGoalRev) SetDirectChestPin(run, newGoalRev, run.ChestPinTile, newGoal);
        if (run.DirectInterruptsRev == prevGoalRev) run.DirectInterruptsRev = newGoalRev;
    }

    // A look / sort_chest goal walking toward its chest by the destination approach: the approach is let go and its own walk
    // stopped (not during a fight). Another running skill — a meal, a reflex — is left running. true when the approach was let go.
    internal static bool ReleaseDirectChestApproach(World server, Entity player, float now)
    {
        if (!AIChestPointRules.IsVerb(Goal.kind) || !DestApproachOn || InCombatNow || AICombatChoices.On) return false;
        var cur = AIBody.Current;
        bool ownWalk = cur != null && cur.Status == SkillStatus.Running && DestApproachOwnsSkill(cur);   // read before the approach is cleared
        DestApproachClear();
        if (ownWalk) AIBody.Stop(server, player, now, "상위 중단(상자로 다가가는 중)", hard: false);
        AIPlayerSpikeMod.Log($"DEST-APPROACH off: reason=upper-stop goal='{Goal.Text}' rev={AIGoals.GoalRevision}");
        return true;
    }

    internal static bool IsDirectSkillRunningFor(GoalKind kind, int goalRev)
        => AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running && DirectSkillMatches(AIBody.Current, kind, goalRev);

    private static bool DirectGoalStarted(CraftScriptRun run, GoalKind kind, int goalRev)
        => IsDirectSkillRunningFor(kind, goalRev) || (run != null && run.GoalRev == goalRev && run.DirectEnd != DirectEndKind.None);

    internal static bool CraftScriptDirectBusy()
        => IsDirectGoal(Goal.kind) && (_csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var r)
            ? DirectGoalStarted(r, Goal.kind, AIGoals.GoalRevision)
            : IsDirectSkillRunningFor(Goal.kind, AIGoals.GoalRevision));

    internal static void CraftScriptOnGoalCleared()
    {
        if (_csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run))
        {
            run.DirectEnd = DirectEndKind.None;
            run.DirectEndReason = "";
            run.DirectSupplyWhy = "";
        }
    }

    internal static void CaptureDirectBeforeReplace(GoalKind prevKind, int prevGoalRev, bool sameAim,
        out bool prevDirectRunning, out DirectEndKind handoffEnd, out string handoffEndReason)
    {
        handoffEnd = DirectEndKind.None; handoffEndReason = "";
        prevDirectRunning = IsDirectSkillRunningFor(prevKind, prevGoalRev);
        if (sameAim && !prevDirectRunning && _csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var r)
            && r.GoalRev == prevGoalRev && r.DirectEnd != DirectEndKind.None)
        {
            handoffEnd = r.DirectEnd;
            handoffEndReason = r.DirectEndReason ?? "";
        }
    }

    internal static void CancelNonCombatEatForDirectGoal(World server, Entity player, float now)
    {
        if (InCombatNow || AICombatChoices.On) return;
        if (AIBody.Current is EatSkill eat && eat.Status == SkillStatus.Running && !eat.CombatOwned)
            AIBody.Stop(server, player, now, "직접 목표 수락으로 비전투 식사 중단", hard: false);
    }

    internal static void ApplyDirectHandoff(int prevGoalRev, int newGoalRev, AIGoal newGoal,
        bool handoffRunning, DirectEndKind handoffEnd, string handoffEndReason, float now)
    {
        var run = CsRun;
        CarryDirectChestRun(prevGoalRev, newGoalRev, newGoal);   // before the state is made anew for the new revision
        CsState(run, now);
        if (handoffRunning)
        {
            if (IsDirectSkillRunningFor(newGoal.kind, prevGoalRev))
            {
                AIBody.Current.RebindObservationGoal(prevGoalRev, newGoalRev, newGoal.Ref);
                // a running chest errand goes on under the new goal: its move and the goal a later failure is recorded under
                if (AIChestPointRules.IsVerb(newGoal.kind) && AIBody.Current is InventorySkill errand) errand.RebindErrandGoal(newGoal);
            }
        }
        else if (handoffEnd != DirectEndKind.None)
        {
            run.DirectEnd = handoffEnd;
            run.DirectEndReason = handoffEndReason ?? "";
        }
    }

    internal static void CancelReplacedDirectRun(World server, Entity player, GoalKind prevKind, int prevGoalRev, float now)
    {
        ClearDirectEndForReplaced(prevGoalRev);
        if (IsDirectSkillRunningFor(prevKind, prevGoalRev))
            AIBody.Stop(server, player, now, "다른 목표로 바뀜", hard: false);
    }

    internal static void ClearDirectEndForReplaced(int prevGoalRev)
    {
        if (_csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var r) && r.GoalRev == prevGoalRev)
        {
            r.DirectEnd = DirectEndKind.None;
            r.DirectEndReason = "";
            r.DirectSupplyWhy = "";
        }
    }

    internal static bool CraftScriptCheckDirectDone(World server, Entity player, float now)
    {
        if (!IsDirectGoal(Goal.kind)) return false;
        if (S._wasDown || InCombatNow || AICombatChoices.On) return false;
        if (AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running) return false;
        if (AIPlanner.HasSentPendingStopFor(Goal)) return false;
        if (!_csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) || run.GoalRev != AIGoals.GoalRevision || run.DirectEnd == DirectEndKind.None)
            return false;
        if (run.DirectEnd == DirectEndKind.Blocked && AIPlanner.ReplanPending) return false;
        SettleDirectEnd(server, player, now, run, run.DirectEnd, run.DirectEndReason, 0);
        return true;
    }

    internal static void CraftScriptSettleDirectStop(World server, Entity player, float now, int report)
    {
        _csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run);
        if (run != null && run.GoalRev == AIGoals.GoalRevision && run.DirectEnd != DirectEndKind.None)
        {
            SettleDirectEnd(server, player, now, run, run.DirectEnd, run.DirectEndReason, report);
            return;
        }
        SettleDirectEnd(server, player, now, run, DirectEndKind.Blocked, "확인 전 상위 중단", report);
    }

    private static void CraftScriptStats(CraftScriptRun run, float now, string why)
    {
        if (run.St == null || run.St.Decisions == 0) return;
        run.LastStats = now;
        AIPlayerSpikeMod.Log($"SCRIPT-STATS ({why}) goal rev {run.GoalRev}: {run.St.StatsText(run.Standing, 0)}; excluded now {run.St.ExcludedCount(now)} area=craft");
    }

    // Every frame: the time outside the rules is not theirs, the heartbeat of a running pick, the seconds standing and the
    // per-minute counts.
    private static void CraftScriptFrame(World server, Entity player, float now, bool running)
    {
        var run = CsRun;
        float dt = run.LastFrame < 0f ? 0f : math.min(0.5f, now - run.LastFrame);
        run.LastFrame = now;
        // 커밋 6: a goal or a plan came (a set answer, /ai goal) — the idle work ends
        if (AIPlanner.Idle.Active && (Goal.IsReal || AIPlanner.PlanActive)) { AIPlanner.Idle.Stop("목표가 생김"); AIPlayerSpikeMod.Log("IDLE: ended — a goal or a plan runs"); }
        bool idle = IdleInCharge;
        bool tidyWait = TidyWaitInCharge;
        if (!CraftScriptInCharge && !idle && !tidyWait) { if (run.St != null) run.St.Away(); return; }
        if (running && !_needCall && S.Preparation == null
            && (now - _lastCallStart >= CraftScriptHeartbeatSeconds
                || (Goal.kind == GoalKind.Give && run.St != null && run.St.CommitTier == CraftRole.GiveApproach && run.St.GiveTrackBudgetOver(now))))
        { _needCall = true; _needReason = tidyWait ? "정리 전용 대기 점검" : idle ? "대기 작업 점검" : "① 실행기 점검"; }
        if (idle || tidyWait || run.St == null) return;
        if (!running) run.Standing += dt;
        if (run.GoalRev == AIGoals.GoalRevision && now - run.LastStats >= 60f) CraftScriptStats(run, now, "60s");
    }

    // From OnSkillEnded: the rules learn how what they started ended.
    private static void CraftScriptEnded(AISkill s, float now)
    {
        bool reflexYield = S._reflexStart && s.Status == SkillStatus.Cancelled;
        if (_csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var rrun) && rrun.IdleReflexRun > 0 && s.Run == rrun.IdleReflexRun)
        {
            rrun.IdleReflexRun = 0;
            int endStatus = s.Status == SkillStatus.Done ? 0 : s.Status == SkillStatus.Failed ? 1 : 2;
            try { if (rrun.ReflexSt != null) rrun.ReflexSt.NoteEnd(s.Key, endStatus, s.End == SkillEnd.Down, now, NoneScriptParams.Default); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("idle reflex: end note failed", e); }
            NoneReflexFlow.HandleIdleReflexEnded(S._reflexStart, IdleInCharge || TidyWaitInCharge, () =>
            {
                _needCall = true;
                _needReason = "대기 작업: 자동반사 끝 — 대기 작업 복귀";
            });
            return;
        }
        // 공용생활 R3 2b: the idle work's owed deposit ended — the 공용 ledger takes a confirmed store out itself; a failed one rests a while
        if (_csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var drun) && drun.IdleDepositKey != "" && s.Key == drun.IdleDepositKey)
        {
            drun.IdleDepositKey = ""; drun.IdleRunKey = "";
            if (NoneReflexFlow.TryYieldIdleDeposit(reflexYield, AIPlanner.Idle, () => { AIShare.DeferIdleYield(); AIPlayerSpikeMod.Log($"IDLE deposit {s.Key} yielded for reflex"); })) return;
            bool ok = s.Status == SkillStatus.Done;
            AIPlanner.Idle.DepositEnded(ok, now, IdleWorkParams.Default);
            AIShare.DeferIdleEnded(ok);   // 상자분류정리 D-S1 (review-ds1 C4): a carried item's idle deposit failed (off: nothing)
            AIPlayerSpikeMod.Log($"IDLE deposit {s.Key} {(ok ? "ok" : "failed: " + AIFailureText.CleanReason(s.Reason))}");
            if (!ok) AIPlanner.AddEventRecord(EventRecord.StorageDepositWaitFailed(AIFailureText.CleanReason(s.Reason)), force: true);
            return;
        }
        // 안 쓰는 물건 정리 X2: the idle work's tidy (T3) or the 정리 전용 대기's (⑥) store ended — done: the event where it went; not done:
        // that item is left out of this wait (an event). Then the next look (while chest sorting is active: the keys are set only then)
        if (_csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var trun) && (trun.IdleTidyKey != "" && s.Key == trun.IdleTidyKey || trun.TidyRunKey != "" && s.Key == trun.TidyRunKey))
        {
            bool wait = trun.TidyRunKey != "" && s.Key == trun.TidyRunKey;
            if (wait) { trun.TidyRunKey = ""; AIPlanner.Cur.TidyWait.Running = false; } else { trun.IdleTidyKey = ""; trun.IdleRunKey = ""; }
            NoneReflexFlow.HandleIdleTidyEnd(reflexYield,
                () =>
                {
                    AIShare.TidyErrandYield(wait);
                    AIPlayerSpikeMod.Log($"{(wait ? "TIDYWAIT" : "IDLE")} tidy {s.Key} yielded for reflex");
                },
                () =>
                {
                    AIShare.TidyErrandEnded(wait, s.Status == SkillStatus.Done, TidyFailKind.SkillFailed, AIFailureText.CleanReason(s.Reason), (s as InventorySkill)?.ErrandFail ?? ErrandFailKind.Other);
                    _needCall = true; _needReason = wait ? "정리 전용 대기: 넣기 끝" : "대기 작업: 가방 정리 끝";
                });
            return;
        }
        // 상자분류정리 K7: the idle work's sort take ended — what it took is in the 공용 ledger already (a sort carry, at its confirmed take); the
        // next look deposits it (no event: the sort's progress is not reported, 6장)
        if (_csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var srun) && srun.IdleSortKey != "" && s.Key == srun.IdleSortKey)
        {
            srun.IdleSortKey = ""; srun.IdleRunKey = "";
            NoneReflexFlow.HandleIdleSortEnd(reflexYield, null,
                () =>
                {
                    AIShare.SortYield();
                    AIPlayerSpikeMod.Log($"IDLE sort {s.Key} yielded for reflex");
                },
                () => AIShare.SortEnded(s.Status == SkillStatus.Done, s.Reason, now));
            return;
        }
        if (_csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var orun) && orun.IdleRunKey != "" && s.Key == orun.IdleRunKey)   // the idle work's ore ended
        {
            if (s.Status == SkillStatus.Failed) { AIPlanner.Idle.Leave(orun.IdleRunKey, now, IdleWorkParams.Default); AIPlayerSpikeMod.Log($"IDLE {s.Key} failed: left out {IdleWorkParams.Default.LeaveSeconds:F0}s ({Trim(s.Reason, 60)})"); }   // 검수 G2
            orun.IdleRunKey = "";
        }
        if (!CraftScriptGoal) return;
        if (IsDirectGoal(Goal.kind) && DirectSkillMatches(s, Goal.kind, AIGoals.GoalRevision))
        {
            var dr = CsRun;
            CsState(dr, now);
            if (dr.DirectEnd == DirectEndKind.None && AIChestPointRules.IsVerb(Goal.kind)) DirectChestEnded(dr, (InventorySkill)s);
            else if (dr.DirectEnd == DirectEndKind.None)
            {
                dr.DirectEnd = Goal.kind == GoalKind.Sleep
                    ? DirectStepRules.ClassifySleep(((SleepSkill)s).SawSleep, s.Status == SkillStatus.Failed)
                    : DirectStepRules.ClassifyUse(s.Status == SkillStatus.Done, s.Status == SkillStatus.Cancelled,
                        ((InventorySkill)s).ConfirmedWork, ((InventorySkill)s).UseInputSent);
                dr.DirectEndReason = s.Reason ?? "";
            }
        }
        if (string.IsNullOrEmpty(s.Key)) return;
        if (!_csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || run.St == null || run.GoalRev != AIGoals.GoalRevision) return;
        try { run.St.NoteEnd(s.Key, s.Status == SkillStatus.Done ? 0 : s.Status == SkillStatus.Failed ? 1 : 2, s.Reason, s is PlaceSkill ps && ps.TileFault, now, CraftScriptParams.For(AIAgent.Cur.Id), s.FailHead, s.Walk?.Owns(s.Reason) == true, s is InventorySkill invSkill && invSkill.PreSendSightLost); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: end note failed", e); }
        if (Goal.kind == GoalKind.Cook && s.ObservationGoalRevision == run.GoalRev
            && s is ILifeResult lr && !(s is CookSkill cs && cs.IsClearout)) run.CookWork += Math.Max(0, lr.ConfirmedWork);
    }

    // A look / sort_chest errand ended. Its end kind is set once (DirectStepRules.ClassifyLook / ClassifySort) — or none: a walk
    // that found unseen ground is left to the destination approach, a walk cut by a fight, a hazard step or a meal is supplied
    // again at the next build (counted; MaxInterrupts of them end the goal blocked).
    private static void DirectChestEnded(CraftScriptRun run, InventorySkill s)
    {
        int rev = AIGoals.GoalRevision;
        bool sort = Goal.kind == GoalKind.SortChest;
        bool done = s.Status == SkillStatus.Done, failed = s.Status == SkillStatus.Failed, cancelled = s.Status == SkillStatus.Cancelled;
        bool unseenWalk = failed && s.ErrandFail == ErrandFailKind.WalkBlocked && s.ErrandUnseen;
        bool approachTakes = unseenWalk && !Goal.byCode && run.ChestPinRev == rev && !IsDestApproachExhausted($"chest:{run.ChestPinTile.x},{run.ChestPinTile.y}");
        bool upperStop = cancelled && AIPlanner.HasSentPendingStopFor(Goal);
        if (run.DirectInterruptsRev != rev) { run.DirectInterruptsRev = rev; run.DirectInterrupts = 0; }
        bool cut = cancelled && !upperStop && !(sort && s.SortRequested);
        if (cut) run.DirectInterrupts++;
        var kind = sort
            ? DirectStepRules.ClassifySort(done, failed, cancelled, unseenWalk, approachTakes, upperStop, run.DirectInterrupts, s.SortRequested, s.SortTimedOut)
            : DirectStepRules.ClassifyLook(done, failed, cancelled, unseenWalk, approachTakes, upperStop, run.DirectInterrupts);
        if (kind == DirectEndKind.None)
        {
            AIPlayerSpikeMod.Log(cut
                ? $"SCRIPT direct chest run cut ({run.DirectInterrupts}/{AIChestPointRules.MaxInterrupts}): '{Trim(s.Reason, 80)}' — supplied again area=craft"
                : $"SCRIPT direct chest walk found unseen ground: '{Trim(s.Reason, 80)}' — left to the destination approach area=craft");
            return;
        }
        run.DirectEnd = kind;
        run.DirectEndReason = cut ? $"{AIChestPointRules.InterruptedWhy} — {s.Reason}" : s.Reason ?? "";
        if (kind == DirectEndKind.Succeeded && !sort && run.ChestPinRev == rev)
            AIBase.NoteLooked(run.ChestPinTile, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    // Supplies the single direct row for a direct goal before it starts; propagates loader exceptions to preparation failure.
    private static void CraftScriptLoadDirect(World server, Entity player, float now, List<AICandidate> add)
    {
        var run = CsRun;
        CsState(run, now);
        run.DirectSupplyWhy = "";
        if (!IsDirectGoal(Goal.kind)) return;
        if (DirectGoalStarted(run, Goal.kind, AIGoals.GoalRevision) || AIPlanner.HasPendingStopFor(Goal)) return;
        string why;
        if (AIChestPointRules.IsVerb(Goal.kind))
        {
            // an errand of this goal that failed on its walk and that the approach did not take: no second errand — its words block the step
            AICandidate errand = null;
            if (AIBase.ErrandFailedFor(Goal)) why = AIBase.ErrandFailWords;
            else if (DirectChestPin(server, player, AIGoals.GoalRevision, out int2 pin, out why))
                errand = AIInventory.ScriptChestPointRow(server, player, Goal, pin, out why);
            if (errand != null) add.Add(errand);
            else run.DirectSupplyWhy = why ?? "";
            return;
        }
        AICandidate row = Goal.kind == GoalKind.Sleep
            ? AIBed.ScriptSleepRow(server, player, out why)
            : AIInventory.ScriptUseRow(server, player, out why);
        if (row != null) add.Add(row);
        else run.DirectSupplyWhy = why ?? "";
    }

    // The rows the rules need that the ordinary build does not offer (design 2-6), after the bag surface.
    private static void CraftScriptLoad(World server, Entity player, AIObservation o, List<AICandidate> cands)
    {
        string cur = AIBody.Current?.Key ?? "";
        _csLoaded.Clear();
        var add = new List<AICandidate>();
        if (IsDirectGoal(Goal.kind))
            CraftScriptLoadDirect(server, player, Time.realtimeSinceStartup, add);
        else try
        {
            switch (Goal.kind)
            {
                case GoalKind.Give:
                {
                    add.AddRange(AIInventory.ScriptDropRows(server, player, o, cur));
                    if (!AIInventory.RecipientVisible(server, player, Goal.where)
                        && AIInventory.CheckGiveRecipient(server, player, Goal.where, out Entity te, out float3 tp, out string tn, out bool live, out _) == null)
                    {
                        string fk = "follow:" + te.Index;
                        cands.RemoveAll(x => x.kind == "follow" && x.key == fk);
                        add.Add(new AICandidate
                        {
                            kind = "follow",
                            key = fk,
                            entity = te,
                            tile = AIBody.TileOf(tp),
                            targetLabel = string.IsNullOrEmpty(tn) ? Goal.where : tn,
                            progress = true,
                            offScreen = true,
                            lastKnown = live ? (float3?)null : tp,
                        });
                    }
                    break;
                }
                case GoalKind.Drop: add.AddRange(AIInventory.ScriptDropRows(server, player, o, cur)); break;
                case GoalKind.Equip: case GoalKind.Hold: case GoalKind.Unequip: { var d = AIInventoryMenu.ScriptDirectLeaf(server, player, o, cur); if (d != null) add.Add(d); break; }
                case GoalKind.Store: case GoalKind.Take:
                {
                    if (cands.Exists(AIInventoryMenu.IsGoalChestDirect)) break;
                    int2? pin = PeekDestApproachChestPin(AIGoals.GoalRevision, out var pinTile) ? pinTile : (int2?)null;
                    AIInventoryMenu.SetNextPreferredChest(pin);
                    try
                    {
                        var d = AIInventoryMenu.ScriptChestErrand(server, player, o, cur);   // none: a take ends blocked with its scope's facts (no chest is opened to look)
                        if (d != null) add.Add(d);
                    }
                    finally { if (pin.HasValue) AIInventoryMenu.SetNextPreferredChest(null); }
                    break;
                }
                case GoalKind.Smelt: { var near = Goal.mode == "take" ? SmeltNearWalk(server, player, o, cands) : null; if (near != null) add.Add(near); break; }   // 사용자 플레이 3 H
                case GoalKind.Craft: { var team = TeamStationWalk(server, player, o, cands); if (team != null) add.Add(team); break; }   // 공용생활 C4
                case GoalKind.Cook: add.AddRange(AICook.ScriptRows(server, player, o, cur)); break;   // 요리 스크립트 (2026-11-14): no where → each known pot it may use; a take's wait
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: loading the step's rows failed", e); }
        // 요리 스크립트 fix-1 (base14f 실기 cw-a t=3128.7 · 3149.7, L8 t=3597.7 · 4052.4 · 4491.9): the cook wait skill's key is its
        // row's key (AIActions "cookwait"), so a build begun while the 5 s wait still ran held its "continue" row under that key and
        // the loaded wait row was taken for one already there (loaded=0). The wait ended before the pick (running=-): no continue,
        // no wait row → '꺼낼 요리도 기다릴 요리도 없음' beside a pot cooking. A cook step's "continue" row is never the row itself
        // (the ordinary build keeps its own row beside "continue" too: CraftScriptPick's TargetDist reads the one that is not it).
        bool cook = Goal.kind == GoalKind.Cook;
        foreach (var c in add) if (!cands.Exists(x => x.key == c.key && !(cook && x.kind == "continue"))) { _csLoaded.Add(c.key ?? ""); cands.Add(c); }
    }

    // 사용자 플레이 3 H (2부 560.7 Grok: 'C2-곁에서기다림' 7 s at 11.3 tiles from Furnace@-1,-3 — the wait skill stands where it is — then a
    // 20-tile walk to take, and Claude beside the furnace took the bar meanwhile): the station's wait row is farther than
    // StationNearTiles → the walk to a stand tile beside its footprint (the stand tiles a remembered station gives, AICraft)
    internal const string SmeltNearLabel = "자동 가공 시설 곁";
    private static AICandidate SmeltNearWalk(World server, Entity player, AIObservation o, List<AICandidate> cands)
    {
        var w = cands.Find(c => c.kind == "smeltwait" && c.entity != Entity.Null);
        if (w == null) return null;
        float dist = math.distance(o.pos.xz, (float2)w.tile);
        if (dist <= CraftScriptParams.Default.StationNearTiles || !server.EntityManager.HasComponent<ObjectDataCD>(w.entity)) return null;
        var sid = server.EntityManager.GetComponentData<ObjectDataCD>(w.entity).objectID;
        var plan = AIApproach.FirstCached(server, player, AICraft.StandTilesFor(server, player, new AIMemory.Station { id = sid, tile = w.tile }), out int2 stand, out _);
        if (plan == null) return null;
        return AIApproach.WalkCandidate(stand, SmeltNearLabel, true);
    }

    // 공용생활 C4 (합의 4 '알고 놓기', design.md 3-4): the craft would place the station in the bag (a place row of a station item) while
    // the team board knows a station of that kind inside the shared base that I do not remember (another member saw it) — the
    // walk to stand beside it, so it is seen (then the exact craft) instead of one more placed. Only with another AI member.
    internal const string TeamStationLabel = "공용 기지 제작대";
    private static AICandidate TeamStationWalk(World server, Entity player, AIObservation o, List<AICandidate> cands)
    {
        if (!AIPlanShare.TeamOn(AIShare.Registry, AIAgent.Cur.Name)) return null;
        if (!string.IsNullOrEmpty(Goal.where)) return null;
        var place = cands.Find(c => c.kind == "place" && c.placeAt && c.itemId != ObjectID.None) ?? cands.Find(AIBasePlanPlace.IsWalk);
        if (place == null && S._craftBlockedStationKind != ObjectID.None) place = new AICandidate { itemId = S._craftBlockedStationKind };
        if (place == null) return null;
        var sb = AIShare.StandingBase(o.pos.x, o.pos.z);
        var run = CsRun;
        if (run.TeamTriedRev != AIGoals.GoalRevision) { run.TeamTried.Clear(); run.TeamTriedRev = AIGoals.GoalRevision; }
        var ofKind = AIShare.StationsOfKind(place.itemId.ToString()).FindAll(b => !b.Pot && !run.TeamTried.Contains(b.Key));
        var s = AIPlanShare.TeamStationToSee(ofKind, AIShare.MyKeys(), sb.X, sb.Y, AIShareRules.BaseChestRadius, o.pos.x, o.pos.z);
        if (s == null) return null;
        run.TeamLoaded = s.Key;
        var plan = AIApproach.FirstCached(server, player, AICraft.StandTilesFor(server, player, new AIMemory.Station { id = place.itemId, tile = new int2(s.X, s.Y) }), out int2 stand, out _);
        if (plan == null) return null;
        return AIApproach.WalkCandidate(stand, TeamStationLabel, true);
    }

    private static string CraftRoleOf(AICandidate c)
    {
        string k = c.kind ?? "", label = c.targetLabel ?? "";
        // 기지 설계 B9 (design 6.1 M1): the walk to a base design slot (AIBasePlanPlace) — the craft's station, the pot, the place goal, the store's chest
        if (AIBasePlanPlace.IsWalk(c) && (Goal.kind == GoalKind.Craft || Goal.kind == GoalKind.Cook || Goal.kind == GoalKind.Place || Goal.kind == GoalKind.Store)) return CraftRole.PlanSlotWalk;
        switch (Goal.kind)
        {
            case GoalKind.Craft:
                if (k == "craft" && c.progress) return CraftRole.Exact;
                if (k == "dig" && c.craftWalk == CraftRole.CheckWalk) return CraftRole.CheckWalk;
                if (k == "dig" && c.craftWalk == CraftRole.StationWalk) return CraftRole.StationWalk;
                if (k == "place" && c.placeAt) return CraftRole.PlaceStation;
                if (k == "dig" && label == TeamStationLabel && _csLoaded.Contains(c.key ?? "")) return CraftRole.TeamStation;   // 공용생활 C4
                return "";
            case GoalKind.Smelt:
                if (k == "smelt" && c.actionMode == "put") return CraftRole.SmeltPut;
                if (k == "smelt" && (c.actionMode == "take" || c.actionMode == "clear")) return CraftRole.SmeltTake;
                if (k == "smeltwait") return c.smelt?.Mode == SmeltOrderWait.Here ? CraftRole.SmeltHereWait : c.smelt?.Mode == SmeltOrderWait.Pickup ? CraftRole.SmeltPickWait : CraftRole.SmeltWait;   // 공용 용광로 순서 #19
                if (k == "dig" && label == SmeltNearLabel && _csLoaded.Contains(c.key ?? "")) return CraftRole.StationNear;   // 사용자 플레이 3 H
                if (k == "dig" && label == "자동 가공 시설") return CraftRole.StationWalk;
                return "";
            case GoalKind.Place:
                if ((k == "place" || k == "placetiles") && c.progress) return CraftRole.PlaceTile;
                if ((k == "dig" || k == "root") && c.progress) return CraftRole.StationWalk;   // the walk or root clear to the place (AIPlaceGoal)
                return "";
            case GoalKind.Store: case GoalKind.Take:
                if (AIInventoryMenu.IsGoalChestDirect(c) || _csLoaded.Contains(c.key ?? "") && c.inventory != null && AIInventory.Errand(c.inventory.mode)) return CraftRole.Chest;
                if (Goal.kind == GoalKind.Store && CraftScriptState.StorePrepRow(k, c.progress)) return CraftRole.ChestPrep;
                return "";
            case GoalKind.Give:
                if (k == "inventory" && c.actionMode == "give") return CraftRole.Give;
                if (k == "follow" && (_csLoaded.Contains(c.key ?? "") || c.progress)) return CraftRole.GiveApproach;
                return "";
            case GoalKind.Drop: return k == "inventory" && c.actionMode == "drop" ? CraftRole.Drop : "";
            case GoalKind.Equip: case GoalKind.Hold: case GoalKind.Unequip:
                return k == "inventory" && c.inventory != null && (c.inventory.mode == "equip" || c.inventory.mode == "hold" || c.inventory.mode == "unequip") && c.progress ? CraftRole.Direct : "";
            case GoalKind.Sleep:
                return k == "sleep" && c.progress ? CraftRole.Direct : "";
            case GoalKind.Use:
                return k == "inventory" && c.inventory != null && c.inventory.mode == "use" && c.inventory.goal != null && c.inventory.goal.kind == GoalKind.Use && c.progress ? CraftRole.Direct : "";
            case GoalKind.Look: case GoalKind.SortChest:   // the goal's own errand row (AIInventory.ScriptChestPointRow); the life list's errand rows are bound to no goal
                return k == "inventory" && c.inventory != null && c.inventory.mode == (Goal.kind == GoalKind.Look ? "errand_look" : "errand_sort")
                    && c.inventory.goal != null && c.inventory.goal.kind == Goal.kind && c.progress ? CraftRole.Direct : "";
            case GoalKind.Cook:   // 요리 스크립트 (2026-11-14): AICook's rows (ExactCandidate / Candidates / ScriptRows)
                if (k == "cook") return c.actionMode == "take" ? CraftRole.CookTake : CraftRole.CookPut;
                if (k == "cookwait") return CraftRole.CookWait;
                if (k == "dig" && label.StartsWith(AICook.PotWalkLabel, StringComparison.Ordinal)) return CraftRole.CookWalk;
                if (k == "place" && c.placeAt && c.progress && c.itemId == ObjectID.CookingPot) return CraftRole.PlaceStation;
                return "";
        }
        return "";
    }

    // 2-1 2: short for sure — the bag and the chests the button draws from (AIChestStock.Near: within 10 tiles of the step's station,
    // or of me for the hand; unknown when one of them no one read inside), counted for one craft call; the words add the sum of the
    // base the station belongs to and its chests with no way that hold the item (the station outside every base: no such words)
    private static void CraftMaterialFacts(World server, Entity player, AIObservation o, CraftFacts f)
    {
        if (Goal.kind != GoalKind.Craft || Goal.item == ObjectID.None) return;
        int2? memTile = null;
        ObjectID memId = ObjectID.None;
        string where = Goal.where ?? "";
        if (where == "") f.ChestUnknown = true;   // 검수 반영 9: no station named — whose chests it will use is not known, so the bag alone is no sure shortage
        // 사용자 플레이 3 I (t=220.9 Grok craft Torch, no where: the hand recipe takes Wood 3, the bag had 1 — the estimate said 1, so
        // the blocked words named no shortage): the real recipe where the step is made (AICraft.StepRecipe, as P1 reads it); the
        // estimate only when nothing in view can be read
        var sel = AICraft.StepRecipe(server, player, Goal.item, AILifeGoalForm.Text(where), out Entity read);
        List<(ObjectID id, int need, int have)> m;
        if (sel != null) { var inv = AIBody.InventoryCounts(server, player); m = sel.Costs.ConvertAll(x => (x.id, x.need, inv.TryGetValue(x.id, out int h) ? h : 0)); }
        else if (AICraft.IsLockedByInactiveBossStatue(server, player, Goal.item)) return;
        else m = AICraft.Materials(server, player, Goal.item, 1);
        if (m.Count == 0) return;
        bool hand = sel != null && read == Entity.Null;   // the hand: the button takes from the chests near the character (AICraft.CraftChests)
        Entity station = where != "" && where != "hand" ? read : Entity.Null;
        if (where != "" && where != "hand" && station == Entity.Null)
            foreach (var mem in AICraft.KnownMemoryAndBaseStations(o.pos)) if (AIPlaces.ObjectId("station", mem.id.ToString(), mem.tile.x, mem.tile.y) == where) { memTile = mem.tile; memId = mem.id; break; }
        if (station == Entity.Null && !hand && !memTile.HasValue && (where == "" || (where.StartsWith("station:", StringComparison.Ordinal) && !where.Contains("@"))))
        {
            string kindFilter = where.StartsWith("station:", StringComparison.Ordinal) ? where.Substring("station:".Length) : "";
            var remStations = AICraft.RememberedStationsFor(server, player, Goal.item, kindFilter);
            if (remStations.Count > 0 && remStations.TrueForAll(s => AICraft.IsMaterialShortAt(server, player, Goal.item, s.tile, AIPlaces.ObjectId("station", s.id.ToString(), s.tile.x, s.tile.y))))
            {
                memTile = remStations[0].tile;
                memId = remStations[0].id;
                f.ChestUnknown = false;
            }
        }
        bool shortAny = false;
        bool remembered = station == Entity.Null && !hand && memTile.HasValue;
        // Count chests beside the read/remembered station, or near the character for hand crafting; skip chests when where is unset.
        bool chestsCounted = station != Entity.Null || hand || memTile.HasValue;
        CraftStationFacts(server, player, o, read, hand, where, memTile, memId, f);
        var counted = new List<(string item, int need, int bag, int chests)>();
        int2 at = hand ? AIBody.TileOf(o.pos) : station != Entity.Null ? AIBody.TileOf(server.EntityManager.GetComponentData<Unity.Transforms.LocalTransform>(station).Position) : memTile ?? default;
        var kind = hand ? AIStockScope.NearKind.Hand : AIStockScope.NearKind.Craft;
        var near = chestsCounted ? AIChestStock.Near(at, hand ? "hand" : where, kind) : null;
        if (near != null && (hand || station != Entity.Null)) near = AIChestStock.NearNow(server, player, station, near);
        var basePart = chestsCounted && !hand ? AIChestStock.BaseOfTile(at.x, at.y) : null;
        if (near != null && near.Unseen.Count > 0) f.ChestUnknown = true;
        var rows = new List<CraftMaterialRow>(m.Count);
        foreach (var x in m)
        {
            string idStr = x.id.ToString();
            int bag = x.have, chest = near != null ? near.Count(x.id.ToString()) : 0;
            if (remembered) counted.Add((idStr, x.need, bag, chest));
            if (AIStockJudge.Short(x.need, bag, chest)) shortAny = true;
            rows.Add(new CraftMaterialRow(idStr, x.need, bag, chest));
        }
        int remaining = 0;
        if (shortAny)
        {
            AIGoals.StepProgress(server, player, out var gcHave, out long gcGot, out _, out _);
            remaining = AIGoalCount.NeedToAdd(Goal.countIs, Goal.count, gcHave?.Total ?? 0, gcGot);
        }
        int per = Math.Max(1, sel != null ? sel.BaseOutput : 1);
        var eval = AICraftShortage.Evaluate(rows, remaining, per, chestsCounted, near != null ? near.Label : "", id => BaseNote(basePart, near, id));
        f.MaterialShort = eval.MaterialShort; f.ShortText = eval.ShortText;
        if (f.ShortItem == "" && eval.ShortItem != "") f.ShortItem = eval.ShortItem;
        foreach (var it in eval.ShortItems) f.ShortItems.Add(it);
        // 공용생활 M4: enough by the counts, but the chests beside the button hold another plan's share — short for sure, said with
        // the share words (the blocked step's C5 looks for another source: a far chest, the furnace, the ore — P1 counts the same budget)
        if (!shortAny && sel != null)
        {
            string share = AICraft.ShareDrawShort(server, player, sel);
            if (share != null)
            {
                AICraftShortage.ApplyShareShort(f, share, sel.Costs.ConvertAll(x => x.id.ToString()), clearChestUnknown: true);
            }
            // 공용 검수 impl-2 B-2: one call would already reach into another's share in my bag (the button draws the bag first) — no
            // press until it is deposited: short for sure with those words (the plan queue puts the deposit first when it can,
            // AIPlanner.DepositFirstRecheck; else the block path as before). Marked here too (검수 7-5: ExactCandidate ends
            // at its full-request recipe read when the whole request is short, before its own deposit-first check — the hook needs this mark).
            else if (AICraft.DepositFirstCalls(sel, out string depFirst) <= 0 && depFirst != null)
            {
                AICraftShortage.ApplyShareShort(f, depFirst, sel.Costs.ConvertAll(x => x.id.ToString()), clearChestUnknown: true);
            }
        }
        // C5 상자 기억 검수 M1: the station out of view — the same share check on the remembered / board counts beside it (another plan's
        // share there is not mine to walk for; a chest no one saw inside still sends the walk to look: ChestUnknown is kept)
        if (!f.MaterialShort && remembered)
        {
            string share = AICraft.ShareDrawShortAt(memTile.Value, counted);
            if (share != null)
            {
                AICraftShortage.ApplyShareShort(f, share, counted.ConvertAll(x => x.item), clearChestUnknown: false);
            }
        }
    }

    // "; 본 기지 상자 합 0, 가는 길 없는 상자 (31,16)에 5" — the base's sum of the item and its no-way chests holding it that are not beside
    // the station already (those are in the near count: the button draws from them); "" outside every base
    private static string BaseNote(StockPart basePart, StockPart near, string item)
    {
        if (basePart == null) return "";
        var c = AIStockScope.Count(basePart, item);
        var far = new List<StockChest>(); foreach (var w in c.NoWay) if (near == null || !near.In.Exists(n => n.Key == w.Key)) far.Add(w);
        string noWay = AIStockScope.NoWayWords(far, item);
        return $"; {basePart.Label} {c.N}{(noWay != "" ? ", " + noWay : "")}";
    }
    // the station that makes the goal item as this character knew it at the block (CraftFacts.StationNote): the station the goal's where
    // names (the one whose chests were counted) — in view, remembered, or neither; with no where, the nearest one that makes the item,
    // in view or remembered, whichever is nearer
    private static void CraftStationFacts(World server, Entity player, AIObservation o, Entity read, bool hand, string where, int2? memTile, ObjectID memId, CraftFacts f, string exhaustedTargetKey = null)
    {
        f.BagStation = AICraft.HasBagStation(server, player, Goal.item);
        void AppendPrepNotes()
        {
            string extra = "";
            if (!string.IsNullOrEmpty(S._craftExactWhy)) extra = S._craftExactWhy;
            if (!string.IsNullOrEmpty(S._craftBlockedStationNote)) extra = extra == "" ? S._craftBlockedStationNote : $"{extra}; {S._craftBlockedStationNote}";
            if (extra != "") f.StationNote = string.IsNullOrEmpty(f.StationNote) ? extra : $"{f.StationNote} — {extra}";
        }
        if (hand) { f.StationKnown = f.HandMade = true; f.StationNote = "손으로 만드는 품목(제작대 필요 없음)"; AppendPrepNotes(); return; }
        var seen = read != Entity.Null ? AICraft.StationsInView(server, player).Find(x => x.entity == read) : null;
        string Seen(string head) { var t = AIBody.TileOf(seen.pos); return $"{head}: {AIPlaces.ObjectId("station", seen.id.ToString(), t.x, t.y)}(막힌 때 내 위치에서 거리 {seen.dist:F1}칸, 화면 안)"; }
        string Kept(string head, string id, int2 tile) => $"{head}: {id}(막힌 때 내 위치에서 거리 {math.distance(o.pos.xz, (float2)tile):F0}칸, 화면 밖이라 기억으로 앎)";
        string w = AILifeGoalForm.Text(where) ?? "";
        if (w != "" && w != "hand")
        {
            const string named = "목표가 정한 제작대";
            if (seen != null) { f.StationKnown = true; f.StationId = seen.id.ToString(); f.StationNote = Seen(named); AppendPrepNotes(); return; }
            if (memTile.HasValue) { f.StationKnown = true; if (memId != ObjectID.None) f.StationId = memId.ToString(); f.StationNote = Kept(named, w, memTile.Value); AppendPrepNotes(); return; }
            f.StationNote = $"막힌 때 목표가 정한 제작대 {w}를 보지도 기억하지도 않았음";
            AppendPrepNotes();
            return;
        }
        if (memTile.HasValue && !string.IsNullOrEmpty(exhaustedTargetKey))
        {
            f.StationKnown = true;
            if (memId != ObjectID.None) f.StationId = memId.ToString();
            f.StationNote = Kept("접근 막힌 제작대", exhaustedTargetKey, memTile.Value);
            AppendPrepNotes();
            return;
        }
        const string nearest = "이 품목을 만드는 가장 가까운 제작대";
        var mem = AICraft.RememberedStationFor(server, player, Goal.item);
        float memDist = mem.HasValue ? math.distance(o.pos.xz, (float2)mem.Value.tile) : float.MaxValue;
        if (seen != null && seen.dist <= memDist) { f.StationKnown = true; f.StationId = seen.id.ToString(); f.StationNote = Seen(nearest); AppendPrepNotes(); return; }
        if (mem.HasValue) { var m = mem.Value; f.StationKnown = true; f.StationId = m.id.ToString(); f.StationNote = Kept(nearest, AIPlaces.ObjectId("station", m.id.ToString(), m.tile.x, m.tile.y), m.tile); AppendPrepNotes(); return; }
        f.StationNote = $"막힌 때 {Goal.item}을(를) 만드는 제작대를 보지도 기억하지도 않았음" + (S._craftBlockedStationKind == ObjectID.None ? $" — {AICraft.ChainFact(server, player, Goal.item)}" : "");
        AppendPrepNotes();
    }

    private static void ClearCraftPick(CraftScriptRun run)
    {
        bool wasReflex = run.IdleD?.Action == "reflex" || run.TidyD?.Action == "reflex";
        ClearUnappliedCommit(wasReflex ? (StepScriptState)run.ReflexSt : run.St, run.Pick, run.Pending);
        run.Pending = false; run.Pick = null; run.Row = null; run.Decision = null; run.IdleD = null; run.TidyD = null;
    }

    private static bool CraftScriptPickSafe(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        bool idle = IdleInCharge;
        bool tidy = TidyWaitInCharge;
        if (!idle && !tidy)
        {
            try { CraftScriptPick(server, player, now, prepared, o, cands); return true; }
            catch
            {
                if (_csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) ClearCraftPick(run);
                DropHeld("craft pick failed");
                throw;
            }
        }

        var wait = CsRun;
        return NoneReflexFlow.RunIdlePickSealed(
            now,
            () =>
            {
                wait.ObsIssueSeq = prepared.IssueSeq;
                if (idle) IdlePick(server, player, now, prepared, o, cands);
                else TidyWaitPick(server, player, now, prepared, o, cands);
            },
            () => ClearCraftPick(wait),
            retryAt =>
            {
                if (idle) wait.IdleRetryAt = retryAt; else wait.TidyRetryAt = retryAt;
            },
            () =>
            {
                _needCall = true;
                _needReason = "대기 작업 예외 뒤 재관측";
            },
            e => AIPlayerSpikeMod.LogError("SCRIPT idle/tidy pick failed", e));
    }

    private static void CraftScriptPick(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        var run = CsRun; var st = CsState(run, now); var P = CraftScriptParams.For(AIAgent.Cur.Id);
        var rows = new List<CraftRow>(cands.Count);
        bool stalledWait = false;
        foreach (var c in cands)
        {
            var r = new CraftRow
            {
                Kind = c.kind ?? "", Key = c.key ?? "", ExKey = c.key ?? "", Role = CraftRoleOf(c), Loaded = _csLoaded.Contains(c.key ?? "") && c.kind != "continue", Target = c.key ?? "",
                Heal = c.kind == "eat" && (c.combatHeal || c.healOverTime), Dist = math.distance(o.pos.xz, (float2)c.tile),
            };
            if (Goal.whereExplicit && !Goal.byCode && !string.IsNullOrEmpty(Goal.where))
            {
                if (Goal.kind == GoalKind.Smelt)
                    r.NamedFacility = (r.Role == CraftRole.StationWalk ? AISmelt.ScriptWalkStation : c.smelt?.Key) == Goal.where;
                else if (Goal.kind == GoalKind.Cook || Goal.kind == GoalKind.Craft)
                    r.NamedFacility = c.life?.Where == Goal.where;
            }
            if (c.kind == "smeltwait" && !c.progress) stalledWait = true;
            if (c.kind != "eat" && c.kind != "continue" && c.kind != "wait" && c.kind != "retreat" && c.kind != "away")
                AIApproachRules.RowEnemies(c.hasTile, c.tile, o, P.DangerTiles, out r.EnemyDist, out r.OneHitEnemy);
            rows.Add(r);
        }
        // place rows: the build's order is the score order (AIPlaceSpot) — the first is the best
        int placeN = 0; foreach (var r in rows) if (r.Role == CraftRole.PlaceTile || r.Role == CraftRole.PlaceStation) r.Score = -(placeN++);
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        var f = new CraftFacts
        {
            Now = now, X = o.pos.x, Y = o.pos.z, Hp = o.health, MaxHp = o.maxHealth, Hunger = o.hunger, ReplanPending = AIPlanner.ReplanPending,
            Step = Goal.kind, Mode = Goal.mode ?? "", StepKey = $"{AIGoals.GoalRevision}:{Goal.Text}", RunningKey = cur?.Key ?? "",
        };
        StepFoodFill(server, player, o, cands, rows, f);   // 체력 먹기 · 배고픔 먹기 순서: R3's heal numbers, R4's order facts
        // 기지 설계 B9 (design 6.1 M2 · H1): the base design's hook said of this build's base item — wait (no pick, not blocked) or stop; its ticks
        try { AIBasePlanPlace.ScriptFacts(out string planWait, out string planStop); f.PlanWait = planWait; f.PlanStop = planStop; f.BaseWaitTicks = AIBasePlan.WaitTicks; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: base plan facts failed", e); }
        AIApproachRules.FillStepEnemies(o, f, P);   // EnemyDist / OneHitNear as before, EnemyDistWay (R1 while careful), EnemyDistAware (R3)
        try
        {
            if (Goal.kind == GoalKind.Craft && AIGoals.StepAcquired(server, player, out long acquired, out _)) f.Done = (int)Math.Max(0L, acquired);
            else if (AIInventory.OwnsGoal(Goal)) f.Done = AIInventory.MovedForGoal(Goal);
            else if (Goal.kind == GoalKind.Smelt) { AISmelt.StepProgress(out int put, out int got); f.Done = Goal.mode == "take" ? got : put; }   // 검수 반영 2
            else if (Goal.kind == GoalKind.Place) f.Done = AIPlaceGoal.PlacedSinceStart(Goal.item);
            else if (Goal.kind == GoalKind.Cook && Goal.count > 0) f.Done = Math.Max(0, Goal.count - AILife.Remaining(AILife.ForGoal(Goal)));   // 요리 스크립트: the confirmed pairs / dishes
        }
        catch { }
        // 검수 반영 2: the running skill's own target — the tile of the row the rules started (the build offers that skill only as
        // 'continue', whose tile is none); another skill: its row in the build, never the continue row
        if (cur != null)
        {
            if (run.Pick0.Target(cur.Key, o.pos.x, o.pos.z, out float pd)) { f.TargetDist = pd; f.Going = run.Pick0.Walk; }
            else { var at = cands.Find(c => c.key == cur.Key && c.kind != "continue"); if (at != null) { f.TargetDist = math.distance(o.pos.xz, (float2)at.tile); f.Going = at.kind == "dig"; } }
        }
        f.CraftNoWay = Goal.kind == GoalKind.Craft && S._craftExactNoWay;
        try { CraftMaterialFacts(server, player, o, f); } catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: material facts failed", e); }
        if (Goal.kind == GoalKind.Smelt)
        {
            f.SmeltOutput = cands.Exists(c => c.kind == "smelt" && (c.actionMode == "take" || c.actionMode == "clear"));
            f.SmeltBusy = cands.Exists(c => c.kind == "smeltwait");
            foreach (var c in cands) if (c.kind == "smelt" && c.actionMode == "take") f.SmeltOut += c.itemCount;
            if (stalledWait) { if (run.StallSeenAt < 0f) run.StallSeenAt = now; } else run.StallSeenAt = -1f;
            f.SmeltStalled = stalledWait; f.SmeltAlertAt = run.StallSeenAt;
            // 공용생활 R6 (검수 K4): what is there / still coming for me (AISmelt.TakeFactsForMe, the take's last split) — another's output
            // or coming is no output to take nor a wait beside it (the empty take then goes to R5)
            try { if (Goal.mode == "take" && AISmelt.TakeFactsForMe(out int takeMine, out int comeMine)) { f.SmeltOutput = f.SmeltOutput && takeMine > 0; f.SmeltBusy = f.SmeltBusy && comeMine > 0; } }
            catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: smelt facts for me failed", e); }
            f.SmeltWhy = AISmelt.ScriptWhy;
            f.SmeltNoWay = AISmelt.ScriptNoWay;
            if (!string.IsNullOrEmpty(AISmelt.ScriptStationId)) f.StationId = AISmelt.ScriptStationId;
        }
        if (Goal.kind == GoalKind.Place) { f.PlaceWhy = AIPlaceGoal.NoChoiceWhy; f.PlaceNoWay = AIPlaceGoal.NoChoiceNoWay; }
        if (Goal.kind == GoalKind.Unequip) AIInventory.UnequipBlockFact(server, player, Goal, out f.UnequipBlock, out f.UnequipBlockWhy);
        if (IsDirectGoal(Goal.kind))
        {
            f.DirectRunning = IsDirectSkillRunningFor(Goal.kind, AIGoals.GoalRevision);
            f.DirectEnded = run.GoalRev == AIGoals.GoalRevision && run.DirectEnd != DirectEndKind.None;
            f.DirectStopPending = AIPlanner.HasPendingStopFor(Goal);
            f.OtherSkillRunning = cur != null && !f.DirectRunning;
            f.DirectSupplyWhy = run.DirectSupplyWhy ?? "";
        }
        // 요리 스크립트 (2026-11-14): the step's pots — output count and the shortest time left (a take / wait's progress), the blocked words
        if (Goal.kind == GoalKind.Cook)
        {
            f.StationId = ObjectID.CookingPot.ToString();
            f.CookNamedWhere = !string.IsNullOrEmpty(Goal.where);
            f.CookNoWay = AICook.ScriptNoWay;
            try { AICook.ScriptFacts(server, player, out int cookOut, out float cookLeft, out string cookNote, out string cookLost, out bool cookToBag); f.SmeltOut = cookOut; f.SmeltLeft = cookLeft; f.CookNote = cookNote; f.CookMineGone = cookLost; f.CookGoneToBag = cookToBag; f.CookShortWhy = AICook.ScriptMaterialShortWhy(server, player); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: cook facts failed", e); }
            // 검수 M1 · L1: a step with a mode and no count (AIGoals.CountlessLifeMode) — its done is what this step confirmed
            f.Countless = !string.IsNullOrEmpty(Goal.mode) && Goal.count <= 0; f.TakeCount = Goal.count;
            if (f.Countless) f.Done = run.CookWork;
        }
        // a take with no chest to go to: its block words say the take's scope (the chests a take with that where takes from, AIChestStock.TakeIn)
        // — how many and that none holds the item, the scope's chests with no way that hold it (asked with AIChestWay.Check, which records a
        // walk that finds none), a base table chest that holds it with a way but gives no row and why, the scope's chests no one read inside.
        // Made only in a build with no row toward the goal the rules may take now (the step ends blocked in it)
        if (Goal.kind == GoalKind.Take && Goal.item != ObjectID.None)
        {
            f.TakeMoved = AIInventory.MovedForGoal(Goal); f.TakeCount = Goal.count;   // base14 L3b try1: a take that got some says so in its no-chest block
            if (st.NoUsableProgress(cands.ConvertAll(c => (c.key ?? "", c.progress)), now))
            try
            {
                string item = Goal.item.ToString();
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var visibleTiles = AIChestStock.VisibleChestTiles(server, player);
                var scope = AIChestStock.TakeIn(server, player, Goal.where, Goal.item, visibleTiles, nowUnix);
                var noWay = new List<StockChest>(); var held = new List<string>(); int reach = 0, asked = 0, found = 0;
                foreach (var c in AIStockScope.Holding(scope, item))
                {
                    var mem = AIChestStock.MemAt(c.X, c.Y);
                    if (c.Way.NoWay) { noWay.Add(c); continue; }
                    if (mem != null && asked++ < 4 && AIChestWay.Check(server, player, mem).NoWay) { noWay.Add(c); found++; continue; }   // a counted chest found with no way now
                    if (mem != null && mem.fromTable) { string why = AIInventory.TakeUnusedWhy(server, player, Goal, mem, c.Items[item]); if (why != null) held.Add($"상자 ({c.X},{c.Y})에 {item} {c.Items[item]} 있으나 {why}"); }
                }
                reach = scope == null ? 0 : scope.Summed - found;
                bool picked = AIBasePick.Parse(Goal.where, out _, out _, out _);
                Dictionary<string, ChestWay> unseenWay = null;
                if (scope != null && AIInventory.GoalChestWhere("take", out int2 named) != null)
                    foreach (var u in scope.Unseen)
                    {
                        if (u.X != named.x || u.Y != named.y) continue;
                        var mem = AIChestStock.MemAt(u.X, u.Y);
                        var way = u.Way.NoWay ? u.Way : mem != null ? AIChestWay.Check(server, player, mem) : default(ChestWay);
                        if (way.NoWay) unseenWay = new Dictionary<string, ChestWay> { [u.Key] = way };
                    }
                bool namedTake = AIInventory.GoalChestWhere("take", out int2 takeTile) != null;
                var knownTake = AIBase.KnownChests();
                var takeNm = namedTake ? knownTake.Find(m => math.all(m.tile == takeTile)) : null;
                var takeVis = takeNm != null ? AIInventory.MenuVisibleChest(server, player, takeNm) : Entity.Null;
                bool takeConfirmed = takeNm != null && (takeVis != Entity.Null || AIBaseStockTake.ConfirmedTable(takeNm.fromTable, takeNm.tableFresh, takeNm.openedUnix));
                int takeHas = takeNm == null ? 0 : takeVis != Entity.Null ? AIInventory.ChestCount(server, takeVis, Goal.item, -1) : (takeNm.items.TryGetValue(Goal.item, out int tn) ? tn : 0);
                if (takeConfirmed && takeHas <= 0)
                {
                    string whenSeen = takeVis != Entity.Null ? "지금 확인한 결과 " : $"{AIStockWords.SeenAgo(takeNm.openedUnix, nowUnix, "막힘", "")}확인했을 때 ";
                    f.ChestNote = $"지목한 상자 ({takeTile.x},{takeTile.y})는 {whenSeen}{item} 0개 — 그 상자에 {item}이(가) 들어오면 꺼낼 수 있음"
                        + TakeOthersWords(server, player, takeTile, nowUnix, "다른 상자", item);
                }
                else
                {
                    bool noWhereTake = string.IsNullOrEmpty(Goal.where) || Goal.where == "null";
                    List<(int x, int y, long seenUnix)> seen = null;
                    if (!namedTake && scope != null && !scope.In.Exists(s => !noWay.Contains(s) && s.Items.TryGetValue(item, out int sn) && sn > 0))
                    {
                        var at = AIBody.Pos(server, player); var with = scope.In.FindAll(s => !noWay.Contains(s));
                        with.Sort((s1, s2) => ((s1.X - at.x) * (s1.X - at.x) + (s1.Y - at.z) * (s1.Y - at.z)).CompareTo((s2.X - at.x) * (s2.X - at.x) + (s2.Y - at.z) * (s2.Y - at.z)));
                        seen = with.ConvertAll(s => (s.X, s.Y, AIChestStock.MemAt(s.X, s.Y)?.openedUnix ?? 0L));
                    }
                    string baseNote = AIStockWords.TakeBlockNote(scope?.Label ?? AIStockScope.KnowLabel, reach, item, held.Count > 0, picked, noWay, held, scope?.Unseen, unseenWay: unseenWay, seen: seen, nowUnix: nowUnix)
                        + (namedTake ? TakeOthersWords(server, player, takeTile, nowUnix, "다른 상자", item) : "");
                    string farHint = "";
                    if (noWhereTake)
                    {
                        bool anyInActive = noWay.Count > 0 || held.Count > 0
                            || (scope != null && scope.In.Exists(s => s.Items.TryGetValue(item, out int sn) && sn > 0));
                        var at = AIBody.Pos(server, player);
                        var far = new List<(int x, int y, int count, long openedUnix, float d2)>();
                        foreach (var m in knownTake)
                        {
                            if (m == null || m.openedUnix <= 0 || m.items == null) continue;
                            if (!m.items.TryGetValue(Goal.item, out int fn) || fn <= 0) continue;
                            if (AIInventory.IsActiveTakeChest(server, player, m, visibleTiles, nowUnix)) continue;
                            float dx = m.tile.x - at.x, dy = m.tile.y - at.z;
                            far.Add((m.tile.x, m.tile.y, fn, m.openedUnix, dx * dx + dy * dy));
                        }
                        if (far.Count > 0)
                        {
                            far.Sort((a, b) => a.d2.CompareTo(b.d2));
                            var farArgs = far.ConvertAll(x => (x.x, x.y, x.count, x.openedUnix));
                            farHint = AIStockWords.FarMemoryTakeHint(item, farArgs, nowUnix, anyInActive);
                        }
                    }
                    f.ChestNote = farHint != "" ? $"{baseNote}. {farHint}" : baseNote;
                    if (noWay.Count > 0 || unseenWay != null) f.ChestNoWay = true;
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: chest way note failed", e); }
        }
        // 기지 선택: a store picking a base — its blocked words name the base and that no other base is tried
        // 검수 사소 4: the words say why as far as the code knows (the base gone, no chest known there, no role chest for the bag, room but
        // no known way — up to 4 chests' ways asked — else no room)
        // 기지 선택 base 범위 (재검수 사소 D): worked out only when the build has no row toward the goal (the step is ending blocked) and once
        // per goal revision — no ways asked on every decision while the store runs; the role words say which (none / full / no way)
        if (Goal.kind == GoalKind.Store && AIBasePick.Parse(Goal.where, out bool sMain, out int sx, out int sy) && !cands.Exists(c => c.progress))
        {
            if (_storeWhyRev == AIGoals.GoalRevision && ReferenceEquals(_storeWhyGoal, Goal)) { f.ChestNote = _storeWhyNote; goto storeWhyDone; }
            var why = EvalPickedBaseStoreBlock(server, player, sMain);
            f.ChestNote = AIBasePick.StoreWhy(sMain, sx, sy, why);
            _storeWhyRev = AIGoals.GoalRevision; _storeWhyGoal = Goal; _storeWhyNote = f.ChestNote;
            run.StoreWhyRev = AIGoals.GoalRevision; run.StoreWhyGoal = Goal; run.StoreWhyNoWay = why == AIBasePick.StoreBlock.NoWay;
        }
        storeWhyDone:
        if (Goal.kind == GoalKind.Store && run.StoreWhyRev == AIGoals.GoalRevision && ReferenceEquals(run.StoreWhyGoal, Goal) && run.StoreWhyNoWay) f.ChestNoWay = true;
        // bu02 결함 1b (2026-11-27): a store naming one chest with no row toward the goal (the step ends blocked) says why that chest gave
        // none — not remembered, the last errand to it failing (its own words), or no known way — not a bare '넣을 상자 없음'
        // review-bu02fix 중요 1: the rows the rules may take now (a failed errand row left out stays in the build)
        if (Goal.kind == GoalKind.Store && AIChestAreas.GoalChest(Goal.where, out int2 nTile) && st.NoUsableProgress(cands.ConvertAll(c => (c.key ?? "", c.progress)), now))
        {
            try
            {
                var nm = AIBase.KnownChests().Find(m => math.all(m.tile == nTile));
                string route = "";
                if (nm != null && string.IsNullOrEmpty(AIBase.ErrandFailWhy(Goal.where))) { string r = AIInventory.ErrandRoute(server, player, nm, out int nSteps); if (nSteps < 0) route = r; }
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var storeVis = nm != null ? AIInventory.MenuVisibleChest(server, player, nm) : Entity.Null;
                bool seenFull = false;
                if (nm != null)
                {
                    if (storeVis != Entity.Null)
                    {
                        bool hasBuf = false; ContainedObjectsBuffer buf = default;
                        if (Goal.slot >= 0) hasBuf = AIInventory.Read(server, player, Goal.slot, out buf) && buf.objectID != ObjectID.None;
                        else
                        {
                            var storable = AIBase.Storable(server, player, Goal.item);
                            if (storable.Count > 0) hasBuf = AIInventory.Read(server, player, storable[0].slot, out buf) && buf.objectID != ObjectID.None;
                        }
                        if (hasBuf)
                        {
                            int avail = AIInventory.Available(server, player, buf.objectID);
                            int qty = AIInventory.Quantity(buf);
                            int left = Goal.count > 0 ? math.max(0, Goal.count - AIInventory.MovedForGoal(Goal)) : 0;
                            int need = AIInventoryRules.MoveCount(avail, qty, left, Goal.keep);
                            seenFull = need > 0 && AIInventory.ChestRoom(server, storeVis, buf) < need;
                        }
                        else seenFull = nm.free <= 0;
                    }
                    else if (AIBaseStockTake.ConfirmedTable(nm.fromTable, nm.tableFresh, nm.openedUnix))
                        seenFull = nm.free <= 0 && !(Goal.item != ObjectID.None && nm.items.TryGetValue(Goal.item, out int sn) && sn > 0);
                }
                string seenFullText = !seenFull ? "" : storeVis != Entity.Null ? "지금" : AIStockWords.SeenAgo(nm.openedUnix, nowUnix, "막힘", "").TrimEnd();
                if (seenFull && seenFullText == "") seenFullText = "방금";
                string note = CraftScriptState.NamedStoreNote(Goal.where, nm != null, AIBase.ErrandFailWhy(Goal.where), route, seenFullText);
                if (seenFull) note += OthersWords(server, player, true, nTile, nowUnix, ". ", "다른 상자");
                if (note != "") f.ChestNote = note;
                if (nm != null && !seenFull && string.IsNullOrEmpty(AIBase.ErrandFailWhy(Goal.where)) && !string.IsNullOrEmpty(route)) f.ChestNoWay = true;
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: named chest store note failed", e); }
        }
        string TriedChestNote(World server, Entity player, bool store)
        {
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int2 t = AIBase.ErrandFailTile; string item = Goal.item == ObjectID.None ? "물품" : Goal.item.ToString();
            string tried = AIStockWords.TriedChestWords(t.x, t.y, item, store, AIBase.ErrandFailWords, AIBase.ErrandFailKind);
            string kind = AIPlanner.StoreStepKind(Goal.source);
            if (store && (kind == "owed" || AIShare.OwedHostIs(Goal.item.ToString(), Goal.where)))
            {
                // the base chests this rule's store would go to, in the deposit's own order (never one outside the bases nor one seen full)
                var known = AIBase.KnownChests(); var ol = new List<(int x, int y, string seen)>();
                foreach (var (ox, oy) in AIShare.OwedStoreOrder(server, player, Goal.item))
                {
                    if (ox == t.x && oy == t.y) continue;
                    var m = known.Find(k => k.tile.x == ox && k.tile.y == oy);
                    ol.Add((ox, oy, m == null ? "" : Seen(m, true, nowUnix)));
                }
                string ow = AIStockWords.OtherChestsWords(ol, "아직 안 가 본 기지 상자");
                return $"아직 안 넣음 — {tried}{(ow == "" ? "" : ". " + ow)} — 들고 있음";
            }
            if (store && kind == AIPlanCode.Route)
            {
                var items = new List<ObjectID>(); foreach (var x in AIBase.Storable(server, player, Goal.item)) if (!items.Contains(x.id)) items.Add(x.id);
                var l = new List<(int x, int y, string seen)>();
                if (AIShare.StoreRoledChests(server, player, items, out var roled))
                    foreach (var (m, _) in roled) if (!math.all(m.tile == t) && !l.Exists(c => c.x == m.tile.x && c.y == m.tile.y)) l.Add((m.tile.x, m.tile.y, Seen(m, true, nowUnix)));
                string o = AIStockWords.OtherChestsWords(l, "아직 안 가 본 역할·넘침 상자");
                return $"아직 안 넣음 — {tried}{(o == "" ? "" : ". " + o)}";
            }
            bool namedTry = AIInventory.GoalChestWhere(store ? "store" : "take", out _) != null;
            if (!store)
                return namedTry ? $"{tried}. 지목한 상자만 시도함{TakeOthersWords(server, player, t, nowUnix, "where 없이 시키면 고를 상자", item)}" : tried + TakeOthersWords(server, player, t, nowUnix, "아직 안 가 본 상자", item);
            if (namedTry)
                return $"{tried}. 지목한 상자만 시도함{OthersWords(server, player, store, t, nowUnix, ". ", "where 없이 시키면 고를 상자")}";
            return tried + OthersWords(server, player, store, t, nowUnix, ". ", "아직 안 가 본 상자");
        }
        // a store naming no place: every chest it would go to seen with no room — a fact known before any walk, said with the chests and when
        if (Goal.kind == GoalKind.Store && AIOwedStore.NoWhere(Goal.where) && st.NoUsableProgress(cands.ConvertAll(c => (c.key ?? "", c.progress)), now))
            try
            {
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var all = OrderedChests(server, player, true);
                var storeItems = new List<ObjectID>();
                foreach (var x in AIBase.Storable(server, player, Goal.item)) if (!storeItems.Contains(x.id)) storeItems.Add(x.id);
                if (all.Count > 0 && all.TrueForAll(m => !AIInventoryMenu.ChestMayAcceptStore(server, player, m, storeItems, Goal.slot)))
                    f.ChestNote = AIStockWords.KnownFactWords($"아는 상자 {all.Count}곳 모두 빈 칸 없다고 봄", all.ConvertAll(m => (m.tile.x, m.tile.y, AIStockWords.SeenAgo(m.openedUnix, nowUnix, "막힘"))), "빈 칸이 생기거나 새 상자를 놓으면 넣을 수 있음");
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: store known-full note failed", e); }
        // a chest errand of this goal ended failed: the step tried once and ends blocked (CraftFacts.ErrandFailed) — the one place its words are
        // made: the chest and why, then the chests not gone to yet, by the kind of step (this rule's store into a base chest, a K5 route step,
        // a chest the upper model or the host named, a store / take naming no chest)
        if (Goal.kind == GoalKind.Store || Goal.kind == GoalKind.Take)
        {
            f.ErrandFailed = AIBase.ErrandFailedFor(Goal);
            if (f.ErrandFailed)
            {
                int namedX = 0, namedY = 0;
                bool namedChest = Goal.whereExplicit && !Goal.byCode && AIFacilityAct.TryChestTile(Goal.where, out namedX, out namedY);
                f.ChestNoWay = AIBase.ErrandFailKind == ErrandFailKind.WalkBlocked
                    && (!namedChest || (AIBase.ErrandFailTile.x == namedX && AIBase.ErrandFailTile.y == namedY));
                try
                {
                    string triedNote = TriedChestNote(server, player, Goal.kind == GoalKind.Store);
                    if (Goal.kind == GoalKind.Take && (string.IsNullOrEmpty(Goal.where) || Goal.where == "null") && Goal.item != ObjectID.None)
                    {
                        string farHint = BuildFarTakeHint(server, player, Goal.item, AIBase.ErrandFailKind != ErrandFailKind.MissingItem);
                        if (farHint != "") triedNote = $"{triedNote}. {farHint}";
                    }
                    f.ChestNote = triedNote;
                    AIPlayerSpikeMod.Log($"CRAFT-RULES {AIAgent.Cur?.Name}: {Goal.kind} errand failed once — step ends (chest {AIBase.ErrandFailTile.x},{AIBase.ErrandFailTile.y})");
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: tried chest note failed", e); }
            }
        }
        if (Goal.kind == GoalKind.Give || Goal.kind == GoalKind.Drop)
        {
            try
            {
                f.InBag = AIBody.InventoryCounts(server, player).TryGetValue(Goal.item, out int n) && n > 0;
                f.Delivered = AIInventory.Delivered(Goal);
                if (Goal.kind == GoalKind.Give)
                {
                    f.RecipientVisible = AIInventory.RecipientVisible(server, player, Goal.where);
                    if (!f.RecipientVisible)
                    {
                        string whyGone = AIInventory.CheckGiveRecipient(server, player, Goal.where, out _, out float3 tp, out _, out _, out float rdist);
                        if (whyGone == null)
                        {
                            f.RecipientTrackable = true;
                            f.HasRecipientPos = true;
                            f.RecipientX = tp.x;
                            f.RecipientY = tp.z;
                            f.TargetDist = rdist;
                            AIApproachRules.RowEnemies(true, new int2((int)math.round(tp.x), (int)math.round(tp.z)), o, P.DangerTiles, out _, out bool targetOneHit);
                            f.RecipientOneHitEnemy = targetOneHit;
                        }
                        else
                        {
                            f.RecipientTrackable = false;
                            f.RecipientGoneWhy = whyGone;
                        }
                    }
                    else if (cur != null && cur.Key == st.CommitRunKey && st.CommitTier == CraftRole.GiveApproach
                        && AITeammates.Target(server, player, Goal.where, out _, out float3 vtp, out _, out _, out _, out _))
                    {
                        f.HasRecipientPos = true;
                        f.RecipientX = vtp.x;
                        f.RecipientY = vtp.z;
                        AIApproachRules.RowEnemies(true, new int2((int)math.round(vtp.x), (int)math.round(vtp.z)), o, P.DangerTiles, out _, out bool targetOneHit);
                        f.RecipientOneHitEnemy = targetOneHit;
                    }
                }
                f.FloorLeft = Goal.kind == GoalKind.Give && AIInventory.FloorLeft(Goal) != null;   // 실기 6 K9b: left on the floor once in this step → not again
                if (f.FloorLeft && AIInventory.FloorCounts(Goal, out int fput, out int fafter)) { f.FloorPut = fput; f.FloorBagAfter = fafter; f.BagNow = AIInventory.Available(server, player, Goal.item); }   // 검수 G1-a: what came back
            }
            catch { }
        }

        var d = st.Decide(rows, f, P);
        run.ShortItem = f.MaterialShort ? f.ShortItem : "";
        RecordScriptDecision(now, prepared, o, cands);
        run.IdleD = null; run.TidyD = null;   // 안 쓰는 물건 정리 X2: a ⑥ pick left over is not applied to this one
        float prepMs = (float)prepared.Work.Elapsed.TotalMilliseconds;
        run.Pick = d.Index >= 0 ? cands[d.Index] : null; run.Row = d.Index >= 0 ? rows[d.Index] : null; run.Decision = d; run.Pending = true; run.Id = _reqId; run.Rev = Revision;
        int loaded = 0; foreach (var r in rows) if (r.Loaded) loaded++;
        AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule={d.Rule} pick={(run.Pick != null ? $"[{run.Pick.kind} {run.Pick.key}]" : d.Blocked ? "[blocked]" : "[none]")} tier={(d.Tier == "" ? "-" : d.Tier)} why='{d.Why}' excluded={st.ExcludedCount(now)} trigger='{Trim(prepared.Trigger, 80)}' choices={cands.Count} loaded={loaded}"
            + $" steps={st.StallSteps} done={f.Done} short={(f.MaterialShort ? f.ShortText : "-")} hp={o.health}/{o.maxHealth} running={(cur != null ? cur.Key : "-")} prep={prepMs:F1}ms area=craft");
    }

    private static AIBasePick.StoreBlock EvalPickedBaseStoreBlock(World server, Entity player, bool sMain)
    {
        var why = AIBasePick.StoreBlock.NoRoom;
        try
        {
            bool known = AIBase.PickedBaseKnown(Goal.where);
            var inBase = known ? AIBase.KnownChests().FindAll(m => AIBase.InPickedBase(Goal.where, m.tile)) : new List<AIBase.ChestMem>();
            var items = new List<ObjectID>();
            foreach (var x in AIBase.Storable(server, player, Goal.item)) if (!items.Contains(x.id)) items.Add(x.id);
            bool decides = false; int rolePicks = 0; var ask = inBase;
            Dictionary<AIBase.ChestMem, List<ObjectID>> roledItems = null;
            if (sMain && AITestSwitches.ChestSortActive && items.Count > 0 && AIShare.StoreRoledChestsMain(server, player, items, out var picks))
            {
                decides = true; rolePicks = picks.Count; ask = new List<AIBase.ChestMem>();
                roledItems = new Dictionary<AIBase.ChestMem, List<ObjectID>>();
                foreach (var (pm, pit) in picks)
                {
                    if (!roledItems.TryGetValue(pm, out var list)) { roledItems[pm] = list = new List<ObjectID>(); ask.Add(pm); }
                    if (!list.Contains(pit)) list.Add(pit);
                }
            }
            bool roomNoWay = false; int asked = 0;
            foreach (var m in ask)
            {
                IReadOnlyList<ObjectID> chestItems = roledItems != null && roledItems.TryGetValue(m, out var rl) ? rl : items;
                if (!AIInventoryMenu.ChestMayAcceptStore(server, player, m, chestItems, Goal.slot)) continue;
                if (++asked > 4) break;
                AIInventory.ErrandRoute(server, player, m, out int steps, recordFound: false);
                if (steps < 0) { roomNoWay = true; break; }
            }
            var roleWhy = decides && rolePicks == 0 ? AIShare.MainRoleMiss(server, player, items) : AIBasePick.StoreBlock.NoRole;
            why = AIBasePick.StoreBlockOf(known, inBase.Count, decides, rolePicks, roomNoWay, roleWhy);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("① rules: picked base store note failed (no room said)", e); }
        return why;
    }

    // Chest list in errand order for block notes on store/take goals.
    private static List<AIBase.ChestMem> OrderedChests(World server, Entity player, bool store)
    {
        var here = AIBody.Pos(server, player).xz;
        List<AIBase.ChestMem> l;
        if (AIBasePick.Is(Goal.where))
        {
            l = AIInventoryMenu.PickedBaseChests(server, here, Goal.where, store);
        }
        else if (store && AIInventory.GoalChestWhere("store", out _) == null)
        {
            var items = new List<ObjectID>();
            if (Goal.item != ObjectID.None) items.Add(Goal.item);
            else foreach (var x in AIBase.Storable(server, player, ObjectID.None)) if (!items.Contains(x.id)) items.Add(x.id);
            bool baseWord = AIInventory.IsBaseWhere(Goal.where);
            if (items.Count > 0 && (baseWord ? AIShare.StoreRoledChestsMain(server, player, items, out var roled) : AIShare.StoreRoledChests(server, player, items, out roled)))
            {
                l = new List<AIBase.ChestMem>();
                foreach (var (rm, _) in roled) if (!l.Contains(rm)) l.Add(rm);
            }
            else
            {
                l = AIInventoryMenu.ScriptChestOrder(server, player, here, Goal, false, default, baseWord, out _);
            }
        }
        else
        {
            l = AIInventoryMenu.ScriptChestOrder(server, player, here, Goal, false, default, AIInventory.IsBaseWhere(Goal.where), out _);
        }
        if (!store) l = l.FindAll(m => m.openedUnix == 0 || m.items.TryGetValue(Goal.item, out int n) && n > 0);
        return l;
    }

    private static string OthersWords(World server, Entity player, bool store, int2 skip, long nowUnix, string lead, string head)
    {
        var l = new List<(int x, int y, string seen)>();
        foreach (var m in OrderedChests(server, player, store))
            if (!math.all(m.tile == skip)) l.Add((m.tile.x, m.tile.y, Seen(m, store, nowUnix)));
        string w = AIStockWords.OtherChestsWords(l, head);
        return w == "" ? "" : lead + w;
    }

    private static string BuildFarTakeHint(World server, Entity player, ObjectID itemId, bool assumeActiveHolds)
    {
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var visibleTiles = AIInventory.VisibleChestTiles(server, player);
        var at = AIBody.Pos(server, player);
        bool anyInActive = assumeActiveHolds;
        var far = new List<(int x, int y, int count, long openedUnix, float d2)>();
        foreach (var m in AIBase.KnownChests())
        {
            if (m == null || m.openedUnix <= 0 || m.items == null) continue;
            if (!m.items.TryGetValue(itemId, out int fn) || fn <= 0) continue;
            if (AIInventory.IsActiveTakeChest(server, player, m, visibleTiles, nowUnix)) { anyInActive = true; continue; }
            float dx = m.tile.x - at.x, dy = m.tile.y - at.z;
            far.Add((m.tile.x, m.tile.y, fn, m.openedUnix, dx * dx + dy * dy));
        }
        if (far.Count == 0) return "";
        far.Sort((a, b) => a.d2.CompareTo(b.d2));
        return AIStockWords.FarMemoryTakeHint(itemId.ToString(), far.ConvertAll(x => (x.x, x.y, x.count, x.openedUnix)), nowUnix, anyInActive);
    }

    private static string TakeOthersWords(World server, Entity player, int2 skip, long nowUnix, string head, string itemName)
    {
        var holding = new List<(int x, int y, string seen)>(); var unknown = new List<(int x, int y)>();
        var visibleTiles = AIInventory.VisibleChestTiles(server, player);
        foreach (var m in OrderedChests(server, player, false))
        {
            if (math.all(m.tile == skip)) continue;
            if (!AIInventory.IsActiveTakeChest(server, player, m, visibleTiles, nowUnix)) continue;
            if (m.openedUnix == 0) unknown.Add((m.tile.x, m.tile.y));
            else if (m.openedUnix > 0 && m.items.TryGetValue(Goal.item, out int n) && n > 0) holding.Add((m.tile.x, m.tile.y, Seen(m, false, nowUnix)));
        }
        return ". " + AIStockWords.TakeOthersWords(holding, unknown, head, itemName);
    }

    private static string Seen(AIBase.ChestMem m, bool store, long nowUnix)
        => AIStockWords.SeenWords(m.openedUnix != 0, m.openedUnix, store, m.free, Goal.item.ToString(), m.items.TryGetValue(Goal.item, out int n) ? n : 0, nowUnix, "막힘");

    private static void CraftScriptApply(World server, Entity player, float now)
    {
        if (!_csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || !run.Pending) return;
        run.Pending = false;
        var c = run.Pick; var d = run.Decision; var row = run.Row; run.Pick = null;
        if (run.IdleD != null) { IdleApply(server, player, now, run, c); return; }   // 커밋 6
        if (run.TidyD != null) { TidyWaitApply(server, player, now, run, c); return; }   // 안 쓰는 물건 정리 X2 ⑥
        if (run.Rev != Revision || !CraftScriptGoal) { ClearUnappliedCommit(run.St, c); AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (the goal changed before it was applied) area=craft"); _needCall = true; _needReason = "① 실행기 선택 버림(목표가 바뀜)"; return; }
        if ((!CraftScriptInCharge && !(d != null && d.Blocked)) || StepScriptBlockedByCombat)
        {
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (no longer in charge before apply) area=craft");
            if (!StepScriptBlockedByCombat && !S._inCombat) { _needCall = true; _needReason = "① 실행기 선택 버림(상태가 바뀜)"; }
            return;
        }
        if (d.Completed)
        {
            // 요리 스크립트 검수 M1: a cook step with no count found its end (nothing more to do, some of it done) — completed as a smelt
            // take with no count is (AISmelt.GoalDone → AIGoals.CheckDone): the same end, trigger goal_done, the plan goes on.
            // AIGoals.CheckDone never completes it (CountlessLifeMode: unmeasured), so it is ended here, only while the rules run it.
            var doneEnd = AIGoals.EndIn(StepPath.Finished, d.CompletedWhy, ExpRun.ProgramCompletedWhy);
            AIPlayerSpikeMod.Log($"GOAL completed by its observed condition: {d.CompletedWhy} (① rules: a cook step with no count) area=craft");
            CraftScriptStats(run, now, "end");
            if (Goal.kind == GoalKind.Cook) AICook.MarkStepOwedNow();   // what the step took out for nobody here goes to a shared chest right after
            AIGoals.EndGoal(server, player, now, doneEnd, EndOrder.ClearStopReport, "단계 완료 조건 충족(프로그램이 완료)");
            return;
        }
        if (d.Blocked)
        {
            if (IsDirectGoal(Goal.kind)) { ApplyDirectBlocked(server, player, now, run, d); return; }
            // '막힘': the step ends not done (the plan's C5 recheck is 커밋 5: recheck=none); what the give skill left on the floor is said
            string floor = d.BlockedWhy == CraftScriptState.FloorAgainWhy ? null : AIInventory.FloorLeft(Goal);   // 검수 G1: the item is back in the bag — no '바닥에 둠'
            string why = d.BlockedWhy + (string.IsNullOrEmpty(floor) ? "" : " · " + floor);
            string stepText = Goal.Text;
            // 실기 6 K4 (t=5178.9 → 5179.0): a step whose completion condition holds is never ended blocked — the completion is
            // judged first, now (not at the next 0.5 s check): a craft total with the bag already holding the count, a smelt take
            // with nothing left to come (TakeDone), a store with nothing left to store. Met → completed (goal_done), the plan goes on.
            // 공용생활 실기 1판 D2: a chest take with nothing more to do may be done-short (moved some, the rest another's plan share)
            if (Goal.kind == GoalKind.Take) AIInventory.AllowShareShort(Goal);
            AIGoals.CheckSoon();
            if (AIGoals.CheckDone(server, player, now)) { AIPlayerSpikeMod.Log($"SCRIPT blocked candidate set aside: step='{stepText}' why='{why}' — its completion condition holds (completed) area=craft"); CraftScriptStats(run, now, "end"); return; }
            // 공용 검수 B-2 (impl-6): the press would use another's share in the bag — the owed deposit goes in before this step (at the
            // shared base; elsewhere none: blocked as before, with those words)
            if (AIPlanner.DepositFirstRecheck(server, player, now, "blocked")) { AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{stepText}' why='{why}' recheck=deposit-first area=craft"); CraftScriptStats(run, now, "end"); return; }
            // 공용생활 R5 (share.empty on): an empty take — the step after it is walked; enough or filled before the step that uses the
            // result → the take is passed over (not done); not filled → blocked with the empty words (never C5: it would put steps
            // before the take and run the empty take again)
            bool emptyPassed = AIPlanner.EmptyTakeRecheck(server, player, now, out string emptyText);
            int recheck = ApplyEmptyTakeRecheckBranch(ref why, emptyPassed, emptyText, w => AIPlanner.BlockedRecheck(server, player, now, w));
            if (recheck == 1) { AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{stepText}' why='{why}' recheck=empty-passed area=craft"); CraftScriptStats(run, now, "end"); return; }
            if (recheck == 2) { AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{stepText}' why='{why}' recheck=inserted area=craft"); CraftScriptStats(run, now, "end"); return; }
            int againN = AIPlanner.BlockedAgain(run.ShortItem, now);   // 5-4: said, never stopped (the step result carries the count and its words)
            string again = BlockRepeat.Phrase(againN);
            AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{Goal.Text}' why='{why}{(again != null ? " · " + again : "")}' recheck=none area=craft");
            CraftScriptStats(run, now, "end");
            if (d.Rule == CraftScriptState.CookChestRule || d.Rule == CraftScriptState.CookTakenRule) AICook.LostSaid();   // the words of what was taken out of a pot: said once
            long directActId = 0;
            FacilityNoPathRef liveNoPath = default;
            if (d.FacilityAccess)
            {
                var effectiveWay = AIActLog.EffectiveFacilityWay(server, player, Goal, d.WorkWay);
                long recordedId = AIActLog.FacilityBlockedId(server, player, Goal, why, effectiveWay);
                if (effectiveWay.id > 0)
                {
                    AIExperience.NoteFacilityNoPath(Goal, effectiveWay, recordedId);
                    if (recordedId > 0) directActId = recordedId;
                }
                else if (!d.NoPathJudged && d.WorkWay.id == 0)
                {
                    AIExperience.TryFindLiveFacilityNoPath(Goal, server, player, now, out liveNoPath);
                }
            }
            AIGoals.EndBlocked(server, player, now, why, d.BlockedKind, againN, again, d.MoveBlocked, d.RelatedItems,
                hasFacilityAccessBlock: d.FacilityAccess, directFailActId: directActId, liveNoPath: liveNoPath);
            return;
        }
        if (c == null)
        {
            _retryAt = now + Settings().waitSeconds; _needCall = true; _needReason = "① 실행기: 고를 것이 없어 다시 살핌";
            return;
        }
        if (IsDirectGoal(Goal.kind) && (row?.Role == CraftRole.Direct || c.kind == "sleep" || (c.kind == "inventory" && c.inventory?.mode == "use"))
            && (DirectGoalStarted(run, Goal.kind, AIGoals.GoalRevision) || AIPlanner.HasPendingStopFor(Goal)))
        {
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT direct pick dropped (already started, ended, or stopping) area=craft");
            return;
        }
        if (!run.Recheck(server, player, now, c, row)) return;
        if (row?.Role == CraftRole.TeamStation && run.TeamLoaded != "") run.TeamTried.Add(run.TeamLoaded);   // 공용생활 C4 (G4): walked to once in this step
        bool errand = c.inventory != null && AIInventory.Errand(c.inventory.mode);
        run.Pick0 = StepPickMemo.After(run.Pick0, c.kind, StepPickMemo.Of(c.kind, c.key, c.tile.x, c.tile.y, c.entity != Entity.Null, errand, errand ? c.inventory.errandTile.x : 0, errand ? c.inventory.errandTile.y : 0));
        ApplyOrHold(server, player, now, c, run.ResultLine(c, d.Rule));
    }

    // Resolves the three post-deposit-first blocked branches: empty-take pass (1), C5 insertion (2), or proceed to EndBlocked (0).
    private static int ApplyEmptyTakeRecheckBranch(ref string why, bool emptyPassed, string emptyText, Func<string, bool> blockedRecheck)
    {
        if (emptyPassed) return 1;
        if (emptyText != null) why += " · " + emptyText;
        else if (blockedRecheck(why)) return 2;
        return 0;
    }

    private static void ApplyDirectBlocked(World server, Entity player, float now, CraftScriptRun run, CraftPick d)
    {
        if (!CraftScriptInCharge || DirectGoalStarted(run, Goal.kind, AIGoals.GoalRevision)
            || AIPlanner.HasPendingStopFor(Goal)
            || AIPlanner.ReplanPending
            || (AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running))
        {
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT direct blocked set aside (state changed before apply) area=craft");
            return;
        }
        string whyDirect = d.BlockedWhy;
        AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{Goal.Text}' why='{whyDirect}' recheck=none area=craft");
        CraftScriptStats(run, now, "end");
        AIGoals.EndBlocked(server, player, now, whyDirect, StepWhy.None);
    }

    private static void SettleDirectEnd(World server, Entity player, float now, CraftScriptRun run, DirectEndKind kind, string reason, int answerReport)
    {
        string why = string.IsNullOrEmpty(reason)
            ? (Goal.kind == GoalKind.Sleep ? "침대에서 자기 종료" : Goal.kind == GoalKind.Look ? "상자 열어 보기 종료" : Goal.kind == GoalKind.SortChest ? "상자 정렬 종료" : "물품 사용 종료")
            : reason;
        if (run != null) { run.DirectEnd = DirectEndKind.None; run.DirectEndReason = ""; run.DirectSupplyWhy = ""; }
        if (run != null) CraftScriptStats(run, now, "end");
        switch (kind)
        {
            case DirectEndKind.Succeeded:
            {
                var doneEnd = AIGoals.EndIn(StepPath.Finished, why, ExpRun.ProgramCompletedWhy);
                if (answerReport > 0) doneEnd.AnswerReport = answerReport;
                AIPlayerSpikeMod.Log($"GOAL completed by direct skill: {why} area=craft");
                AIGoals.EndGoal(server, player, now, doneEnd, EndOrder.ClearStopReport, "직접 단계 완료");
                return;
            }
            case DirectEndKind.Unconfirmed:
            {
                var uncEnd = AIGoals.EndIn(StepPath.Unconfirmed, why, why);
                if (answerReport > 0) uncEnd.AnswerReport = answerReport;
                AIPlayerSpikeMod.Log($"GOAL ended unconfirmed by direct skill: {why} area=craft");
                AIGoals.EndGoal(server, player, now, uncEnd, EndOrder.ClearStopReport, "직접 단계 결과 미확인");
                return;
            }
            default:
            {
                if (answerReport > 0)
                {
                    var blkEnd = AIGoals.EndIn(StepPath.ExecBlocked, why, AIGoals.BlockedWhy + ": " + why);
                    blkEnd.Why = StepWhy.None;
                    blkEnd.AnswerReport = answerReport;
                    AIPlayerSpikeMod.Log($"GOAL ended blocked by direct skill stop: {why} area=craft");
                    AIGoals.EndGoal(server, player, now, blkEnd, EndOrder.ClearStopReport, "① 실행기: 단계 막힘(" + why + ")");
                    return;
                }
                AIGoals.EndBlocked(server, player, now, why, StepWhy.None);
                return;
            }
        }
    }

    // Hands off an exhausted destination approach into CraftScript's standard blocked-end pipeline.
    internal static void CraftScriptBlockFromApproach(World server, Entity player, float now, DestApproachBlock block)
    {
        if (block.ToolShortConfirmed && block.ToolShortNeedDamage > 0
            && !string.IsNullOrEmpty(block.TargetKey)
            && block.TargetKey.StartsWith("chest:", StringComparison.Ordinal)
            && !AIBase.InWorldBase(new int2(block.X, block.Y)))
        {
            AIWayLayer.Memory.NoteChestToolSeal(new int2(block.X, block.Y), block.ToolShortNeedDamage, block.TestedDamage, block.BlockTiles, block.Why);
        }
        var run = CsRun;
        // a look / sort_chest goal: the approach's end is the run's end kind, settled where every direct end is (CraftScriptCheckDirectDone)
        if (AIChestPointRules.IsVerb(Goal.kind))
        {
            CsState(run, now);
            if (run.DirectEnd == DirectEndKind.None) { run.DirectEnd = DirectEndKind.Blocked; run.DirectEndReason = block.Why ?? ""; }
            AIPlayerSpikeMod.Log($"SCRIPT direct chest approach ended blocked: goal='{Goal.Text}' why='{block.Why}' area=craft");
            AIGoals.CheckSoon();
            return;
        }
        run.ShortItem = Goal != null && Goal.item != ObjectID.None ? Goal.item.ToString() : "";
        string fullWhy = block.Why ?? "";
        StepWhy kind = Goal.kind == GoalKind.Take ? StepWhy.NotInChest
            : Goal.kind == GoalKind.Store ? StepWhy.NoChestRoom
            : Goal.kind == GoalKind.Place ? StepWhy.NoSpot
            : StepWhy.NothingToDo;
        try
        {
            if (Goal.IsReal)
            {
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                switch (Goal.kind)
                {
                    case GoalKind.Take:
                        if (Goal.item != ObjectID.None)
                        {
                            bool namedTake = AIInventory.GoalChestWhere("take", out int2 chestTile) != null;
                            int2 skipTile = namedTake ? chestTile : new int2(block.X, block.Y);
                            string head = namedTake ? "where 없이 시키면 고를 상자" : "다른 상자";
                            fullWhy += TakeOthersWords(server, player, skipTile, nowUnix, head, Goal.item.ToString());
                        }
                        break;
                    case GoalKind.Store:
                        if (AIInventory.GoalChestWhere("store", out int2 storeTile) != null)
                            fullWhy += OthersWords(server, player, true, storeTile, nowUnix, ". ", "where 없이 시키면 고를 상자");
                        else if (AIBasePick.Parse(Goal.where, out bool sMain, out int sx, out int sy))
                            fullWhy += ". " + AIBasePick.StoreWhy(sMain, sx, sy, EvalPickedBaseStoreBlock(server, player, sMain));
                        else
                            fullWhy += OthersWords(server, player, true, new int2(block.X, block.Y), nowUnix, ". ", "다른 상자");
                        break;
                    case GoalKind.Craft:
                    {
                        var obs = AIObservation.Take(server, player, false);
                        var cf = new CraftFacts();
                        ObjectID memId = !string.IsNullOrEmpty(block.StationId) && Enum.TryParse(block.StationId, out ObjectID parsed) ? parsed : ObjectID.None;
                        CraftStationFacts(server, player, obs, Entity.Null, false, Goal.where ?? "", new int2(block.X, block.Y), memId, cf, block.TargetKey);
                        if (!string.IsNullOrEmpty(cf.StationNote)) fullWhy += ". " + cf.StationNote;
                        break;
                    }
                    case GoalKind.Smelt:
                    {
                        string smeltFact = AISmelt.ApproachBlockFact(server, player, Goal, block.TargetKey ?? "", block.X, block.Y);
                        if (!string.IsNullOrEmpty(smeltFact)) fullWhy += ". " + smeltFact;
                        break;
                    }
                    case GoalKind.Place:
                    {
                        string placeFact = AIPlaceGoal.ApproachBlockFact(server, player, block.X, block.Y);
                        if (!string.IsNullOrEmpty(placeFact)) fullWhy += ". " + placeFact;
                        break;
                    }
                    case GoalKind.Cook:
                    {
                        AICook.ScriptFacts(server, player, out _, out _, out string cookNote, out _, out _, block.TargetKey);
                        if (!string.IsNullOrEmpty(cookNote)) fullWhy += ". " + cookNote;
                        break;
                    }
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("dest approach: block domain facts failed", e); }

        var relatedRaw = new List<string>();
        if (!string.IsNullOrEmpty(block.StationId)) relatedRaw.Add(block.StationId);
        else if (Goal.kind == GoalKind.Cook) relatedRaw.Add("CookingPot");
        var related = AIStepResult.CleanRelatedItems(relatedRaw);

        run.IdleD = null; run.TidyD = null;
        run.Pick = null; run.Row = null;
        bool facilityAccess = false;
        if (AIFacilityAct.Act(Goal.kind, Goal.mode) != "" && Goal.whereExplicit && !Goal.byCode)
        {
            if (Goal.kind == GoalKind.Store || Goal.kind == GoalKind.Take)
            {
                facilityAccess = AIFacilityAct.TryChestTile(Goal.where, out int gx, out int gy)
                    && AIFacilityAct.TryChestTile(block.TargetKey, out int tx, out int ty)
                    && gx == tx && gy == ty && gx == block.X && gy == block.Y
                    && (block.WorkWay.id == 0 || (block.WorkWay.x == gx && block.WorkWay.y == gy));
            }
            else
            {
                facilityAccess = Goal.where == block.TargetKey
                    && WayNotes.WhereTile(Goal.where, out int bx, out int by) && bx == block.X && by == block.Y
                    && (block.WorkWay.id == 0 || (block.WorkWay.x == bx && block.WorkWay.y == by));
            }
        }
        run.Decision = new CraftPick
        {
            Blocked = true,
            BlockedWhy = fullWhy,
            FacilityAccess = facilityAccess,
            WorkWay = block.WorkWay,
            NoPathJudged = block.NoPathJudged,
            BlockedKind = kind,
            MoveBlocked = true,
            Rule = "C6-목적지접근막힘",
            Tier = "dest-approach",
            Why = fullWhy,
            RelatedItems = related,
        };
        run.Pending = true; run.Id = _reqId; run.Rev = Revision;
        CraftScriptApply(server, player, now);
    }

    // ---- 실행층 정비 ① 커밋 6: the idle work (design 4장, Core/AIIdleWork.cs). No goal is ever set here (4-0).
    private static void IdlePick(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        if (TryBuildIdleReflex(server, player, now, prepared, o, cands, tidyWait: false)) return;
        var run = CsRun; var st = AIPlanner.Idle; var P = IdleWorkParams.Default;
        var tile = AIBody.TileOf(o.pos);
        var f = new IdleFacts { Now = now };
        try { f.InBase = AIShare.InMainBase(o.pos.x, o.pos.z); } catch (Exception e) { AIPlayerSpikeMod.LogError("idle work: base judgement failed", e); }   // 기지범위-판정-통일: the shared base judgement (was the built shape, else 15 tiles)
        Dictionary<ObjectID, int> inv = null;
        try { inv = AIBody.InventoryCounts(server, player); } catch { }
        foreach (var dep in AIPlanner.IdleDeposits(server, player)) if (dep != null && dep.Do == "store") f.Deposits.Add((dep.Item, dep.Count, dep.Where));   // 공용생활 R3 2b (empty until the 공용 commit 6)
        AIShare.SortIdleFacts(server, player, o, st, now, f);   // 상자분류정리 K7: the sort's turn (deposit → sort → wait) and a carry's chest (off: nothing)
        if (AITestSwitches.ChestSortActive) { f.Tidy = AIShare.TidyIdleRows(server, player, false); f.TidyBusy = AIPlanner.ReportBusy || AIShare.TidyIdleRunning; }   // 안 쓰는 물건 정리 X2: T3 (deposit → tidy → sort → wait)
        f.QuickStackBusy = AIQuickStack.BusyNow;   // the base quick stack: a round that runs stands first; a new one is asked in its turn (after the deposits)
        if (AITestSwitches.ChestSortActive) f.QuickStackReady = () => AIQuickStack.Ready(server, player, o, f.Tidy, false, now);
        f.InBag = item => inv != null && Enum.TryParse(item, out ObjectID id) && inv.TryGetValue(id, out int n) ? n : 0;
        // 검수 R1: only the ore wall groups are ores (a dirt wall, root or mushroom group is not); 검수 G2: rows left out are not offered
        var rows = new List<IdleRow>(cands.Count);
        var tiles = new AITileReader(server);
        foreach (var c in cands)
        {
            var r = new IdleRow { Kind = c.kind ?? "", Key = c.key ?? "", Item = c.itemId == ObjectID.None ? "" : c.itemId.ToString(), Label = c.targetLabel ?? "", Dist = math.distance(o.pos.xz, (float2)c.tile), HasTile = true, X = c.tile.x, Y = c.tile.y };
            if (c.kind == "gather_group" && c.gather != null)
                foreach (var t in c.gather.Targets) { r.Members++; if (t.Kind == "mine" && t.Ore) r.OreWalls++; }
            // 실기 craftbase-1 s1 (2194.8~2474.0: ore walls 2 tiles apart, each its own 'mine' row, no group — wait only): one ore wall's
            // own row is an ore too (its item: the ore)
            if (c.kind == "mine")
                try { if (tiles.HasWall(c.tile, out _, out bool ore, out int oreTs) && ore && TryOreObject(server, oreTs, out ObjectID oreItem)) { r.Members = 1; r.OreWalls = 1; r.Item = oreItem.ToString(); } }
                catch (Exception e) { AIPlayerSpikeMod.LogError("idle work: ore wall read failed", e); }
            rows.Add(r);
        }
        st.NoteHome(tile.x, tile.y);   // impl-6 R-b: where the idle work started (its first look) — ores only within P.OreRangeTiles of it
        foreach (var x in AIIdleWork.OreRows(rows, st, now, P)) f.Ores.Add(x);
        f.WaitRow = cands.FindIndex(c => c.kind == "wait");
        // 검수 반영 3: what the idle work started still runs → it goes on (continue), not picked again every heartbeat
        var running = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        f.RunningOwn = AIIdleWork.RunningOwn(running?.Key, run.IdleRunKey);   // 반영 확인 N13: Core value
        f.ContRow = cands.FindIndex(c => c.kind == "continue");
        var d = AIIdleWork.Decide(st, f, P);
        AICandidate pick = null;
        if (d.Action == "deposit")
        {
            try { if (Enum.TryParse(d.Item, out ObjectID id)) pick = AIInventoryMenu.IdleStoreRow(server, player, o, id, d.DepositCount, d.DepositWhere, AIBody.Current?.Key ?? "", AIPlanner.UnusedCarrySlot(server, player, d.Item)); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("idle work: deposit row failed", e); }
            if (pick == null) { st.DepositEnded(false, now, P); AIShare.DeferDepositFailed(d.Item); d.Action = "wait"; d.Item = ""; d.Row = f.WaitRow; if (d.Row >= 0) pick = cands[d.Row]; }
        }
        else if (d.Action == "sort")   // 상자분류정리 K7: the sort's take out of the chest (none: it stands this look; the trip goes on)
        {
            try { pick = AIShare.SortRow(server, player, o, d, AIBody.Current?.Key ?? "", now); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("idle work: sort row failed", e); }
            if (pick == null) { d.Action = "wait"; d.Sort = null; d.Item = ""; d.Row = f.WaitRow; if (d.Row >= 0) pick = cands[d.Row]; }
        }
        else if (d.Action == "tidy")   // 안 쓰는 물건 정리 X2 T3: the store errand into the role chest (none: the item is left out of this wait)
        {
            try { if (Enum.TryParse(d.Item, out ObjectID id)) pick = AIInventoryMenu.IdleStoreRow(server, player, o, id, d.TidyCount, d.TidyWhere, AIBody.Current?.Key ?? "", AIPlanner.UnusedRowSlot(server, player, d.Item, d.TidyWhere)); }   // X7a: a gear row names its slot
            catch (Exception e) { AIPlayerSpikeMod.LogError("idle work: tidy row failed", e); }
            if (pick == null) { AIShare.TidyErrandApplied(false, d.Item, d.TidyCount, d.TidyWhere); AIShare.TidyErrandEnded(false, false, TidyFailKind.NoChestRoute); d.Action = "wait"; d.Item = ""; d.Row = f.WaitRow; if (d.Row >= 0) pick = cands[d.Row]; }
        }
        else if (d.Row >= 0) pick = cands[d.Row];
        st.Note(d);   // 공용생활 §11: the idle work's words for the team board (AIShare.IdleWorkNow)
        RecordScriptDecision(now, prepared, o, cands);
        run.Pick = pick; run.Row = null; run.Decision = null; run.IdleD = d; run.TidyD = null; run.Pending = true; run.Id = _reqId; run.Rev = prepared.GoalRevision;
        if (d.Line != run.IdleLine || now - run.IdleLineAt >= 60f) { run.IdleLine = d.Line; run.IdleLineAt = now; AIPlayerSpikeMod.Log($"{d.Line} (decision #{_reqId}{(st.FarOres > 0 ? $"; ores beyond {P.OreRangeTiles:F0} tiles of the start ({st.HomeX},{st.HomeY}) left out: {st.FarOres}" : "")})"); }
    }

    private static void IdleApply(World server, Entity player, float now, CraftScriptRun run, AICandidate c)
    {
        var d = run.IdleD; run.IdleD = null;
        if (run.Rev != Revision || !IdleInCharge) { if (d?.Action == "reflex") ClearUnappliedCommit(run.ReflexSt, c); if (!StepScriptBlockedByCombat && !S._inCombat) { _needCall = true; _needReason = "대기 작업 선택 버림(상태가 바뀜)"; } return; }
        if (d?.Action == "quickstack") { ApplyQuickStack(server, player, now, run); return; }   // no row: it stands while the round runs
        if (c == null)
        {
            ConsumeNoneIssue(run.ObsIssueSeq, run.Rev);
            _retryAt = now + Settings().waitSeconds; _needCall = true; _needReason = "대기 작업: 제자리";
            return;
        }
        if (d.Action == "reflex")
        {
            ApplyIdleReflex(server, player, now, run, c, d, tidyWait: false);
            return;
        }
        string stale = StaleReason(server, player, c, run.Rev);
        if (stale != null)
        {
            // 검수 G2: the row is left out for a while (the ① rules' 5 s) and the next look waits as long (no re-pick every 0.3 s)
            AIPlanner.Idle.LeavePick(d, c.key, now, IdleWorkParams.Default);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} IDLE DISCARD: {stale} (left out {IdleWorkParams.Default.LeaveSeconds:F0}s)");
            // 반영 확인 G2-a: only the idle work's own next look waits (IdleRetryHold, while it is in charge: no fight, no open list) —
            // the brain's _retryAt would hold every call (a fight's first decision, self-defence) as well
            run.IdleRetryAt = now + IdleWorkParams.Default.LeaveSeconds; _needCall = true; _needReason = "대기 작업 선택 버림(" + stale + ")";
            return;
        }
        if (d.Action == "deposit") { AIPlanner.Idle.DepositRunning = true; run.IdleDepositKey = c.key ?? ""; AIShare.DeferIdleTry(d.Item); }   // 공용생활 R3 2b
        if (d.Action == "sort") { run.IdleSortKey = c.key ?? ""; AIShare.SortApplied(d.Sort, c.key ?? ""); }   // 상자분류정리 K7
        if (d.Action == "tidy") { run.IdleTidyKey = c.key ?? ""; AIShare.TidyErrandApplied(false, d.Item, d.TidyCount, d.TidyWhere); }   // 안 쓰는 물건 정리 X2 T3
        run.IdleRunKey = AIIdleWork.RunKeyAfter(d.Action, c.kind, c.key, run.IdleRunKey);
        ApplyIdleWork(server, player, now, run, c, $"DECISION #{run.Id} IDLE RESULT action={d.Action} ({Trim(Summary(c), 80)}) area=craft");
    }

    // ---- 안 쓰는 물건 정리 X2 (design 2-9 ⑥, 재검수 R4-2): the 정리 전용 대기's own pick — only Now, the base, the tidy rows, the bag and the wait
    // row are read (no IdleDeposits, no SortIdleFacts, no NoteHome, no ores: no SORT / IDLE line, the idle work's state untouched), then
    // AIIdleWork.DecideTidyOnly: tidy or none
    private static void TidyWaitPick(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        if (TryBuildIdleReflex(server, player, now, prepared, o, cands, tidyWait: true)) return;
        var run = CsRun; var tw = AIPlanner.Cur.TidyWait; var P = IdleWorkParams.Default;
        var f = new IdleFacts { Now = now };
        try { f.InBase = AIShare.InMainBase(o.pos.x, o.pos.z); } catch (Exception e) { AIPlayerSpikeMod.LogError("tidy wait: base judgement failed", e); }   // 기지범위-판정-통일: the shared base judgement (was the built shape, else 15 tiles)
        Dictionary<ObjectID, int> inv = null;
        try { inv = AIBody.InventoryCounts(server, player); } catch { }
        f.InBag = item => inv != null && Enum.TryParse(item, out ObjectID id) && inv.TryGetValue(id, out int n) ? n : 0;
        f.Tidy = AIShare.TidyIdleRows(server, player, true); f.TidyBusy = AIPlanner.ReportBusy;
        f.QuickStackBusy = AIQuickStack.BusyNow; f.QuickStackReady = () => AIQuickStack.Ready(server, player, o, f.Tidy, true, now);
        f.WaitRow = cands.FindIndex(c => c.kind == "wait");
        var d = AIIdleWork.DecideTidyOnly(tw, f, P);
        AICandidate pick = null;
        if (d.Action == "tidy")
        {
            try { if (Enum.TryParse(d.Item, out ObjectID id)) pick = AIInventoryMenu.IdleStoreRow(server, player, o, id, d.TidyCount, d.TidyWhere, AIBody.Current?.Key ?? "", AIPlanner.UnusedRowSlot(server, player, d.Item, d.TidyWhere)); }   // X7a: a gear row names its slot
            catch (Exception e) { AIPlayerSpikeMod.LogError("tidy wait: row failed", e); }
            if (pick == null) { AIShare.TidyErrandApplied(true, d.Item, d.TidyCount, d.TidyWhere); AIShare.TidyErrandEnded(true, false, TidyFailKind.NoChestRoute); d.Action = "none"; d.Item = ""; }
        }
        RecordScriptDecision(now, prepared, o, cands);
        run.Pick = pick; run.Row = null; run.Decision = null; run.IdleD = null; run.TidyD = d; run.Pending = true; run.Id = _reqId; run.Rev = prepared.GoalRevision;
    }
    private static void TidyWaitApply(World server, Entity player, float now, CraftScriptRun run, AICandidate c)
    {
        var d = run.TidyD; run.TidyD = null;
        if (run.Rev != Revision || !TidyWaitInCharge) { if (d?.Action == "reflex") ClearUnappliedCommit(run.ReflexSt, c); if (!StepScriptBlockedByCombat && !S._inCombat) { _needCall = true; _needReason = "정리 전용 대기 선택 버림(상태가 바뀜)"; } return; }
        if (d?.Action == "quickstack") { ApplyQuickStack(server, player, now, run); return; }   // no row: it stands while the round runs
        if (d?.Action == "none") { ConsumeNoneIssue(run.ObsIssueSeq, run.Rev); return; }
        if (c == null || d == null) return;
        if (d.Action == "reflex")
        {
            ApplyIdleReflex(server, player, now, run, c, d, tidyWait: true);
            return;
        }
        if (d.Action != "tidy") return;   // none: it stands (the planner's tick closes the wait when nothing is left)
        string stale = StaleReason(server, player, c, run.Rev);
        if (stale != null)
        {
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} TIDYWAIT DISCARD: {stale}");
            run.TidyRetryAt = now + IdleWorkParams.Default.LeaveSeconds; _needCall = true; _needReason = "정리 전용 대기 선택 버림(" + stale + ")";
            return;
        }
        AIPlanner.Cur.TidyWait.Running = true; run.TidyRunKey = c.key ?? "";
        AIShare.TidyErrandApplied(true, d.Item, d.TidyCount, d.TidyWhere);
        AIPlayerSpikeMod.Log($"TIDYWAIT row {AIAgent.Cur.Name}: {d.Item} {d.TidyCount} → {d.TidyWhere} (decision #{run.Id})");
        ApplyIdleWork(server, player, now, run, c, $"DECISION #{run.Id} TIDYWAIT RESULT action=tidy ({Trim(Summary(c), 80)}) area=craft");
    }

    // the base quick stack's turn (the idle work's and ⑥'s): a round not yet running starts with what this look found; then nothing
    // is asked of the body — AIQuickStack.Tick runs the round and wakes the next look when it ends
    private static void ApplyQuickStack(World server, Entity player, float now, CraftScriptRun run)
    {
        ConsumeNoneIssue(run.ObsIssueSeq, run.Rev);
        if (AIQuickStack.BusyNow) return;
        if (AIQuickStack.Begin(server, player, now)) { AIPlayerSpikeMod.Log($"DECISION #{run.Id} IDLE RESULT action=quickstack area=craft"); return; }
        _retryAt = now + Settings().waitSeconds; _needCall = true; _needReason = "대기 작업: 빠른 쌓기를 시작하지 못함";
    }

    private static void ApplyIdleWork(World server, Entity player, float now, CraftScriptRun run, AICandidate c, string head)
    {
        int prevRun = AIBody.Current?.Run ?? 0;
        var outcome = ApplyOrHold(server, player, now, c, head);
        if (outcome == AnswerOutcome.Hold)
        {
            S._heldNoneObsSeq = run.ObsIssueSeq;
            S._heldNoneRev = run.Rev;
        }
        else if (outcome == AnswerOutcome.Continue) ConsumeNoneIssue(run.ObsIssueSeq, run.Rev);
        else if (outcome == AnswerOutcome.ApplyNow) ConfirmIdleSkillStarted(c, prevRun, run.ObsIssueSeq, run.Rev);
    }

    private static void ApplyIdleReflex(World server, Entity player, float now, CraftScriptRun run, AICandidate c, IdleDecision d, bool tidyWait)
    {
        string stale = StaleReason(server, player, c, run.Rev);
        if (stale != null)
        {
            run.ReflexSt?.Leave(c.key ?? "", IdleWorkParams.Default.LeaveSeconds, "고른 뒤 다시 보니 못 함: " + stale, now);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} {(tidyWait ? "TIDYWAIT" : "IDLE")} REFLEX DISCARD: {stale} (left out {IdleWorkParams.Default.LeaveSeconds:F0}s)");
            if (tidyWait) run.TidyRetryAt = now + IdleWorkParams.Default.LeaveSeconds;
            else run.IdleRetryAt = now + IdleWorkParams.Default.LeaveSeconds;
            _needCall = true;
            _needReason = (tidyWait ? "정리 전용 대기" : "대기 작업") + " 자동반사 버림(" + stale + ")";
            return;
        }
        var before = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        int prevRun = before?.Run ?? 0;
        string head = $"DECISION #{run.Id} {(tidyWait ? "TIDYWAIT" : "IDLE")} RESULT action=reflex rule={d.Item} ({Trim(Summary(c), 80)}) area=craft";
        AnswerOutcome outc;
        S._reflexStart = true;
        try { outc = ApplyOrHold(server, player, now, c, head); }
        finally { S._reflexStart = false; }
        if (outc == AnswerOutcome.Hold)
        {
            S._heldReflexPreempt = true;
            S._heldNoneObsSeq = run.ObsIssueSeq;
            S._heldNoneRev = run.Rev;
            return;
        }
        if (outc == AnswerOutcome.Continue)
        {
            if (before != null) run.IdleReflexRun = before.Run;
            ConsumeNoneIssue(run.ObsIssueSeq, run.Rev);
            return;
        }
        if (outc == AnswerOutcome.ApplyNow)
        {
            OnIdleReflexSkillApplied(c, prevRun, run.ObsIssueSeq, run.Rev, now);
        }
    }

    private static bool ConfirmIdleSkillStarted(AICandidate c, int prevRun, int obsSeq, int pickRev)
    {
        var after = AIBody.Current;
        if (after != null && after.Status == SkillStatus.Running && (after.Run != prevRun || after.Key == c.key))
        {
            ConsumeNoneIssue(obsSeq, pickRev);
            return true;
        }
        _needCall = true;
        return false;
    }

    private static void OnIdleReflexSkillApplied(AICandidate c, int prevRun, int obsSeq, int pickRev, float now)
    {
        var run = CsRun;
        if (ConfirmIdleSkillStarted(c, prevRun, obsSeq, pickRev))
            run.IdleReflexRun = AIBody.Current.Run;
        else
            run.ReflexSt?.Leave(c?.key ?? "", 5f, "시작 거절", now);
    }
}
