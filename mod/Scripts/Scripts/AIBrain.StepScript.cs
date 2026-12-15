// AIBrain — one area picks at the end of preparation. The next tick rechecks its pick before applying it.
// Every area receives frame, end and cancellation hooks, even when ownership has changed.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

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
            InCharge = () => CraftScriptInCharge || IdleInCharge || TidyWaitInCharge,   // 실기 6 K9: the idle work decides too   // 안 쓰는 물건 정리 X2 ⑥ (false off)
            SuppressAfterBuildCheck = () => (CraftScriptInCharge && Goal.kind == GoalKind.Cook
                && _csRuns.TryGetValue(MbWho, out var c) && c.Pending && c.Decision != null && !c.Decision.Blocked)
                || (CraftScriptInCharge && (Goal.kind == GoalKind.Sleep || Goal.kind == GoalKind.Look || Goal.kind == GoalKind.SortChest)),
            HasPendingPick = () => _csRuns.TryGetValue(MbWho, out var c) && (c.Pending || c.Pick != null),
            HasSafetyPick = () => _csRuns.TryGetValue(MbWho, out var c) && c.Pending && IsSafetyPick(c.Pick),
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
            SuppressAfterBuildCheck = () => Goal.kind == GoalKind.Follow,
            HasPendingPick = () => _msRuns.TryGetValue(MbWho, out var m) && (m.Pending || m.Pick != null),
            HasSafetyPick = () => _msRuns.TryGetValue(MbWho, out var m) && m.Pending && IsSafetyPick(m.Pick),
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
        },
        new StepArea
        {
            Name = "none",
            PickSafe = NoneScriptPickSafe, Apply = NoneScriptApply, Frame = NoneScriptFrame, Ended = NoneScriptEnded,
            DropPick = NoneScriptDropPick,
            InCharge = () => NoneIssueInCharge,
            HasPendingPick = () => _nsRuns.TryGetValue(MbWho, out var n) && (n.Pending || n.Pick != null),
            HasSafetyPick = () => _nsRuns.TryGetValue(MbWho, out var n) && n.Pending && IsSafetyPick(n.Pick),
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
        if (cands != null)
        {
            foreach (var c in cands)
            {
                if (!IsDebtCandidate(c)) continue;
                float dx = c.tile.x - me.x, dy = c.tile.y - me.z;
                float d2 = dx * dx + dy * dy;
                if (d2 < minSq || d2 > maxSq) continue;
                pick = c; pickDist2 = d2;
                break;
            }
        }
        if (pick == null)
        {
            bool anyUntold = false;
            foreach (var it in d.Items)
            {
                float dx = it.X - me.x, dy = it.Y - me.z;
                if (dx * dx + dy * dy >= minSq && !it.Told) { anyUntold = true; break; }
            }
            if (anyUntold || AIShare.AvailWallBag(server, player).Count > 0)
                st.BackoffUntil = now + 2f;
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
        if (AIDetonate.Waiting) return;   // 폭발 벽 2차 2-5 (F3): no pick of the look before the blast is applied while the brain waits
        ApplyDebtPick(server, player, now);
        foreach (var a in _stepAreas) if (a.Apply != null) a.Apply(server, player, now);
    }

    private static void StepScriptFrame(World server, Entity player, float now, bool running)
    {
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
            st.ClearCommit();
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
    private static void StepFoodFill(World server, Entity player, AIObservation o, List<AICandidate> cands, IEnumerable<StepRow> rows, StepFacts f)
    {
        bool any = false;
        foreach (var r in rows) if (r.Kind == "eat") { any = true; break; }
        if (!any) return;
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
                r.Medicine = StepHealRule.IsMedicine(c.itemId.ToString(), heals, r.HungerAdd);   // 재검수 N2: a healing drink with no hunger too
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("step script: the foods' effect facts failed (R4 eats in the build's order)", e); }
        try
        {
            float eff = AICombatArms.HealEffectiveness(server, player);
            var foods = AICombatArms.Foods(server, player, o.maxHealth, eff);
            foreach (var r in rows)
            {
                if (r.Kind != "eat" || !byKey.TryGetValue(r.Key ?? "", out var c)) continue;
                string id = c.itemId.ToString();
                // a cooked dish's heal is in its cooked conditions, which the row's heal word (AIItems.HealInfo: the raw
                // conditionData) does not see: the full heal says it heals
                foreach (var x in foods) if (x.Id == id && x.Variation == c.itemVariation) { r.Heal = true; r.HealHp = x.Heal; r.HealsOverTime = x.HealsOverTime; break; }
            }
            any = false;
            foreach (var r in rows) if (r.Heal) { any = true; break; }
            if (!any) return;
            var running = new List<(string, int, float)>();
            foreach (var c in AIItems.RunningConditions(server, player)) running.Add((c.id.ToString(), c.value, c.left));
            f.HotPending = StepHealRule.PendingHeal(running, o.maxHealth, eff, out float left);
            f.HotLeft = left;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("step script: the healing foods' heal failed (R3 eats only in the emergency)", e); }
    }
}
