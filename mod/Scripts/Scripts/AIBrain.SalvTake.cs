// AIBrain — 분해대 되찾기 자동 (2026-11-25, 사용자 결정 "코드가 할 수 있는 간단한 일은 코드가 한다"; the rule is
// Core/AIMaintenanceRules.AutoTake, the facts and the take are AIMaintenance.AutoTake / ReturnCandidate / SalvageReturnSkill).
// An item put into the salvage station and left there (the salvage stopped after the put, or the request left it in the slot)
// was taken back only by the decision model's '되찾기' choice, and that model is asked only for goals the step scripts do not
// own: after a gather / craft / explore goal the item stayed in the station. This hook takes it back by itself:
//   when   at a step boundary — nothing running, no fight, no danger (AIBaseTidyRun.Danger: an enemy within 8 tiles, hit in the
//          last 10 s, health under half), no open bag menu / life list / gather list, no blast wait, not after the host's
//          /ai stop until a new goal — under any goal that does not take that salvage up (a salvage goal of the same item and
//          slot, not closed, keeps it there);
//   where  the station within AutoTakeNearTiles (12) and in view: no walk across the map for it — farther, the item waits in
//          the station and the report's salvage line says so (taken when the character is near again);
//   how    the same request as the model's choice (ReturnCandidate → SalvageReturnSkill: record changed, station there, item as
//          put, bag room, distance at the take, one request, both sides seen); the choices waiting for the old look are dropped
//          first (CancelPendingChoices, the step scripts' picks) and the next decision is made after it, as after any skill;
//   limits a bag with no empty slot: not started, the report says so (no retry loop); a failed take waits 30 s, three fails
//          under one goal stop it (the report says so); a cancel is no failure; a take running over 30 s is stopped once.
// 검수 중-1: this hook stands in front of the brain's combat watches (AIBrain.Loop.cs: the running / idle CombatModeObserve, the
// health-drop and new-enemy triggers), so while the take runs those do not run. Like the base-design hooks it reads the danger
// itself (AIBaseTidyRun.Danger) at the start and every frame of the take; a fight or danger lets the take go with the skill
// stopped (AIMaintenanceRules.AutoTakeRunning), and the watches run from the next frame. A posted take is settled by
// AIMaintenance's observer.
// Hooked in AIBrain.Tick after the base-design moves (AIBaseTidyRun / AIBaseWidenRun), before the step scripts' apply and the
// model's answers: true = this member's take runs (or was started now) and the brain waits this frame.
// Lines: "SALVTAKE <verdict> …" at each change of the verdict, "SALVTAKE start/end/let go/stop/host stop …".
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIBrain
{
    private sealed class SalvTakeRun
    {
        public AISkill Skill; public long Run; public float StartAt, NextLook; public string Verdict = "";
        public bool WasRunning;   // a skill ran at the last frame: the first frame without one is a step boundary, looked at always
        public bool StopSent;     // 검수 하-5: the time limit's stop was sent (and counted) once
        public int HostStopRev = int.MinValue;   // 검수 중-2: the goal revision right after the host's /ai stop (held until it changes)
    }
    private const float SalvTakeLookSeconds = 0.5f;   // the facts are read at most this often (a record exists only after a put)
    private static readonly Dictionary<string, SalvTakeRun> _stRuns = new Dictionary<string, SalvTakeRun>(StringComparer.Ordinal);
    private static SalvTakeRun StRun
    {
        get
        {
            string id = AIAgent.Cur?.Id ?? "";
            if (!_stRuns.TryGetValue(id, out var r)) _stRuns[id] = r = new SalvTakeRun();
            return r;
        }
    }

    // 검수 중-2: AIBody's '/ai stop' (this member, after the goal is cleared): the code's take is let go (its cancel is no failure)
    // and no take is started until a new goal is set — the host said "stand still", as the base-design hooks' HostStop
    internal static bool SalvTakeHostStopped => _stRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var r) && r.HostStopRev == AIGoals.GoalRevision;

    internal static void SalvTakeHostStop()
    {
        try
        {
            var run = StRun;
            run.HostStopRev = AIGoals.GoalRevision;
            if (run.Skill != null) AIPlayerSpikeMod.Log($"SALVTAKE host stop run{run.Run}: the take is let go (no failure)");
            run.Skill = null; run.StopSent = false;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("salvage take: host stop failed", e); }
    }

    private static bool SalvTakeOwns(World server, Entity player, float now)
    {
        try
        {
            var run = StRun;
            var cur = AIBody.Current;
            bool running = cur != null && cur.Status == SkillStatus.Running;
            // the frames between a skill's end and the next start are few (the next choice is built over a few frames): the
            // first of them is never skipped by the look interval
            bool boundary = !running && run.WasRunning; run.WasRunning = running;
            if (run.Skill != null)
            {
                if (ReferenceEquals(cur, run.Skill) && running)
                {
                    bool fight = S._inCombat || AICombatChoices.On;
                    string step = AIMaintenanceRules.AutoTakeRunning(fight, !fight && AIBaseTidyRun.Danger(server, player, now), now - run.StartAt);
                    if (step == AIMaintenanceRules.RunKeep) return true;
                    if (step == AIMaintenanceRules.RunLetGo)
                    {
                        // 중-1: let go with the skill stopped, so the brain's combat watches run from the next frame (no failure)
                        AIPlayerSpikeMod.Log($"SALVTAKE let go run{run.Run} ({(fight ? "a fight" : "danger")}) — the brain decides; taken again later");
                        AIMaintenance.AutoTakeLetGo(run.Run, now);   // 재검수 하-R1: no start for 10 s, at most 3 let-gos under this goal
                        run.Skill = null; run.StopSent = false; run.NextLook = now + SalvTakeLookSeconds;
                        AIBody.Stop(server, player, now, "분해대 되찾기 잠시 멈춤(" + (fight ? "전투" : "위험") + ") — 나중에 다시");
                        return false;
                    }
                    if (!run.StopSent)   // RunLimit: stopped once and counted once (검수 하-5: not a Stop every frame while a door tail finishes)
                    {
                        run.StopSent = true;
                        AIPlayerSpikeMod.Log($"SALVTAKE stop run{run.Run}: over {AIMaintenanceRules.AutoTakeLimitSeconds:F0}s");
                        AIMaintenance.AutoTakeFailed(server, player, run.Run, $"{AIMaintenanceRules.AutoTakeLimitSeconds:F0}초 안에 끝나지 않음", now);
                        AIBody.Stop(server, player, now, $"분해대 되찾기 {AIMaintenanceRules.AutoTakeLimitSeconds:F0}초 넘음");
                    }
                    if (AIBody.Current == run.Skill && run.Skill.Status == SkillStatus.Running) return true;   // the stop waits (a detonation lock, a door tail)
                }
                var ended = run.Skill; bool counted = run.StopSent; run.Skill = null; run.StopSent = false;
                AIPlayerSpikeMod.Log($"SALVTAKE end run{run.Run}: {ended.Status} {Trim(ended.Reason ?? "", 120)}");
                // 검수 하-4: only the take's own failure counts (a cancel — goal change, /ai stop, a reconnect — does not)
                if (AIMaintenanceRules.AutoTakeEndCounts(ended.Status == SkillStatus.Failed, counted)) AIMaintenance.AutoTakeFailed(server, player, run.Run, ended.Reason, now);
                run.NextLook = now + SalvTakeLookSeconds;
                return false;   // OnSkillEnded asked the next decision
            }
            if (!boundary && now < run.NextLook) return false;
            run.NextLook = now + SalvTakeLookSeconds;
            bool busy = running || S._inCombat || AICombatChoices.On || AIDetonate.Waiting || AITestControl.Held;
            bool hostStopped = run.HostStopRev == AIGoals.GoalRevision;
            // 중-1 · 재검수 하-R3: the danger read (an observation, cached 0.5 s by AIBaseTidyRun) only when a take would start; its own verdict "danger" and words
            var c = AIMaintenance.AutoTake(server, player, now, AITestSwitches.SalvTake, busy, hostStopped, () => AIBaseTidyRun.Danger(server, player, now), out string verdict, out long prun);
            if (verdict != run.Verdict)
            {
                if (verdict != AIMaintenanceRules.AutoTakeNone || run.Verdict != "") AIPlayerSpikeMod.Log($"SALVTAKE {verdict} run{prun}{(verdict == AIMaintenanceRules.AutoTakeBusy ? $" (running={(running ? cur.Key : "-")})" : "")}");
                run.Verdict = verdict;
            }
            if (c == null) return false;
            const string why = "분해대 되찾기 먼저(코드)";
            CancelPendingChoices(why);
            StepScriptDropPicks(why);
            var skill = AIActions.Make(c);
            if (skill == null) return false;
            AIPlayerSpikeMod.Log($"SALVTAKE start run{prun}: {Trim(Summary(c), 100)}");
            AIBody.StartSkill(server, player, skill, now);
            if (AIBody.Current != skill || skill.Status != SkillStatus.Running)
            {
                AIPlayerSpikeMod.Log($"SALVTAKE not started run{prun}: {skill.Status} {Trim(skill.Reason ?? "", 120)}");
                if (AIMaintenanceRules.AutoTakeEndCounts(skill.Status == SkillStatus.Failed, false)) AIMaintenance.AutoTakeFailed(server, player, prun, skill.Reason ?? "시작 못 함", now);
                _needCall = true; _needReason = "분해대 되찾기 시작 못 함";
                return false;
            }
            run.Skill = skill; run.Run = prun; run.StartAt = now; run.StopSent = false;
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("salvage take: hook failed (the brain goes on)", e); return false; }
    }
}
