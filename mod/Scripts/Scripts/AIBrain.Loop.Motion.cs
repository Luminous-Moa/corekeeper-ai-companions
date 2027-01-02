// Script switches at motion boundaries and no-goal self-defence.
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static partial class AIBrain
{
    private sealed partial class State
    {
        public bool _sd;
        public float _sdStart;
        public float _sdLastThreat;
        public float _sdLastCheck;
        public int _sdEpisodes;
        public string _sdWhy = "";
        public AICandidate _held;
        public int _heldId, _heldRev;
        public float _heldAt;
        public string _heldOwner;
        public bool _heldIdle;
        public int Switches, SwitchBoundary, SwitchEmergency, SwitchMid, SwitchShort, SwitchIdle, Held, HeldDropped, ContinueChosen, Reversals;
        public readonly List<(string key, float t)> _left = new List<(string, float)>();
        public readonly List<(float t, string from, string how, string toKind)> _switches = new List<(float, string, string, string)>();
    }

    // Long actions wait for the running motion to reach a boundary unless the change is urgent.
    private const float MaxHoldSeconds = 2f;   // safety only: no motion of ours lasts longer (eating ~1.5 s)
    private static AICandidate _held { get => S._held; set => S._held = value; }
    private static int _heldId { get => S._heldId; set => S._heldId = value; }
    private static float _heldAt { get => S._heldAt; set => S._heldAt = value; }

    // A test command changed health. Move only an existing watch baseline.
    internal static void TestHpBaseline(int hp) { if (_hpAtLastCall > 0) _hpAtLastCall = hp; }

    private static bool IsEmergencyTrigger(string t) => AIOutcomes.EmergencyText(t);
    // refactor S2b: the flag decides; with the test switch, the sentence is compared (EMERGENCY-MISMATCH)
    private static bool EmergencyRule(string trigger, bool flag)
    {
        if (AITestSwitches.Test)
        {
            string mm = AIOutcomes.Mismatch("emergency", IsEmergencyTrigger(trigger), flag, $"trigger='{Trim(trigger, 80)}'");
            if (mm != null) AIPlayerSpikeMod.Log("EMERGENCY-MISMATCH " + mm);
        }
        return flag;
    }

    // Enemies within `r` tiles (light query: enemies only, no tiles/items/objects).
    private static List<(Entity e, ObjectID id, float d)> EnemiesWithin(World server, Entity player, float r)
    {
        var res = new List<(Entity, ObjectID, float)>();
        var em = server.EntityManager;
        float3 me = em.GetComponentData<LocalTransform>(player).Position;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.GetComponentData<HealthCD>(e).health <= 0) continue;
                float d = math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, me.xz);
                if (d > r) continue;
                if (!AIEnemyFilter.IsHostileEnemy(em, e, player)) continue;
                res.Add((e, em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None, d));
            }
        return res;
    }

    private static void ClearHeld()
    {
        _held = null;
        S._heldOwner = null;
        S._heldFromNone = S._heldReflexPreempt = S._heldIdle = false;
        S._heldNoneObsSeq = S._heldNoneRev = 0;
    }

    private static void DropHeld(string why)
    {
        if (_held == null) return;
        StepScriptRollbackHeldEat(_held);
        if (!S._heldFromNone && !S._heldReflexPreempt) StepScriptRollbackHeldExitPick(S._heldOwner, _held);
        FarmScriptClearPendingStartIf(_held);
        AIMoveTacticClient.ClearDetourDryDirectWalkPending(_held.key);
        HeldDropped++;
        AIPlayerSpikeMod.Log($"DECISION #{_heldId} held switch dropped ({why}): {Trim(Summary(_held), 60)}");
        ClearHeld();
    }

    private static AnswerOutcome ApplyOrHold(World server, Entity player, float now, AICandidate c, string head)
    {
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        bool shortKind = AIRunGate.IsShort(c.kind);
        var outc = AIRunGate.Decide(c.kind, c.key, c.run, cur != null, cur?.Run ?? 0, cur?.Key ?? "", AIMotion.AtBoundary, false);
        if (outc == AnswerOutcome.Hold && EmergencyRule(_reqTrigger, S._reqEmergency)) outc = AIRunGate.Decide(c.kind, c.key, c.run, cur != null, cur?.Run ?? 0, cur?.Key ?? "", AIMotion.AtBoundary, true);
        if (AIRunGate.HeldSurvives(outc))
        {
            AIPlayerSpikeMod.Log($"{head} DISCARD: {AIRunGate.ContinueStale(c.run, cur != null, cur?.Run ?? 0, c.key, cur?.Key ?? "")}");
            _needCall = true; _needReason = "이전 선택 버림(계속하라던 실행이 끝남)";
            return outc;
        }
        if (_held != null) DropHeld($"replaced by #{_reqId}");
        if (outc == AnswerOutcome.Continue)
        {
            ContinueChosen++;
            AIPlayerSpikeMod.Log($"{head} APPLY");
            Apply(server, player, now, c);
            return outc;
        }
        if (outc == AnswerOutcome.Hold)
        {
            _held = c; _heldId = _reqId; _heldAt = now; S._heldRev = _reqRev;
            S._heldOwner = StepScriptOwner()?.Name;
            S._heldIdle = IdleInCharge;
            Held++;
            AIPlayerSpikeMod.Log($"{head} HOLD until the motion boundary ({AIMotion.Mid})");
            return outc;
        }
        AIPlayerSpikeMod.Log($"{head} APPLY{(cur == null ? "" : shortKind && !AIMotion.AtBoundary && !S._reqEmergency ? $" (short action, at once: {AIMotion.Mid})" : S._reqEmergency ? $" (emergency: {_reqTrigger})" : " (at motion boundary)")}");
        Switch(server, player, now, c, cur == null ? "idle" : shortKind && !AIMotion.AtBoundary ? "short" : S._reqEmergency ? "emergency" : "boundary");
        return outc;
    }

    private static void TryApplyHeld(World server, Entity player, float now)
    {
        var c = _held;
        if (c == null || AIDetonate.Waiting) return;
        string stale = S._heldRev != Revision ? $"목표가 바뀜(rev {S._heldRev}→{Revision})"
            : StepScriptBlockedByCombat || S._heldOwner == null || S._heldOwner != StepScriptOwner()?.Name
                || S._heldIdle != IdleInCharge ? "스크립트 소유권 변경"
            : StaleReason(server, player, c, S._heldRev);
        if (stale != null)
        {
            DropHeld(stale);
            _needCall = true; _needReason = "기다리던 바꾸기 버림(" + stale + ")";
            return;
        }
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        string how = AIRunGate.HeldApplyNow(cur != null, AIMotion.AtBoundary, now - _heldAt, MaxHoldSeconds);
        if (how == null) return;
        bool fromNone = S._heldFromNone; int obsSeq = S._heldNoneObsSeq, hRev = S._heldNoneRev;
        bool reflexPreempt = S._heldReflexPreempt;
        bool idleWork = S._heldIdle;
        string heldOwner = S._heldOwner;
        ClearHeld();
        AIPlayerSpikeMod.Log($"DECISION #{_heldId} held switch APPLY ({how}) {now - _heldAt:F2}s after the pick: {Trim(Summary(c), 80)}");
        int prevRun = cur?.Run ?? 0;
        bool prevReflex = S._reflexStart;
        var nsRun = fromNone ? NsRun : null;
        bool prevReplacing = nsRun != null && nsRun.ReplacingSelf;
        if (reflexPreempt) S._reflexStart = true;
        if (nsRun != null) nsRun.ReplacingSelf = true;
        bool switched = false;
        try { Switch(server, player, now, c, how); switched = true; }
        finally
        {
            S._reflexStart = prevReflex;
            if (nsRun != null) nsRun.ReplacingSelf = prevReplacing;
            FarmScriptClearPendingStartIf(c);
            if (!fromNone && !reflexPreempt)
            {
                if (switched) StepScriptConfirmHeldExitPick(heldOwner, c);
                else StepScriptRollbackHeldExitPick(heldOwner, c);
            }
        }
        if (fromNone) OnNoneSkillApplied(c, prevRun, obsSeq, hRev, now);
        else if (reflexPreempt) OnIdleReflexSkillApplied(c, prevRun, obsSeq, hRev, now);
        else if (idleWork) ConfirmIdleSkillStarted(c, prevRun, obsSeq, hRev);
    }

    // Starts the chosen other action and counts the switch (how: boundary | emergency | idle | timeout | short).
    private static void Switch(World server, Entity player, float now, AICandidate c, string how)
    {
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        if (cur != null && c.kind != "continue" && c.key != cur.Key)
        {
            string cls = AIRunGate.SwitchClass(how, AIMotion.AtBoundary);
            bool mid = cls == "mid";
            Switches++;
            S._left.RemoveAll(x => now - x.t > 3f);
            bool back = S._left.Exists(x => x.key == c.key);
            if (back) S.Reversals++;
            S._left.Add((cur.Key, now));
            if (cls == "emergency") SwitchEmergency++; else if (cls == "short") SwitchShort++; else if (mid) SwitchMid++; else SwitchBoundary++;
            S._switches.Add((now, cur.Name, how, c.kind));
            while (S._switches.Count > 0 && now - S._switches[0].t > 20f) S._switches.RemoveAt(0);
            AIPlayerSpikeMod.Log($"SWITCH {cur.Name}({cur.Key}, ran {now - cur.StartTime:F2}s) -> {c.kind}({c.key}) at {how}{(back ? " REVERSAL (back to an action left < 3 s ago)" : "")}{(mid ? " MID-MOTION: " + AIMotion.Mid : cls == "short" && !AIMotion.AtBoundary ? " (short action at once by design: " + AIMotion.Mid + ")" : "")}; swing left {AIMotion.SwingLeft:F2}s");
        }
        else if (cur == null) SwitchIdle++;
        Apply(server, player, now, c);
        // the move rules' retreat outside a fight, once it runs: at once or after the hold for the motion's boundary
        if (MoveScriptInCharge && (c.kind == "retreat" || c.kind == "away") && AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running && StepScriptState.IsRetreatKey(AIBody.Current.Key))
        {
            try { AIFarExplore.NoteRetreat(server, player, now); }
            catch (System.Exception e) { AIPlayerSpikeMod.LogError("far exploration: retreat note failed", e); }
        }
    }

    // ------------------------------------------------------------------ self-defence (no goal)

    internal static bool _sd { get => S._sd; set => S._sd = value; }
    private static float _sdStart { get => S._sdStart; set => S._sdStart = value; }
    internal static float _sdLastThreat { get => S._sdLastThreat; set => S._sdLastThreat = value; }
    internal static int _sdEpisodes { get => S._sdEpisodes; set => S._sdEpisodes = value; }
    private static string _sdWhy { get => S._sdWhy; set => S._sdWhy = value; }

    private static bool SelfDefence(World server, Entity player, float now)
    {
        if (StepScriptBlockedByCombat) return _sd;
        if (now - S._sdLastCheck < 0.5f) return _sd;
        if (AITestControl.Held) return _sd;   // TEST ONLY /ai hold: no episode start or end (no call mark, no soft stop of a body action)
        S._sdLastCheck = now;
        var em = server.EntityManager;
        int hp = em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : 1;
        if (hp <= 0) return _sd;   // down: keep the episode state; the normal loop pauses while down
        var o = AIObservation.Take(server, player, false);
        // 코어-안전지대 단계 3 / combat entry 2026-11-09: a threat is an enemy within range that noticed this AI (targets it with
        // a known way or a hit across, or could be the one hitting it: AIBaseGuard.IsCombatThreat); one behind walls or a
        // closed door, or one that has not noticed the AI, neither starts nor keeps the episode (단계 1 M4c: 287 calls in
        // 100 s against an enemy behind a fence). The episode rule is AIBaseGuard.DefenceStep (its hurt rule unchanged).
        var near = o.enemies.Find(e => AIEdge.ObserveThreat(server, player, e.entity, e.id, e.pos, e.dist, Settings().combatRange));
        bool hurt = AIVitals.HurtRecently(AIBaseGuard.HurtSeconds, now);   // 단계 3 recheck R1: a lower max health (hunger) is no hit
        if (near == null && !_sd) hurt = false;
        if (hurt && CombatScriptSuppressesHurt(now)) hurt = false;
        bool on = _sd; float lastThreat = _sdLastThreat;
        // 전투 선택지정비 agreement 4: the combat mode ended on "모두 처치" during this episode → the episode ends with it (no 3 s)
        float sdQuiet = _sd && AICombatChoices.AllKilledAt >= _sdStart && !AICombatChoices.On && near == null && !hurt ? 0f : 3f;
        var ev = AIBaseGuard.DefenceStep(ref on, ref lastThreat, near != null, hurt, now, sdQuiet);
        _sdLastThreat = lastThreat;
        if (ev == AIBaseGuard.DefenceEvent.None) return _sd;
        if (ev == AIBaseGuard.DefenceEvent.Started)
        {
            _sd = true; _sdStart = now; _sdEpisodes++;
            var sdFact = hurt ? new SelfDefenceFact(true, AIVitals.HpChange(1.5f, now), "", 0f) : new SelfDefenceFact(false, 0, near.id.ToString(), near.dist);
            _sdWhy = AIReportEvents.FormatSelfDefence(sdFact);
            Revision++;
            _needReason = "자기 방어: " + _sdWhy;
            WakeThreatIssue();
            ConsumeCombatIssue();
            _hpAtLastCall = -1;
            AIPlayerSpikeMod.Log($"SELF-DEFENCE #{_sdEpisodes} start: {_sdWhy}; hp {hp}/{o.maxHealth}; enemies in view {o.enemies.Count} (nearest {(o.enemies.Count > 0 ? $"{o.enemies[0].id} {o.enemies[0].dist:F1}" : "-")})");
            AIPlayerSpikeMod.Reply($"AI 자기 방어 시작: {_sdWhy}", ChatKind.Status);
            AIPlanner.AddEventRecord(EventRecord.CombatSelfDefence(sdFact), force: false);
            return true;
        }
        if (ev == AIBaseGuard.DefenceEvent.Ended)
        {
            SelfDefenceEnd(server, player, now, "위협 없음", "자기 방어 끝: 위협 없음", "자기 방어 끝: 위협이 보이지 않음(목표 없음)");
            AIPlayerSpikeMod.Log($"SELF-DEFENCE #{_sdEpisodes} end: no threat in view");
            return false;
        }
        return true;
    }

    // The end of the no-goal self-defence episode: its own (3 s quiet, above) and the one after a brain block (검수 낮-4,
    // AIBrain.CombatAfterBlock) do the same; only the reasons differ.
    internal static void SelfDefenceEnd(World server, Entity player, float now, string sdWhy, string modeWhy, string stopWhy)
    {
        _inCombat = false; _sd = false; _sdWhy = sdWhy;
        if (Goal.kind == GoalKind.None)
        {
            CancelPendingChoices("자기 방어 끝");
            StepScriptDropPicks("자기 방어 끝");
            NoteNoneReobserveAfterCombat();
        }
        AICombatChoices.End(modeWhy);   // 전투 선택지정비: the same 3 s rule; the mode ends with the episode
        // 재검수 R5: with no goal nothing would judge a fight action left running (chase, retreat): stop it softly.
        if (Goal.kind == GoalKind.None && AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running && !(AIBody.Current is GroundFixSkill))   // the pit fill is not a fight action (AIFarmGroundFixRun.Owns holds it)
            AIBody.Stop(server, player, now, stopWhy);
    }
}
