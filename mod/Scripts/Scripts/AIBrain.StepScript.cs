// AIBrain — one area picks at the end of preparation. The next tick rechecks its pick before applying it.
// Every area receives frame, end and cancellation hooks, even when ownership has changed.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static partial class AIBrain
{
    // One area of step scripts as the brain's hooks see it. Optional hooks are skipped when absent.
    private sealed class StepArea
    {
        public string Name;
        public Func<World, Entity, float, Preparation, AIObservation, List<AICandidate>, bool> PickSafe;
        public Action<World, Entity, float> Apply;
        public Action<World, Entity, float, bool> Frame;
        public Action<AISkill, float> Ended;
        public Func<string, bool> DropPick;         // the dodge drops a pick not applied yet (true: one was dropped)
        public Func<bool> Heartbeat;                // a running action is looked at again every HeartbeatSeconds, for HeartbeatWhy
        public float HeartbeatSeconds;
        public string HeartbeatWhy;
        public Func<bool> InCharge;
        public Func<bool> KeepGoalDirect;           // the goal's targets all stay direct (AIExpedition.KeepGoalDirect)
        public Action<World, Entity, AIObservation, CandBuild, List<AICandidate>> Load;   // area rows loaded after InventoryChoiceSurface
        public Func<bool> SuppressAfterBuildCheck;  // suppresses CheckGoalAfterBuild when this area owns build resolution
        public Func<bool> HasPendingPick;           // true while this area holds an unapplied pick for the current agent
        public Func<bool> HasSafetyPick;            // true while this area holds an unapplied retreat/keep-away pick
        public Func<string> LastRule;               // rule name of this area's latest decision
        public Func<int> LastDangerSpotId;          // danger spot id blocking this area's latest decision (-1 none)
        public Func<int> GoalRev;                   // goal revision owning this area's latest decision
        public Func<bool> LastDangerWaitTransient;  // true when the latest danger wait is a self-expiring transient wait
    }

    // the table's order is the order the areas are asked in; their goal kinds do not overlap (each area's *StepRules.Owns)
    private static readonly StepArea[] _stepAreas =
    {
        new StepArea
        {
            Name = "gather",
            PickSafe = GatherScriptPickSafe, Apply = GatherScriptApply, Frame = GatherScriptFrame, Ended = GatherScriptEnded,
            DropPick = why =>
            {
                if (!_gsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var g) || !(g.Pending || g.Pick != null)) return false;
                ClearGatherPick(g);
                AIPlayerSpikeMod.Log($"SCRIPT pick dropped ({why})"); return true;
            },
            Heartbeat = () => GatherScriptInCharge, HeartbeatSeconds = GatherScriptHeartbeatSeconds, HeartbeatWhy = "채집 스크립트 점검",
            InCharge = () => GatherScriptInCharge,
            KeepGoalDirect = () => GatherScriptInCharge,
            HasPendingPick = () => _gsRuns.TryGetValue(MbWho, out var g) && (g.Pending || g.Pick != null),
            HasSafetyPick = () => _gsRuns.TryGetValue(MbWho, out var g) && g.Pending && IsSafetyPick(g.Pick),
            LastRule = () => _gsRuns.TryGetValue(MbWho, out var g) ? (g.St?.LastRule ?? "") : "",
            LastDangerSpotId = () => _gsRuns.TryGetValue(MbWho, out var g) ? (g.St?.LastDangerSpotId ?? -1) : -1,
            GoalRev = () => _gsRuns.TryGetValue(MbWho, out var g) ? g.GoalRev : -1,
            LastDangerWaitTransient = () => _gsRuns.TryGetValue(MbWho, out var g) && g.St != null && g.St.LastDangerWaitTransient,
        },
        new StepArea
        {
            Name = "craft",
            PickSafe = CraftScriptPickSafe, Apply = CraftScriptApply, Frame = CraftScriptFrame, Ended = CraftScriptEnded,
            DropPick = why =>
            {
                if (!_csRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var c) || !(c.Pending || c.Pick != null)) return false;
                ClearCraftPick(c);
                AIPlayerSpikeMod.Log($"SCRIPT ① pick dropped ({why})"); return true;
            },
            InCharge = () => CraftScriptInCharge || IdleInCharge,
            SuppressAfterBuildCheck = () => (CraftScriptInCharge && Goal.kind == GoalKind.Cook
                && _csRuns.TryGetValue(MbWho, out var c) && c.Pending && c.Decision != null && !c.Decision.Blocked)
                || (CraftScriptInCharge && (Goal.kind == GoalKind.Sleep || Goal.kind == GoalKind.Look || Goal.kind == GoalKind.SortChest || AIGearSets.PickWaits(Goal))),
            HasPendingPick = () => _csRuns.TryGetValue(MbWho, out var c) && (c.Pending || c.Pick != null),
            HasSafetyPick = () => _csRuns.TryGetValue(MbWho, out var c) && c.Pending && IsSafetyPick(c.Pick),
            LastRule = () => _csRuns.TryGetValue(MbWho, out var c) ? (c.St?.LastRule ?? "") : "",
            LastDangerSpotId = () => _csRuns.TryGetValue(MbWho, out var c) ? (c.St?.LastDangerSpotId ?? -1) : -1,
            GoalRev = () => _csRuns.TryGetValue(MbWho, out var c) ? c.GoalRev : -1,
            LastDangerWaitTransient = () => _csRuns.TryGetValue(MbWho, out var c) && c.St != null && c.St.LastDangerWaitTransient,
        },
        // the move rules (AIBrain.MoveScript.cs) — third; for the steps they own only (MoveStepRules.Owns)
        new StepArea
        {
            Name = "move",
            PickSafe = MoveScriptPickSafe, Apply = MoveScriptApply, Frame = MoveScriptFrame, Ended = MoveScriptEnded,
            DropPick = why =>
            {
                if (!_msRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var m) || !(m.Pending || m.Pick != null)) return false;
                var pick = m.Pick;
                if (m.Decision != null && m.Decision.Replan) m.St?.CancelPendingReplan();
                m.Pending = false; m.Pick = null; m.Row = null; m.Decision = null;
                ClearUnappliedCommit(m.St, pick);
                AIPlayerSpikeMod.Log($"SCRIPT pick dropped ({why}) area=move"); return true;
            },
            Heartbeat = () => MoveScriptInCharge, HeartbeatSeconds = MoveScriptHeartbeatSeconds, HeartbeatWhy = "이동탐험 스크립트 점검",
            InCharge = () => MoveScriptInCharge,
            KeepGoalDirect = () => MoveScriptInCharge,
            SuppressAfterBuildCheck = () => Goal.kind == GoalKind.Follow || (Goal.kind == GoalKind.Goto && !DestApproachOn && _msRuns.TryGetValue(MbWho, out var m) && m.SuppressAfterBuildRev == Revision),
            HasPendingPick = () => _msRuns.TryGetValue(MbWho, out var m) && (m.Pending || m.Pick != null),
            HasSafetyPick = () => _msRuns.TryGetValue(MbWho, out var m) && m.Pending && IsSafetyPick(m.Pick),
            LastRule = () => _msRuns.TryGetValue(MbWho, out var m) ? (m.St?.LastRule ?? "") : "",
            LastDangerSpotId = () => _msRuns.TryGetValue(MbWho, out var m) ? (m.St?.LastDangerSpotId ?? -1) : -1,
            GoalRev = () => _msRuns.TryGetValue(MbWho, out var m) ? m.GoalRev : -1,
            LastDangerWaitTransient = () => _msRuns.TryGetValue(MbWho, out var m) && m.St != null && m.St.LastDangerWaitTransient,
        },
        // The farm rules (AIBrain.FarmScript.cs) — fourth
        new StepArea
        {
            Name = "farm",
            PickSafe = FarmScriptPickSafe, Apply = FarmScriptApply, Frame = FarmScriptFrame, Ended = FarmScriptEnded, Load = FarmScriptLoad,
            DropPick = why =>
            {
                if (!_fsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var f)) return false;
                bool had = f.Pending || f.Pick != null || f.PendingStartMeta != null;
                var pick = f.Pick;
                f.Pending = false; f.Pick = null; f.Row = null; f.Meta = null; f.Box = null; f.Facts = null; f.Decision = null;
                ClearPendingStart(f);
                if (!had) return false;
                ClearUnappliedCommit(f.St, pick);
                AIPlayerSpikeMod.Log($"SCRIPT pick dropped ({why}) area=farm"); return true;
            },
            Heartbeat = () => FarmScriptInCharge, HeartbeatSeconds = FarmScriptHeartbeatSeconds, HeartbeatWhy = "농사 규칙 점검",
            InCharge = () => FarmScriptInCharge,
            KeepGoalDirect = () => FarmScriptInCharge,
            SuppressAfterBuildCheck = () => FarmScriptInCharge,
            HasPendingPick = () => _fsRuns.TryGetValue(MbWho, out var f) && (f.Pending || f.Pick != null),
            HasSafetyPick = () => _fsRuns.TryGetValue(MbWho, out var f) && f.Pending && IsSafetyPick(f.Pick),
            LastRule = () => _fsRuns.TryGetValue(MbWho, out var f) ? (f.St?.LastRule ?? "") : "",
            LastDangerSpotId = () => _fsRuns.TryGetValue(MbWho, out var f) ? (f.St?.LastDangerSpotId ?? -1) : -1,
            GoalRev = () => _fsRuns.TryGetValue(MbWho, out var f) ? f.GoalRev : -1,
            LastDangerWaitTransient = () => _fsRuns.TryGetValue(MbWho, out var f) && f.St != null && f.St.LastDangerWaitTransient,
        },
        new StepArea
        {
            Name = "maintenance",
            PickSafe = MaintenanceScriptPickSafe, Apply = MaintenanceScriptApply, Frame = MaintenanceScriptFrame, Ended = MaintenanceScriptEnded, Load = MaintenanceScriptLoad,
            DropPick = why =>
            {
                if (!_mtsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var m)) return false;
                bool had = m.Pending || m.Pick != null;
                var pick = m.Pick;
                m.Pending = false; m.Pick = null; m.Row = null; m.Meta = null; m.Box = null; m.Decision = null;
                if (!had) return false;
                ClearUnappliedCommit(m.St, pick);
                AIPlayerSpikeMod.Log($"SCRIPT pick dropped ({why}) area=maintenance"); return true;
            },
            Heartbeat = () => MaintenanceScriptInCharge, HeartbeatSeconds = MaintenanceScriptHeartbeatSeconds, HeartbeatWhy = "정비 규칙 점검",
            InCharge = () => MaintenanceScriptInCharge,
            KeepGoalDirect = () => MaintenanceScriptInCharge,
            SuppressAfterBuildCheck = () => MaintenanceScriptInCharge,
            HasPendingPick = () => _mtsRuns.TryGetValue(MbWho, out var m) && (m.Pending || m.Pick != null),
            HasSafetyPick = () => _mtsRuns.TryGetValue(MbWho, out var m) && m.Pending && IsSafetyPick(m.Pick),
            LastRule = () => _mtsRuns.TryGetValue(MbWho, out var m) ? (m.St?.LastRule ?? "") : "",
            LastDangerSpotId = () => _mtsRuns.TryGetValue(MbWho, out var m) ? (m.St?.LastDangerSpotId ?? -1) : -1,
            GoalRev = () => _mtsRuns.TryGetValue(MbWho, out var m) ? m.GoalRev : -1,
            LastDangerWaitTransient = () => _mtsRuns.TryGetValue(MbWho, out var m) && m.St != null && m.St.LastDangerWaitTransient,
        },
        new StepArea
        {
            Name = "none",
            PickSafe = NoneScriptPickSafe, Apply = NoneScriptApply, Frame = NoneScriptFrame, Ended = NoneScriptEnded,
            DropPick = NoneScriptDropPick,
            InCharge = () => NoneIssueInCharge,
            HasPendingPick = () => _nsRuns.TryGetValue(MbWho, out var n) && (n.Pending || n.Pick != null),
            HasSafetyPick = () => _nsRuns.TryGetValue(MbWho, out var n) && n.Pending && IsSafetyPick(n.Pick),
            LastRule = () => _nsRuns.TryGetValue(MbWho, out var n) ? (n.St?.LastRule ?? "") : "",
            LastDangerSpotId = () => _nsRuns.TryGetValue(MbWho, out var n) ? (n.St?.LastDangerSpotId ?? -1) : -1,
            GoalRev = () => AIGoals.GoalRevision,
            LastDangerWaitTransient = () => false,
        },
    };

    // An area's retry wait of member id (until, in that area's run) ends now. The member's brain wake-up (_retryAt) set for it
    // is taken back too, unless something later moved it; a member who is not the current agent is entered for that.
    private static void ClearRetryUntil(string id, ref float until)
    {
        if (until <= 0f) return;
        if (AIAgent.Cur != null && string.Equals(AIAgent.Cur.Id ?? "", id, StringComparison.Ordinal))
        {
            if (_retryAt <= until + 0.05f) _retryAt = 0f;
            until = 0f;
            return;
        }
        var agent = AIAgent.ById(id);
        if (agent != null)
        {
            using (AIAgent.Enter(agent))
            {
                if (_retryAt <= until + 0.05f) _retryAt = 0f;
                until = 0f;
            }
            return;
        }
        until = 0f;
    }

    private sealed class DebtPickState
    {
        public AICandidate Pick;
        public int Rev;
        public float BackoffUntil;
        public bool Ready;
        public int ReadyFrame = -1;
        public World Server;
        public Entity Player;
    }
    private static readonly Dictionary<string, DebtPickState> _debtPicks = new Dictionary<string, DebtPickState>(StringComparer.Ordinal);
    private static DebtPickState DebtStateOf(string who)
    {
        who = who ?? "";
        if (!_debtPicks.TryGetValue(who, out var st)) _debtPicks[who] = st = new DebtPickState();
        return st;
    }
    private const float DebtStaleBackoff = 10f;

    internal static void ClearDebtPicks()
    {
        if (_debtPicks.TryGetValue(MbWho, out var st)) { st.Pick = null; st.BackoffUntil = 0f; st.Ready = false; st.ReadyFrame = -1; }
    }

    internal static void InvalidateDebtReady()
    {
        if (_debtPicks.TryGetValue(MbWho, out var st)) { st.Ready = false; st.ReadyFrame = -1; }
    }

    // Shared by the idle gate and candidate ownership checks.
    internal static bool DebtWorkReady()
    {
        if (!AIDigFillDebtBook.EnsureWorld(AIPlayerSpikeMod.WorldIdNow, UnityEngine.Time.realtimeSinceStartup)) return false;
        var d = DigFillDebt.Of(MbWho);
        if (d.Count == 0) return false;
        if (StepScriptBlockedByCombat || S._needEmergency || AITestControl.Held) return false;
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        if (cur != null) return false;
        var st = DebtStateOf(MbWho);
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (now < st.BackoffUntil) return false;
        int frame = UnityEngine.Time.frameCount;
        if (st.ReadyFrame == frame) return st.Ready;
        st.ReadyFrame = frame;
        if (st.Server == null || !st.Server.IsCreated || st.Player == Entity.Null) { st.Ready = false; return false; }
        float3 pos = AIWallData.BodyPos(st.Server, st.Player);
        float minSq = DigFillRules.StandOffTiles * DigFillRules.StandOffTiles;
        float maxSq = DigFillDebt.DebtMaxDist * DigFillDebt.DebtMaxDist;
        bool anyInRange = false;
        bool anyUntold = false;
        foreach (var it in d.Items)
        {
            float dx = it.X - pos.x, dy = it.Y - pos.z;
            float d2 = dx * dx + dy * dy;
            if (d2 < minSq) continue;
            if (!it.Told) anyUntold = true;
            if (d2 <= maxSq) anyInRange = true;
        }
        if (!anyInRange && !anyUntold) { st.Ready = false; return false; }
        bool hasWallBag = AIShare.AvailWallBag(st.Server, st.Player).Count > 0;
        st.Ready = (anyInRange && hasWallBag) || (anyUntold && !hasWallBag);
        return st.Ready;
    }

    private static bool TryPickBaseFill(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        var st = DebtStateOf(MbWho);
        st.Server = server; st.Player = player;
        if (now < st.BackoffUntil) return false;
        if (prepared == null || prepared.Emergency || StepScriptBlockedByCombat || S._needEmergency || AITestControl.Held)
            return false;
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        if (cur != null) return false;
        var d = DigFillDebt.Of(MbWho);
        if (d.Count == 0) return false;
        float3 me = o != null ? o.pos : AIWallData.BodyPos(server, player);
        float minSq = DigFillRules.StandOffTiles * DigFillRules.StandOffTiles;
        float maxSq = DigFillDebt.DebtMaxDist * DigFillDebt.DebtMaxDist;
        AICandidate pick = null;
        float pickDist2 = 0f;
        bool skippedHot = false;
        if (cands != null)
        {
            bool dangerRead = false;
            int dHp = 1, dMaxHp = 1; float dHot = 0f; bool dHasFood = false;
            foreach (var c in cands)
            {
                if (!IsDebtCandidate(c)) continue;
                float dx = c.tile.x - me.x, dy = c.tile.y - me.z;
                float d2 = dx * dx + dy * dy;
                if (d2 < minSq || d2 > maxSq) continue;
                if (AIWayLayer.Memory.HasFledSpots)
                {
                    if (!dangerRead)
                    {
                        ReadLiveDangerInput(server, player, out dHp, out dMaxHp, out dHot, out dHasFood);
                        dangerRead = true;
                    }
                    if (AIWayLayer.Memory.HasActiveDangerAt(c.tile.x, c.tile.y, now, dHp, dMaxHp, dHot, dHasFood))
                    {
                        skippedHot = true;
                        continue;
                    }
                }
                pick = c; pickDist2 = d2;
                break;
            }
        }
        if (pick == null)
        {
            if (skippedHot)
                st.BackoffUntil = now + DebtStaleBackoff;
            else
            {
                bool anyUntold = false;
                foreach (var it in d.Items)
                {
                    float dx = it.X - me.x, dy = it.Y - me.z;
                    if (dx * dx + dy * dy >= minSq && !it.Told) { anyUntold = true; break; }
                }
                if (anyUntold || AIShare.AvailWallBag(server, player).Count > 0)
                    st.BackoffUntil = now + 2f;
            }
            st.Ready = false; st.ReadyFrame = -1;
            return false;
        }
        RecordScriptDecision(now, prepared, o, cands);
        st.Pick = pick;
        st.Rev = Revision;
        st.BackoffUntil = 0f;
        AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule=DF-빚메우기 pick={pick.key} dist={(int)Math.Round(Math.Sqrt(pickDist2))}");
        return true;
    }

    private static void ApplyDebtPick(World server, Entity player, float now)
    {
        if (!_debtPicks.TryGetValue(MbWho, out var st) || st.Pick == null) return;
        var c = st.Pick; int rev = st.Rev; st.Pick = null;
        if (rev != Revision || StepScriptBlockedByCombat || S._needEmergency || AITestControl.Held) return;
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        if (cur != null) return;
        if (HasActiveDangerAtLive(server, player, c.tile.x, c.tile.y, now))
        {
            st.BackoffUntil = now + DebtStaleBackoff; st.Ready = false; st.ReadyFrame = -1;
            AIPlayerSpikeMod.Log($"SCRIPT DF-빚메우기 skip({c.key}): 활성 위험 구역");
            return;
        }
        string stale = AIActions.Stale(server, player, c);
        if (stale != null)
        {
            st.BackoffUntil = now + DebtStaleBackoff; st.Ready = false; st.ReadyFrame = -1;
            AIPlayerSpikeMod.Log($"SCRIPT DF-빚메우기 stale({c.key}): {stale}");
            _needCall = true; _needReason = "놓인 벽 빚 메우기 재확인";
            return;
        }
        Apply(server, player, now, c);
    }

    // A debt-only wake can expire during preparation. Return to rest before asking the no-goal area.
    private static bool StepScriptPickSafe(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        if (TryPickBaseFill(server, player, now, prepared, o, cands)) return true;
        bool running = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running;
        if (IdleHold(running))
        {
            _needCall = false;
            S.AskedExecutionRevision = S.ExecutionRevision;
            return true;
        }
        var owner = StepScriptOwner();
        if (owner == null) return false;
        return owner.PickSafe(server, player, now, prepared, o, cands);
    }

    internal static void ReadLiveDangerInput(World server, Entity player, out int hp, out int maxHp, out float hotLeft, out bool hasHealFood)
    {
        ReadLiveDangerFoods(server, player, out hp, out maxHp, out _, out hotLeft, out hasHealFood);
    }

    internal static List<CombatFood> ReadLiveDangerFoods(World server, Entity player, out int hp, out int maxHp,
        out int hotPending, out float hotLeft, out bool hasHealFood)
    {
        hp = 1; maxHp = 1; hotPending = 0; hotLeft = 0f; hasHealFood = false;
        try
        {
            var em = server.EntityManager;
            if (em.Exists(player) && em.HasComponent<HealthCD>(player))
            {
                var h = em.GetComponentData<HealthCD>(player);
                hp = h.health;
                maxHp = AIExperience.MaxHp(em, player, h);
            }
            ReadHotAndFoods(server, player, maxHp, out var foods, out hotPending, out hotLeft, out hasHealFood);
            return foods;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("step script: live danger input read failed", e); return null; }
    }

    private static void ReadHotAndFoods(World server, Entity player, int maxHp, out List<CombatFood> foods, out int hotPending, out float hotLeft, out bool hasHealFood)
    {
        foods = null; hotPending = 0; hotLeft = 0f; hasHealFood = false;
        float eff = AICombatArms.HealEffectiveness(server, player);
        foods = AICombatArms.Foods(server, player, maxHp, eff);
        for (int i = 0; i < foods.Count; i++) if (!foods[i].Medicine && foods[i].Heal > 0) { hasHealFood = true; break; }
        var running = new List<(string, int, float)>();
        foreach (var c in AIItems.RunningConditions(server, player)) running.Add((c.id.ToString(), c.value, c.left));
        hotPending = StepHealRule.PendingHeal(running, maxHp, eff, out hotLeft);
    }

    internal static bool HasActiveDangerAtLive(World server, Entity player, float x, float y, float now)
        => TryActiveDangerSpotLive(server, player, x, y, now, out _, out _, out _);

    internal static bool TryActiveDangerSpotLive(World server, Entity player, float x, float y, float now, out float sx, out float sy, out float sr,
        bool exemptNearDest = false, float allyX = 0f, float allyY = 0f)
    {
        sx = 0f; sy = 0f; sr = 0f;
        if (!AIWayLayer.Memory.HasFledSpots) return false;
        ReadLiveDangerInput(server, player, out int hp, out int maxHp, out float hotLeft, out bool hasHealFood);
        return AIWayLayer.Memory.TryActiveDangerSpotAt(x, y, now, hp, maxHp, hotLeft, hasHealFood, out sx, out sy, out sr, exemptNearDest, allyX, allyY);
    }

    private static void StopSkillForDangerWait(World server, Entity player, float now)
    {
        var cur = AIBody.Current;
        if (cur == null || cur.Status != SkillStatus.Running) return;
        string k = cur.Key ?? "";
        if (k.StartsWith("away:", StringComparison.Ordinal) || k.StartsWith("eat:", StringComparison.Ordinal)) return;
        _applying = true;
        try { AIBody.Stop(server, player, now, "위험 구역 대기: 작업 중단", hard: false); }
        finally { _applying = false; }
    }

    private sealed class DangerWaitState
    {
        public int SpotId = -1;
        public int GoalRev = -1;
        public float Since = -1f;
        public float LastSeenAt = -1f;
        public readonly Dictionary<int, int> ReportedSpotGoalRev = new Dictionary<int, int>();
    }
    private static readonly Dictionary<string, DangerWaitState> _dangerWaits = new Dictionary<string, DangerWaitState>(StringComparer.Ordinal);
    private const float DangerWaitReportSeconds = 15f;
    private const float DangerWaitGapResetSeconds = 4f;

    private static bool IsDangerWaitReported(int spotId)
        => spotId >= 0 && !string.IsNullOrEmpty(MbWho) && _dangerWaits.TryGetValue(MbWho, out var dw)
            && dw.ReportedSpotGoalRev.TryGetValue(spotId, out int rev) && rev == GoalRevision;

    private static void MarkDangerWaitReported(int spotId)
    {
        string who = MbWho;
        if (string.IsNullOrEmpty(who) || spotId < 0) return;
        if (!_dangerWaits.TryGetValue(who, out var dw)) _dangerWaits[who] = dw = new DangerWaitState();
        dw.ReportedSpotGoalRev[spotId] = GoalRevision;
    }

    private static void NoteDangerWaitReport(World server, Entity player, string ownerName, int ownerGoalRev, string rule, int spotId, bool transientWait, float now)
    {
        string who = MbWho;
        if (string.IsNullOrEmpty(who)) return;
        if (!_dangerWaits.TryGetValue(who, out var dw)) _dangerWaits[who] = dw = new DangerWaitState();
        if (dw.ReportedSpotGoalRev.Count > 0)
        {
            List<int> dead = null;
            foreach (int id in dw.ReportedSpotGoalRev.Keys)
            {
                if (!AIWayLayer.Memory.IsDangerSpotLive(who, id))
                {
                    if (dead == null) dead = new List<int>();
                    dead.Add(id);
                }
            }
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) dw.ReportedSpotGoalRev.Remove(dead[i]);
        }
        if (ownerGoalRev != GoalRevision || transientWait || rule != StepScriptState.RuleDangerWait || spotId < 0)
        {
            dw.SpotId = -1;
            dw.GoalRev = -1;
            dw.Since = -1f;
            dw.LastSeenAt = -1f;
            return;
        }
        if (dw.SpotId != spotId || dw.GoalRev != GoalRevision || (dw.LastSeenAt >= 0f && now - dw.LastSeenAt > DangerWaitGapResetSeconds))
        {
            dw.SpotId = spotId;
            dw.GoalRev = GoalRevision;
            dw.Since = now;
        }
        dw.LastSeenAt = now;
        if (dw.Since < 0f || now - dw.Since < DangerWaitReportSeconds) return;
        if (IsDangerWaitReported(spotId)) return;
        ReadLiveDangerInput(server, player, out int hp, out int maxHp, out float hotLeft, out bool hasHealFood);
        if ((Goal.kind == GoalKind.Follow && !MoveDangerActive(server, player, spotId, now))
            || !AIWayLayer.Memory.TryActiveDangerSpotForReport(who, spotId, now, hp, maxHp, hotLeft, hasHealFood, out float sx, out float sy, out float deferLeftSec))
        {
            dw.SpotId = -1;
            dw.GoalRev = -1;
            dw.Since = -1f;
            dw.LastSeenAt = -1f;
            return;
        }
        MarkDangerWaitReported(spotId);
        string cause = deferLeftSec > 0f ? $"회피 남은 시간 약 {deferLeftSec:F0}초" : "체력 회복 문 닫힘";
        string text = $"위험 구역(({sx:F0},{sy:F0}) 근처, {cause}) 때문에 안전거리 대기 {now - dw.Since:F0}초째 — 현재 목표({Goal.Text}) 진행 보류";
        var ev = EventRecord.ExecObserved(text, GoalRevision);
        if (Goal.IsReal && ownerName != "none")
            AIPlanner.RequestReplan(server, player, ev, aboutGoal: true);
        else
            AIPlanner.AddEventRecord(ev);
    }

    private static int2? EntityTile(World server, Entity e)
    {
        if (e == Entity.Null) return null;
        try
        {
            var em = server.EntityManager;
            if (em.Exists(e) && em.HasComponent<LocalTransform>(e))
            {
                var p = em.GetComponentData<LocalTransform>(e).Position;
                return new int2((int)Math.Round(p.x), (int)Math.Round(p.z));
            }
        }
        catch { }
        return null;
    }

    private static int2? CandidateDangerTile(World server, AICandidate c)
    {
        if (c == null) return null;
        if (c.hasTile) return c.tile;
        if (c.inventory != null)
        {
            if (c.inventory.mode == "give" && c.inventory.recipient != Entity.Null)
                return EntityTile(server, c.inventory.recipient);
            if (c.inventory.errandChest != 0 || (c.inventory.mode != null && c.inventory.mode.StartsWith("errand_", StringComparison.Ordinal)))
                return c.inventory.errandTile;
        }
        if (c.entity != Entity.Null) return EntityTile(server, c.entity);
        return null;
    }

    private static int2? RunningWalkTarget(World server, List<AICandidate> cands)
    {
        if (AIBody.Current is TravelSkill travel && travel.Status == SkillStatus.Running && travel.ActiveNavTarget.HasValue)
            return travel.ActiveNavTarget;
        if (cands != null)
            for (int i = 0; i < cands.Count; i++)
                if (cands[i] != null && cands[i].kind == "continue")
                {
                    var ct = CandidateDangerTile(server, cands[i]);
                    if (ct.HasValue) return ct;
                }
        var cur = AIBody.Current;
        if (cur == null || cur.Status != SkillStatus.Running || string.IsNullOrEmpty(cur.Key)) return null;
        if (MoveRunState.TryParseDestFarTile(cur.Key, out int farX, out int farY)) return new int2(farX, farY);
        var place = WayNotes.PlaceOfKey(cur is AIGatherSkill group && group.NowKey != "" ? group.NowKey : cur.Key);   // a gather group: the member worked on now
        if (place.Kind == WayPlaceKind.Tile) return new int2(place.X, place.Y);
        if (WayNotes.ErrandChestTile(cur.Key, out int ex, out int ey)) return new int2(ex, ey);
        if (cands != null && cur.Key.StartsWith("inventory:give:", StringComparison.Ordinal))
        {
            for (int i = 0; i < cands.Count; i++)
                if (cands[i]?.inventory != null && cands[i].inventory.mode == "give" && cands[i].inventory.recipient != Entity.Null)
                {
                    var rt = EntityTile(server, cands[i].inventory.recipient);
                    if (rt.HasValue) return rt;
                }
        }
        return null;
    }

    private static bool TryLiveBodyPos(World server, Entity player, AIObservation o, out float3 pos)
    {
        if (server != null && server.IsCreated && player != Entity.Null && server.EntityManager.Exists(player) && server.EntityManager.HasComponent<LocalTransform>(player))
        {
            pos = AIBody.Pos(server, player);
            return true;
        }
        if (o != null) { pos = o.pos; return true; }
        pos = float3.zero;
        return false;
    }

    private static List<int2> RunningPlannedRoute(World server, Entity player, AIObservation o, AISkill cur)
    {
        if (cur is TravelSkill travel && travel.ActiveNavPath != null && TryLiveBodyPos(server, player, o, out var travelPos))
            return MoveRunState.RemainingRoute(travel.ActiveNavPath, AIEdge.StandTile(server, travelPos));
        if (cur is TunnelSkill far && far.HasFarRoute) return far.FarRouteLeft();
        if (cur is TunnelSkill tw && !tw.IsFastWalk && tw.PlanNow is TunnelPlan wp && wp.path != null && wp.path.Count >= 2
            && TryLiveBodyPos(server, player, o, out float3 pos))
            return MoveRunState.RemainingRoute(wp.path, AIEdge.StandTile(server, pos));
        if (cur is BreakSkill bk && bk.IsGrave) return bk.ActiveWalkRoute;
        return null;
    }

    // Record the observation used by a script decision before its pick is queued for the next tick.
    private static float RecordScriptDecision(float now, Preparation prepared, AIObservation o, List<AICandidate> cands, string partialReason = null)
    {
        S.AskedExecutionRevision = S.ExecutionRevision;
        float prepMs = (float)prepared.Work.Elapsed.TotalMilliseconds;
        S.PrepMs.Add(prepMs); while (S.PrepMs.Count > 2000) S.PrepMs.RemoveAt(0);
        _reqId++;
        S.PrepRestarts = 0;
        _reqRev = Revision; _reqTrigger = prepared.Trigger; S._reqEmergency = prepared.Emergency;
        AIExpedition.LowerSent(cands);
        _lastCallStart = now; _treeStepNext = false;
        _needCall = prepared.IssueSeq != S._issueSeq || prepared.NeedReason != _needReason || prepared.KeptChanges != 0;
        if (partialReason != null) { _needCall = true; _needReason = partialReason; }
        _hpAtLastCall = o.health;
        foreach (var e in o.enemies) _seenEnemies.Add(e.entity);
        _callEnemies.Clear();
        foreach (var e in o.enemies) if (e.dist <= Settings().combatRange && !AIEdge.LastAssessedCannotCome(e.entity)) _callEnemies[e.entity] = e.id;
        return prepMs;
    }

    private static void StepScriptApply(World server, Entity player, float now)
    {
        using var prof = AIFrameProf.D("brain", "script.apply");
        if (AIDetonate.Waiting) return;   // 폭발 벽 2차 2-5 (F3): no pick of the look before the blast is applied while the brain waits
        ApplyDebtPick(server, player, now);
        foreach (var a in _stepAreas) if (a.Apply != null) a.Apply(server, player, now);
        var owner = StepScriptOwner();
        if (owner != null && owner.LastRule != null)
        {
            if (owner.Name == "move" && _msRuns.TryGetValue(MbWho, out var msr) && msr.PendingContDetourSwitch)
            {
                msr.PendingContDetourSwitch = false;
                return;
            }
            int ownerRev = owner.GoalRev != null ? owner.GoalRev() : GoalRevision;
            int spotId = owner.LastDangerSpotId != null ? owner.LastDangerSpotId() : -1;
            bool transientWait = owner.LastDangerWaitTransient != null && owner.LastDangerWaitTransient();
            NoteDangerWaitReport(server, player, owner.Name, ownerRev, owner.LastRule(), spotId, transientWait, now);
        }
    }

    private static void StepScriptFrame(World server, Entity player, float now, bool running)
    {
        using var prof = AIFrameProf.D("brain", "script.frame");
        var ds = DebtStateOf(MbWho); ds.Server = server; ds.Player = player;
        if (!running && !_needCall && S.Preparation == null && DebtWorkReady())
        { _needCall = true; _needReason = "놓인 벽 빚 메우기"; }
        // (호스트 문 모든 걸음: the host door look moved to AIBody.Tick — every body frame, any goal, AIBrain.HostDoorFrame)
        foreach (var a in _stepAreas) if (a.Frame != null) a.Frame(server, player, now, running);
    }

    private static bool StepScriptBlockedByCombat => AICombatChoices.On || S._inCombat;

    private static void ClearUnappliedCommit(StepScriptState st, AICandidate pick, bool pending = true)
    {
        if (st == null) return;
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        // A pick can fail before posting a candidate. The live skill still owns its matching commit.
        if (cur == null || cur.Key != st.CommitRunKey || (pending && pick?.kind != "continue"))
        {
            if (pick?.kind == "eat") st.RollbackUnappliedEat(pick.key);
            if (st is MoveScriptState ms) ms.RollbackUnappliedExitPick(pick != null ? MoveRunState.ExKeyOf(pick.kind ?? "", pick.key ?? "", pick.tile.x, pick.tile.y) : null);
            st.ClearCommit();
        }
    }

    private static void StepScriptRollbackHeldEat(AICandidate c)
    {
        if (c == null || c.kind != "eat") return;
        string key = c.key;
        if (S._heldReflexPreempt)
        {
            if (_csRuns.TryGetValue(MbWho, out var cr)) cr.ReflexSt?.RollbackUnappliedEat(key);
            return;
        }
        if (S._heldFromNone)
        {
            if (_nsRuns.TryGetValue(MbWho, out var nr)) nr.St?.RollbackUnappliedEat(key);
            return;
        }
        switch (S._heldOwner)
        {
            case "gather": if (_gsRuns.TryGetValue(MbWho, out var g)) g.St?.RollbackUnappliedEat(key); break;
            case "craft": if (_csRuns.TryGetValue(MbWho, out var cs)) cs.St?.RollbackUnappliedEat(key); break;
            case "move": if (_msRuns.TryGetValue(MbWho, out var m)) m.St?.RollbackUnappliedEat(key); break;
            case "farm": if (_fsRuns.TryGetValue(MbWho, out var f)) f.St?.RollbackUnappliedEat(key); break;
            case "maintenance": if (_mtsRuns.TryGetValue(MbWho, out var mt)) mt.St?.RollbackUnappliedEat(key); break;
            case "none": if (_nsRuns.TryGetValue(MbWho, out var n)) n.St?.RollbackUnappliedEat(key); break;
        }
    }

    private static void StepScriptRollbackHeldExitPick(string owner, AICandidate c = null)
    {
        string exKey = c != null ? MoveRunState.ExKeyOf(c.kind ?? "", c.key ?? "", c.tile.x, c.tile.y) : null;
        switch (owner)
        {
            case "gather": if (_gsRuns.TryGetValue(MbWho, out var g)) g.St?.RollbackUnappliedExitPick(exKey); break;
            case "move": if (_msRuns.TryGetValue(MbWho, out var m)) m.St?.RollbackUnappliedExitPick(exKey); break;
        }
    }

    private static void StepScriptConfirmHeldExitPick(string owner, AICandidate c = null)
    {
        string exKey = c != null ? MoveRunState.ExKeyOf(c.kind ?? "", c.key ?? "", c.tile.x, c.tile.y) : null;
        switch (owner)
        {
            case "gather": if (_gsRuns.TryGetValue(MbWho, out var g)) g.St?.ConfirmExitPickApplied(exKey); break;
            case "move": if (_msRuns.TryGetValue(MbWho, out var m)) m.St?.ConfirmExitPickApplied(exKey); break;
        }
    }

    internal static void StepScriptDropPicks(string why)
    {
        if (_debtPicks.TryGetValue(MbWho, out var ds) && ds.Pick != null) { ds.Pick = null; AIPlayerSpikeMod.Log($"SCRIPT DF-빚메우기 pick dropped ({why})"); }
        foreach (var a in _stepAreas) if (a.DropPick != null) a.DropPick(why);
    }

    internal static bool StepScriptHasPendingPick()
    {
        if (_debtPicks.TryGetValue(MbWho, out var ds) && ds.Pick != null) return true;
        foreach (var a in _stepAreas) if (a.HasPendingPick != null && a.HasPendingPick()) return true;
        return false;
    }

    private static bool StepScriptHasSafetyPick()
    {
        foreach (var a in _stepAreas) if (a.HasSafetyPick != null && a.HasSafetyPick()) return true;
        return false;
    }

    private static void StepScriptEnded(AISkill s, float now)
    {
        foreach (var a in _stepAreas) if (a.Ended != null) a.Ended(s, now);
    }

    private static StepArea StepScriptOwner()
    {
        foreach (var a in _stepAreas) if (a.InCharge()) return a;
        return null;
    }

    private static bool StepScriptInCharge() => StepScriptOwner() != null || DebtWorkReady();

    // a running action is looked at again: the first area that keeps its heartbeat in the brain loop now (null: none);
    // the loop reads its HeartbeatSeconds and HeartbeatWhy
    private static StepArea StepScriptHeartbeat()
    {
        foreach (var a in _stepAreas) if (a.Heartbeat != null && a.Heartbeat()) return a;
        return null;
    }

    // the goal's targets all stay direct in the Compose call that follows (read by that call only)
    private static bool StepScriptKeepGoalDirect()
    {
        foreach (var a in _stepAreas) if (a.KeepGoalDirect != null && a.KeepGoalDirect()) return true;
        return false;
    }

    // Area-owned rows loaded right after InventoryChoiceSurface.
    private static void StepScriptLoad(World server, Entity player, AIObservation o, CandBuild b, List<AICandidate> candidates)
    {
        foreach (var a in _stepAreas) if (a.Load != null) a.Load(server, player, o, b, candidates);
    }

    private static bool StepScriptSuppressAfterBuildCheck()
    {
        foreach (var a in _stepAreas) if (a.SuppressAfterBuildCheck != null && a.SuppressAfterBuildCheck()) return true;
        return false;
    }

    // 체력 먹기 (2026-11-25, the user's decision; Core/AIStepScript.cs StepHealRule): what R3 reads of a build — each healing eat
    // row's full heal (the combat script's numbers: AICombatArms.Foods = AICombatDecide.FoodHeal over the food's consumed
    // conditions, cooked dishes included; 0 when its conditions cannot be read — then only the emergency eats it) and the heal
    // still coming from a heal over time running on me. Read only when the build has an eat choice (the two reads cost
    // a bag walk and two queries). The eat row's key is the candidate's (eat:<id>); its item and variation are the candidate's.
    // 배고픔 먹기 순서 (2026-11-25; StepFeedRule, 검수 고침): what R4 / R3 read of each eat row — the hunger one eat fills
    // (AIFood.HungerAdd, cooked dishes by their ingredients), the size of its other effects and whether eating it heals / lowers
    // health (StepFeedRule.Effects over the conditions eating it gives — AICombatArms.GameConds: raw or cooked, as the game
    // makes them), and whether it is a medicine (StepHealRule.IsMedicine: never the step scripts' to eat).
    // 재검수 N3: the conditions table's isPermanent (ConditionInfo.isPermanent — GiantMushroomBuff, AmberLarvaBuff … are permanent
    // without the name ending), read once per condition; the name ending stays a yes
    static readonly Dictionary<string, bool> _condPermanent = new Dictionary<string, bool>(StringComparer.Ordinal);
    static bool ConditionPermanent(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        if (_condPermanent.TryGetValue(id, out bool b)) return b;
        bool r = id.EndsWith("Permanent", StringComparison.Ordinal);
        try { if (Enum.TryParse(id, out ConditionID cid)) { var t = ConditionsTable.GetTable(); if (t != null) r = r || t.GetConditionInfo(cid).isPermanent; } }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"step script: the conditions table's permanent flag of {id} failed", e); }
        _condPermanent[id] = r;
        return r;
    }
    private static void StepFoodFill(World server, Entity player, AIObservation o, List<AICandidate> cands, IEnumerable<StepRow> rows, StepFacts f, Action<bool> beforeDangerMark = null)
    {
        f.RecoveryWait = AIWayLayer.Memory.RecoveryWait;
        bool any = false;
        foreach (var r in rows) if (r.Kind == "eat") { any = true; break; }
        bool needHotOrFood = any || f.RecoveryWait || AIWayLayer.Memory.HasFledSpots;
        if (any)
        {
            var byKey = new Dictionary<string, AICandidate>(StringComparer.Ordinal);
            foreach (var c in cands) if (c.kind == "eat" && c.key != null && !byKey.ContainsKey(c.key)) byKey[c.key] = c;
            try
            {
                foreach (var r in rows)
                {
                    if (r.Kind != "eat" || !byKey.TryGetValue(r.Key ?? "", out var c) || c.itemId == ObjectID.None) continue;
                    r.HungerAdd = AIFood.HungerAdd(server, c.itemId, c.itemVariation);
                    r.Medicine = StepHealRule.IsMedicine(c.itemId.ToString());
                    var conds = AICombatArms.GameConds(server, player, c.itemId, c.itemVariation, out _);
                    if (conds == null) continue;   // not readable: its effects stay unknown (-1)
                    StepFeedRule.Effects(conds, out int sec, out int sum, out bool heals, out bool hurts, ConditionPermanent);
                    r.EffectSeconds = sec; r.EffectSum = sum; r.Hurts = hurts;
                    if (heals) r.Heal = true;
                    r.Medicine = StepHealRule.IsMedicine(c.itemId.ToString(), heals, r.HungerAdd);
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("step script: the foods' effect facts failed (R4 eats in the build's order)", e); }
            try
            {
                ReadHotAndFoods(server, player, o.maxHealth, out var foods, out int pending, out float left, out bool hasHealFood);
                f.HasHealFood = hasHealFood;
                foreach (var r in rows)
                {
                    if (r.Kind != "eat" || !byKey.TryGetValue(r.Key ?? "", out var c)) continue;
                    string id = c.itemId.ToString();
                    // a cooked dish's heal is in its cooked conditions, which the row's heal word (AIItems.HealInfo: the raw
                    // conditionData) does not see: the full heal says it heals
                    foreach (var x in foods) if (x.Id == id && x.Variation == c.itemVariation) { r.Heal = true; r.HealHp = x.Heal; r.HealsOverTime = x.HealsOverTime; break; }
                }
                f.HotPending = pending;
                f.HotLeft = left;
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("step script: the healing foods' heal failed (R3 eats only in the emergency)", e); }
        }
        else if (needHotOrFood)
        {
            try
            {
                ReadHotAndFoods(server, player, o.maxHealth, out _, out int pending, out float left, out bool hasHealFood);
                f.HasHealFood = hasHealFood;
                f.HotPending = pending;
                f.HotLeft = left;
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("step script: hot/food read failed", e); }
        }
        f.DotPending = Math.Max(AIVitals.BurnDotNow, AIVitals.MaxActiveDotValue(server.EntityManager, player));
        f.HurtRecent = AIVitals.HurtRecently(AIBaseGuard.HurtSeconds, f.Now) || RecentHurtNow(f.Now);
        f.LastAteAgo = AIVitals.LastAteAgo(f.Now);
        f.LastInstantPotionAteAgo = AIVitals.LastInstantPotionAteAgo(f.Now);
        f.PotionCooldownLeft = 0f;
        if (any)
        {
            bool hasInstantMed = false;
            foreach (var r in rows)
                if (r.Kind == "eat" && r.Medicine && !r.HealsOverTime && r.Heal) { hasInstantMed = true; break; }
            if (hasInstantMed)
            {
                try { f.PotionCooldownLeft = AIVitals.HealingPotionCooldownLeft(server, player); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("step script: healing potion cooldown read failed", e); f.PotionCooldownLeft = 0f; }
            }
        }
        var runningDest = RunningWalkTarget(server, cands);
        TryLiveBodyPos(server, player, o, out float3 livePos);
        if (f is MoveRunFacts && (f.RunningKey ?? "").StartsWith("travel:", StringComparison.Ordinal))
            foreach (var row in rows)
                if (row is MoveRow moving && moving.Kind == "continue")
                {
                    moving.X = runningDest.HasValue ? runningDest.Value.x : livePos.x;
                    moving.Y = runningDest.HasValue ? runningDest.Value.y : livePos.z;
                }
        bool? gateNow = null;
        if (AIWayLayer.Memory.HasFledSpots)
        {
            gateNow = AIWayLayer.Memory.EvalGateFor(rows, f);
            beforeDangerMark?.Invoke(gateNow.Value);
        }
        var moveFacts = f as MoveRunFacts;
        var policy = moveFacts == null ? AIWayLayer.Memory.ResolveGoalFledPolicy(server, player, Goal.kind, DestApproachOn) : default;
        AIWayLayer.Memory.MarkDangerRows(livePos.x, livePos.z, f.Now, f, cands, rows, exemptGoal: !(moveFacts?.AvoidFled ?? policy.avoidFled),
            runningDest: runningDest, candTile: c => CandidateDangerTile(server, c), gateNowOverride: gateNow,
            exemptNearDest: moveFacts?.ExemptNearDest ?? policy.exemptNearDest,
            allyX: moveFacts?.HostX ?? policy.allyX, allyY: moveFacts?.HostY ?? policy.allyY);
        MarkUnguardedRangedDangerRows(server, player, f.Now, f, cands, rows, exemptGoal: Goal.kind == GoalKind.Hunt, runningDest: runningDest, candTile: c => CandidateDangerTile(server, c));
    }

    private static void ReadMoveTacticHealCounts(World server, Entity player, int maxHp, out int potions, out int healFoods)
    {
        potions = 0;
        healFoods = 0;
        if (server == null || !server.IsCreated || !server.EntityManager.Exists(player)) return;
        try
        {
            float eff = AICombatArms.HealEffectiveness(server, player);
            var foods = AICombatArms.Foods(server, player, Math.Max(1, maxHp), eff);
            if (foods == null) return;
            potions = AICombatBoss.CountInstantHealPotions(foods);
            for (int i = 0; i < foods.Count; i++)
            {
                var cf = foods[i];
                if (cf.Amount <= 0 || cf.Heal <= 0) continue;
                if (!AICombatBoss.IsInstantHealPotion(in cf))
                    healFoods += cf.Amount;
            }
        }
        catch { }
    }
}
