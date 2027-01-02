// AIBrain — the per-character decision state, its reset and the names other modules call (refactor S5: AIBrain is
// one partial class over AIBrain.cs, AIBrain.Loop.cs, AIBrain.Candidates.cs and AIBrain.Prep.cs (S6b); the shared types
// stay in AIDecisions.cs).
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIBrain
{
    // ---- per-character state (multi-AI): every field below lives in one State per AI character (AIAgent.Cur).
    private sealed partial class State
    {
        public Preparation Preparation;
        public int Revision;
        public int _reqRev;
        public int _reqId;
        public string _reqTrigger = "";
        public float _lastCallStart = -999f;
        public float _retryAt;
        public bool _applying;
        public bool _needCall;
        public string _needReason = "";
        public string _needSkillName = "";
        public bool _needEmergency, _reqEmergency;
        public readonly HashSet<Entity> _seenEnemies = new HashSet<Entity>();
        public readonly HashSet<Entity> _seenGraves = new HashSet<Entity>();
        public readonly Dictionary<Entity, ObjectID> _callEnemies = new Dictionary<Entity, ObjectID>();
        public int _hpAtLastCall = -1;
        public bool _wasDown;
        public bool _treeStepNext;
        public bool _issuePending;
        public int _issueSeq;
        public int _combatIssueSeq = -1, _combatIssueRev = -1;
        public bool _heldFromNone;
        public int _heldNoneObsSeq, _heldNoneRev;
        public bool _heldReflexPreempt;
        public bool _reflexStart;
        public bool _externalMoveCancel;
        public bool _inCombat;
        public bool _autoTidyTried;
        public bool _bagTidyRunning;
        public readonly List<float> PrepMs = new List<float>();
        public int PrepRestarts;
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Brain);
    private static State S => StateOf(AIAgent.Cur);

    internal static bool IsExternalMoveCancelActive => S._reflexStart || S._externalMoveCancel;

    internal static void RunExternalMoveCancel(Action act)
    {
        var state = S;
        bool prev = state._externalMoveCancel;
        state._externalMoveCancel = true;
        try { act(); }
        finally { state._externalMoveCancel = prev; }
    }

    public static DecisionsSettings Settings() => AIDecisionsApi.Settings();
    internal static DecisionsUsage Usage() => AIDecisionsApi.Usage();
    private static string WhoText(DecisionsUsage u) => AIDecisionsApi.WhoText(u);

    public static AIGoal Goal { get => AIGoals.Goal; set => AIGoals.Goal = value; }   // AIGoals (refactor S3)
    public static int Revision { get => S.Revision; set => S.Revision = value; }
    // Self-defence also changes Revision. Only goal changes invalidate an upper plan.
    public static int GoalRevision => AIGoals.GoalRevision;
    // An enemy within combat range (the close-fight state of the brain tick): a measured step's completion waits (AIGoals.CheckDone).
    public static bool CombatModeOn => AICombatChoices.On;
    public static string CombatModeWhy => AICombatChoices.Why;
    internal static void BrainBlocked(string kind, float now)
    {
        DestApproachAway(AIAgent.Cur?.Id);
        AICombatChoices.BrainBlocked(kind, now);
    }

    // Structured fields for candidate assembly.
    internal static void HeadFields(AICandidate c, out string mode, out string item)
    {
        mode = c.HeadMode;
        item = c.HeadItem;
    }

    // The short line of a picked choice, made when it is shown (execution logs, the last-choice note).
    internal static string Summary(AICandidate c)
    {
        if (c == null) return "";
        HeadFields(c, out string mode, out string item);
        return AIChoiceHead.Summary(c.kind, c.key, mode, item, c.targetLabel, c.hasTile, c.tile.x, c.tile.y);
    }

    public static bool InCombatNow => S._inCombat;
    public static bool Verbose;

    public static bool Preparing => S.Preparation != null;
    internal static bool RealGoalChoiceBusy => Goal.IsReal && (S.Preparation != null || _held != null || StepScriptHasPendingPick());
    private static int _reqRev { get => S._reqRev; set => S._reqRev = value; }
    private static int _reqId { get => S._reqId; set => S._reqId = value; }
    private static string _reqTrigger { get => S._reqTrigger; set => S._reqTrigger = value; }

    private static float _lastCallStart { get => S._lastCallStart; set => S._lastCallStart = value; }
    private static float _retryAt { get => S._retryAt; set => S._retryAt = value; }
    private static bool _applying { get => S._applying; set => S._applying = value; }
    internal static bool _needCall { get => S._needCall; set => S._needCall = value; }
    // Every new reason clears the emergency, breach, and skill-origin markers; callers that append preserve _needSkillName via AppendNeedReason.
    internal static string _needReason { get => S._needReason; set { S._needReason = value; S._needEmergency = false; S._needBreach = false; S._needSkillName = ""; } }
    private static HashSet<Entity> _seenEnemies => S._seenEnemies;
    private static Dictionary<Entity, ObjectID> _callEnemies => S._callEnemies;   // enemies in view at the last observation
    internal static int _hpAtLastCall { get => S._hpAtLastCall; set => S._hpAtLastCall = value; }
    // 2026-11-08 목표 계층 2단계: remembered ores of a goal item offered directly (nearest first); the rest stay in the list
    internal const int DirectGoalOres = 3;
    private static int _exploreOptions { get => S._exploreOptions; set => S._exploreOptions = value; }   // explore candidates offered in the last build
    private static string _exploreFrontierNote { get => S._exploreFrontierNote; set => S._exploreFrontierNote = value; }      // last remembered-frontier search (when nothing new within one screen)
    private static int _toolShortRed { get => S._toolShortRed; set => S._toolShortRed = value; }   // reduction of the easiest tool-short goal wall in the last build
    internal static bool _nonExploreGoal { get => S._nonExploreGoal; set => S._nonExploreGoal = value; }
    internal static int _nonExploreGoalRev { get => S._nonExploreGoalRev; set => S._nonExploreGoalRev = value; }
    internal static bool _nonExploreVisible { get => S._nonExploreVisible; set => S._nonExploreVisible = value; }
    internal static bool IsNonExploreGatherGoal(World server, AIGoal g)
    {
        if (g == null || !g.IsReal || g.kind != GoalKind.Gather || g.item == ObjectID.None || server == null || !server.IsCreated) return false;
        Entity prefab = AIGameData.PrimaryPrefab(server.EntityManager, g.item, 0);
        return prefab != Entity.Null && server.EntityManager.HasComponent<PlayerGraveCD>(prefab);
    }
    private static bool _wasDown { get => S._wasDown; set => S._wasDown = value; }
    private static Entity _aliveBody { get => S._aliveBody; set => S._aliveBody = value; }
    private static string _skippedNote { get => S._skippedNote; set => S._skippedNote = value; }
    private static bool _treeStepNext { get => S._treeStepNext; set => S._treeStepNext = value; }
    private static bool _issuePending { get => S._issuePending; set => S._issuePending = value; }

    internal static void WakeNoneIssue()
    {
        if (Goal.kind != GoalKind.None) return;
        _issuePending = true;
        S._issueSeq++;
        _needCall = true;
    }

    private static void WakeThreatIssue()
    {
        if (Goal.kind != GoalKind.None) return;
        // Combat may consume a run of threats only while no other observation is owed.
        bool threatsOnly = !_issuePending || (S._combatIssueRev == Revision && S._combatIssueSeq == S._issueSeq);
        WakeNoneIssue();
        if (!threatsOnly) return;
        S._combatIssueSeq = S._issueSeq;
        S._combatIssueRev = Revision;
    }

    private static void ConsumeCombatIssue()
    {
        if (Goal.kind != GoalKind.None || !_issuePending || S._combatIssueRev != Revision || S._combatIssueSeq != S._issueSeq) return;
        _issuePending = false;
        S._needEmergency = false;
        _needCall = false;
    }

    internal static void ResetIdleEngagement()
    {
        _issuePending = false;
        S._combatIssueSeq = S._combatIssueRev = -1;
        S._needEmergency = S._needBreach = false;
        ResetNoneScript();
    }

    // 공간 출구 질문 (2026-11-08): the next call asks an area's exits without the peaceful floor (like a tree step).
    internal static void MarkAreaQuestion() { if (!AITestControl.Held) S._treeStepNext = true; }   // TEST ONLY /ai hold: no floor-free call mark
    public static int Switches { get => S.Switches; set => S.Switches = value; }
    public static int SwitchBoundary { get => S.SwitchBoundary; set => S.SwitchBoundary = value; }
    public static int SwitchEmergency { get => S.SwitchEmergency; set => S.SwitchEmergency = value; }
    public static int SwitchMid { get => S.SwitchMid; set => S.SwitchMid = value; }
    public static int SwitchShort { get => S.SwitchShort; set => S.SwitchShort = value; }
    public static int SwitchIdle { get => S.SwitchIdle; set => S.SwitchIdle = value; }
    public static int Held { get => S.Held; set => S.Held = value; }
    public static int HeldDropped { get => S.HeldDropped; set => S.HeldDropped = value; }
    public static int ContinueChosen { get => S.ContinueChosen; set => S.ContinueChosen = value; }

    private static int _nPlans { get => BC._nPlans; set => BC._nPlans = value; }
    private static int _nPlansCached { get => BC._nPlansCached; set => BC._nPlansCached = value; }

    // Per-preparation search results. StepPreparation restores the previous context after each slice.
    internal sealed class BuildContext
    {
        public AITunnel.PlanBatch Batch;
        public ExpeditionQuery Query;
        public int RouteCountHint;
        public readonly Dictionary<long, int> PlanToolRed = new Dictionary<long, int>();
        public readonly Dictionary<long, AITunnelSearch.PlanBlockKind> PlanBlock = new Dictionary<long, AITunnelSearch.PlanBlockKind>();
        public readonly Dictionary<long, bool> PlanUnseen = new Dictionary<long, bool>();
        public readonly Dictionary<long, (float at, int2 from, TunnelPlan plan, string why, int mapRev)> Plans = new Dictionary<long, (float, int2, TunnelPlan, string, int)>();
        public bool Trapped;   // 이동 갇힘 파나감 (2026-11-16): this build's map verdict found no way out on foot (AIBrain.MoveCommonJudgeTrapped)
        public readonly Dictionary<int2, int> _reachDist = new Dictionary<int2, int>();
        public int _nPlans, _nPlansCached;
        public AILiveWorld World;   // scene replay S0b: the read window of this build (captured at the observation; AIBrain.Window.cs)
    }
    private static readonly BuildContext _ctx = new BuildContext();
    [ThreadStatic] private static BuildContext _building;
    internal static BuildContext BC => _building ?? _ctx;

    // ------------------------------------------------------------------ lifecycle

    public static void Reset()
    {
        AILife.Reset();
        AIBaseInside.Reset();
        AIMaintenance.Reset();
        CancelPendingChoices("reset");
        ClearDebtPicks();
        StepScriptDropPicks("reset");
        ResetIdleEngagement();
        AIEdge.WithPendingBreach("");
        ResetBuildFailures();
        DestApproachClear();
        ForgetPrewarm();   // 6-끊김수정.md (검수 S6): this character's prewarm targets go with its state
        S._fJob?.Dispose(); S._fJob = null; S._fJobCalc = null; S._fPending = false;
        AIMemory.Save(false);
        AITravel.SaveNow();   // 기억고침묶음 4: travel-memory.json too, when dirty (the same place as memory.json)
        AIWayLayer.ResetMember();
        MoveFledRoundsClear();
        AIDestGlobalPath.Reset();
        AIMoveTacticClient.AbortForCurrent();
        S._msProgressing = false;
        S._msProgressingGoalRev = 0;
        _graveHazardCooldowns.Remove(MbWho);
        _dangerWaits.Remove(MbWho);
        _npInstant.Remove(AIAgent.Cur.Id ?? "");
        SetBlockNote("");
        S._blockLogged = "";
        _sd = false;
        Goal = new AIGoal();
        AIGoals.ResetEnded();   // 목표 수 규칙 (검수 1 S10): the last world's ended steps are not this one's
        AIGoals.ResetObservation();   // nor the last goal's observation words (goal_observation)
        _needCall = false; _needReason = ""; _treeStepNext = false;
        _retryAt = 0f;
        S.PrepRestarts = 0;
        S._reflexStart = false;
        S._externalMoveCancel = false;
        S._autoTidyTried = false;
        S._bagTidyRunning = false;
        _seenEnemies.Clear();
        S._seenGraves.Clear();
        _hpAtLastCall = -1;
        _callEnemies.Clear();
        S._offerTiles.Clear();
        _wasDown = false;
        _aliveBody = Entity.Null;
        AICombatChoices.ResetBlock();
    }

    internal static void CancelPendingChoices(string why)
    {
        CancelPreparation(why);
        DropHeld(why);
    }

    // Test movement invalidates choices and the remembered-frontier search at the old place.
    internal static void ForgetPlace(string why)
    {
        CancelPendingChoices(why);
        StepScriptDropPicks(why);
        if (S._fJob != null || S._fPending) { S._fJob?.Dispose(); S._fJob = null; S._fJobCalc = null; S._fPending = false; AIPlayerSpikeMod.Log($"BRAIN: frontier search dropped ({why})"); }
        _needCall = true;
        _needReason = why;
    }

    // The goal state and its life (set, clear, done checks, the goal command) are in AIGoals (refactor S3);
    // these keep the names the brain and the feature modules call.
    public static void ClearGoal(GoalEnd e) => AIGoals.ClearGoal(e);

    // Host stop and goal-none finish here, including when no goal was active.
    internal static void DropOwedCall(string why)
    {
        bool owed = _needCall;
        CancelPendingChoices(why);
        StepScriptDropPicks(why);
        ClearDebtPicks();
        ResetIdleEngagement();
        ResetBuildFailures();
        S.PrepRestarts = 0;
        S.AskedExecutionRevision = S.ExecutionRevision;
        S._reflexStart = false;
        S._externalMoveCancel = false;
        _retryAt = 0f;
        AIEdge.WithPendingBreach("");
        _needCall = false; _needReason = ""; _treeStepNext = false;
        try { if (AIInventory.ChestIsOpen) AIInventory.CloseChest(); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: closing the chest failed", e); }
        AIPlayerSpikeMod.Log($"BRAIN: owed call dropped ({why}){(owed ? "" : " (none was owed)")}; chest closed");
    }
    // 3차 실기 검수 고칠 것 1·작은 것 b: the planned mining damage now (a remembered dead end is planned again when it rises)
    internal static int PlanDamageNow => S._planDamage;

    // refactor S2b: returns the value's answer (AISkill.End); with the test switch, logs when the sentence disagrees
    private static bool SkillRule(string rule, AISkill s, bool byText, bool byValue)
    {
        if (AITestSwitches.Test) SkillMismatch(rule, s, byText, byValue);
        return byValue;
    }

    private static void SkillMismatch(string rule, AISkill s, bool byText, bool byValue)
    {
        string mm = AIOutcomes.Mismatch(rule, byText, byValue, $"skill={s.Name} key={s.Key} end={s.End} reason='{Trim(s.Reason, 120)}'");
        if (mm != null) AIPlayerSpikeMod.Log("OUTCOME-MISMATCH " + mm);
    }

    // Called by AIBody.EndSkill for every finished skill.
    public static void OnSkillEnded(AISkill s, float now)
    {
        AIGoals.CheckSoon();   // D12: the completion is judged before the "기술 끝" call (the brain tick checks first)
        AILife.Ended(s);
        AIExpedition.Ended(s);
        AIFarmRoots.Ended(s);   // a root cut the farm goal offered: counted, or the plot left out of the step
        AIFarmSeedFetch.Ended(s);   // a fetch or walk the farm goal offered failed: its seeds or tile left out of the step
        AIActLog.SkillEnded(s);   // the interaction record: the failures held for this skill, on the goal run open when each happened
        DigFillDebtEnded(s);   // 기지벽 파고메우기 검수 1 중3: a debt row's place failed — counted, dropped at the limit or when the tile cannot take it
        InstantDoneNote(s, now);   // 반복오류 C: a walk that ended in its Start already "there"
        // a sort_chest goal's sort that ended at its time limit: the result is unknown — not an end the way memory or the failure list keeps
        bool resultUnknown = s is InventorySkill unknownSort && unknownSort.DirectUnconfirmed;
        bool warpManaged = s is WarpSkill || s is WarpUnlockSkill || (s.Key != null && s.Key.StartsWith("warp_src:", StringComparison.Ordinal));
        if (warpManaged) AIWarpRuntime.Ended(s, now);
        if (!resultUnknown && !warpManaged) AIWayLayer.Ended(s, now, S._offerTiles.TryGetValue(s.Key ?? "", out var wayTile) ? wayTile : ((int x, int y)?)null, MoveScriptDestInfo(s.Key));
        if (!warpManaged) StepScriptEnded(s, now);   // 실행 스크립트(채집·①): how what it started ended
        bool ignoredSkill = warpManaged || resultUnknown || s is LookSkill || s is InvSkill || s.SuppressFailureReport;
        bool isDown = s.Status == SkillStatus.Failed && SkillRule("skill-down", s, AIOutcomes.DownText(s.Reason), s.End == SkillEnd.Down);
        bool goneOther = s.End == SkillEnd.TargetGone;
        if (s.Status == SkillStatus.Failed && !ignoredSkill && !isDown && !AIOutcomes.DownText(s.Reason) && !goneOther)
        {
            bool oldLife = s is ILifeResult && s.ObservationGoalRevision >= 0 && s.ObservationGoalRevision != AIGoals.GoalRevision;
            var facts = s as IFailureFacts;
            var workKey = s.ResolveWorkKey();
            var reasonFact = s.ResolveFailure();
            AIPlanner.RecordFailure(s.Name, workKey.NormalizedKey, facts?.FailShape ?? reasonFact.Shape, s.Reason, s.ResolveTargets(),
                oldLife ? s.ObservationGoalText : Goal.IsReal ? Goal.Text : "", now, oldLife ? s.ObservationGoalRevision : -1);
        }
        else if (s.Status == SkillStatus.Failed && s.SuppressFailureReport && !isDown && !AIOutcomes.DownText(s.Reason))
            AIPlayerSpikeMod.Log($"SKILL-FAIL-SUPPRESSED skill={s.Name} key={s.Key} (job failure suppressed)");
        string st = s.Status == SkillStatus.Done ? "완료" : s.Status == SkillStatus.Failed ? "실패" : "취소";
        bool suppressGuardEnd = ConsumeSuppressGuardEndCall(s);
        if (_applying || suppressGuardEnd || s.SuppressEndDeciderCall) return;
        _needCall = true;
        _needReason = $"기술 끝({s.Name} {st})";
    }

    public static void HandleGoalCommand(World server, Entity player, string[] parts) => AIGoals.HandleGoalCommand(server, player, parts);
    public static void SetGoal(World server, Entity player, GoalKind kind, ObjectID item, string itemName, int count, string source) => AIGoals.SetGoal(server, player, kind, item, itemName, count, source);
    public static bool TryItemPublic(string s, out ObjectID id, out string name) => AIGoals.TryItemPublic(s, out id, out name);
    public static bool TryDeclaredItemPublic(string s, out ObjectID id, out string name) => AIGoals.TryDeclaredItemPublic(s, out id, out name);

    public static string StatusText(World server, Entity player)
    {
        string prog = "";
        if (Goal.kind == GoalKind.Gather || Goal.kind == GoalKind.Craft)
        {
            // 목표 수 규칙: total says the bag total, more the gain since the step started (AIGoals.StepProgress)
            AIGoals.StepProgress(server, player, out _, out long got, out _, out long progress);
            prog = Goal.countIs == AIGoalCount.Total ? $" · 가방 합계 {progress}/{Goal.count}" : $" · 이 단계 시작 뒤 진행 {got}/{Goal.count}";   // 선택지 사실 결함 ③
        }
        var u = Usage();
        return $"AI 목표: {Goal.Text}{(Goal.kind != GoalKind.None && !GoalSource.IsHost(Goal.source) ? "(" + Goal.source + ")" : "")}{prog} · {AIPlanner.StatusText()} · 이달 공용 API {u.calls}회 ${u.usd:F4}(그중 {WhoText(u)}) / 상한 ${Settings().monthlyCapUsd:F0}";
    }
}
