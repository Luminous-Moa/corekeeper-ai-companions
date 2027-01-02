// Complete one observation, let the owning script pick, and apply rechecked choices.
using System;
using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

public static partial class AIBrain
{
    private sealed partial class State
    {
        public string _runKey = ""; public bool _runProgress = true;
    }

    private static void BeginPreparation(World server, Entity player, float now, string trigger, bool emergency, bool breach)
    {
        if (S.Preparation != null || AITestControl.Held || StepScriptBlockedByCombat) return;
        S.Preparation = new Preparation(server, player, now, trigger, emergency, breach);
        using (AIFrameProf.S("prep")) StepPreparation(server, player, now);
        FlushPendingDestApproachBlock(server, player, now);
    }

    private static IEnumerable<int> CompletePreparationSteps(World server, Entity player, float now, Preparation prepared)
    {
        var o = prepared.Observation;
        var cands = prepared.Candidates;
        yield return R2Split;
        if (prepared.GoalRevision != Revision || StepScriptBlockedByCombat || AITestControl.Held || AIDetonate.Locked) yield break;
        if (!StepScriptPickSafe(server, player, now, prepared, o, cands))
        {
            // Ownership can change while the candidate list is assembled. Leave the current skill intact.
            prepared.OwnerMissing = true;
            _needCall = true;
            _retryAt = Math.Max(now, Time.realtimeSinceStartup) + Settings().waitSeconds;
            yield break;
        }
        if (prepared.GoalRevision == Revision && !StepScriptBlockedByCombat && !StepScriptSuppressAfterBuildCheck())
            CheckGoalAfterBuild(server, player, now, cands);
    }

    private static void CheckGoalAfterGatherPickFailure(World server, Entity player, float now, Preparation prepared, List<AICandidate> cands)
    {
        try
        {
            if (prepared.GoalRevision == Revision && GatherScriptInCharge && !AIDetonate.Locked)
                CheckGoalAfterBuild(server, player, now, cands);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gather script: goal observation failed after pick error", e); }
    }

    private static void CheckGoalAfterBuild(World server, Entity player, float now, List<AICandidate> cands)
    {
        var facts = new GoalBuildFacts
        {
            HasProgress = cands.Exists(c => c.progress), MoveScriptProgressing = IsMoveScriptActivelyProgressing(), InCombat = _inCombat, FrontierPending = S._fPending || AIFarExplore.Open,
            ExploreOptions = _exploreOptions, ExploreFrontierNote = _exploreFrontierNote,
            SkippedNote = _skippedNote, SkippedCandidates = S._skippedCandidates,
            PrepNote = _prepNote, GatherFacts = S._gatherFacts,
            BlockNote = _blockNote, BlockedTargets = S._blockedTargets
        };
        facts.InventorySelectionPending = !facts.HasProgress && !facts.InCombat && !facts.FrontierPending
            && AIFieldChoices.GoalItemGathered(Goal.kind) && (_building?.Query?.HasPendingMainGoalTarget ?? false);
        using (AIFrameProf.S("goals.after"))
            AIGoals.CheckAfterBuild(server, player, now, facts);
    }

    private static string StaleReason(World server, Entity player, AICandidate c, int rev)
    {
        if (c == null) return "모르는 선택값";
        if (rev != Revision) return $"목표가 바뀜(rev {rev}→{Revision})";
        // Elapsed time alone does not revoke a choice. Recheck its actual target/run below.
        return AIActions.Stale(server, player, c);
    }

    private static void Apply(World server, Entity player, float now, AICandidate c)
    {
        if (c.kind == "travel_turn")
        {
            if (AITravel.TryApplyTurn(server, player, c, out string why))
                DropHeld("travel turn selected");
            _needCall = why != null; _needReason = why ?? "공간 출구 예약";
            return;
        }
        if (c.kind == "expedition_resume")
        {
            string why = AIActions.Stale(server, player, c);
            if (why != null) { _needCall = true; _needReason = why; return; }
            c = AIExpedition.Resolve(c);
        }
        string changed = c.life == null && c.inventory == null ? null : AIActions.Stale(server, player, c);
        if (changed != null) { _needCall = true; _needReason = "실행 전 조건 변경: " + changed; return; }
        if (c.kind == "stop_action")
        {
            CancelPendingChoices("AI chose action stop");
            AIBody.Stop(server, player, now, "AI가 현재 동작 중단을 선택", true);
            if (_sd && Goal.kind == GoalKind.None) { _sd = false; Revision++; }
            _needCall = true; _needReason = "AI가 동작 중단을 선택";
            return;
        }
        AISkill s = AIActions.Make(c);
        if (s != null && c.kind == "explore") s.Tag = "explore:" + c.exploreDirection;
        AIVitals.NoteChoice(Trim(Summary(c), 50));
        if (Verbose) AIPlayerSpikeMod.Reply($"AI 판단: {Trim(Summary(c), 80)}", ChatKind.Status);
        if (s == null) return;
        // v2 §5: choosing the same action and target again continues it instead of restarting it
        if (AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running && !string.IsNullOrEmpty(s.Key) && s.Key == AIBody.Current.Key)
        {
            if (MoveRunState.IsDestFarKey(s.Key))
                AIMoveTacticClient.TryExtendDetourDryForPendingDirectWalk(s.Key);
            AIPlayerSpikeMod.Log($"BRAIN: chose the running action again ({s.Key}); continuing it");
            return;
        }
        // recheck N1: the close of the door the closing tail is closing now continues the tail (not a new close from the start)
        if (c.kind == "doorclose" && AIBody.TailRunning && AIEdge.TailContinues(c.key))
        {
            AIPlayerSpikeMod.Log($"BRAIN: chose {c.key} while the closing tail closes that door; continuing the tail");
            return;
        }
        AIMoveTacticClient.SetApplyingSkillKey(c.farIsFrontier ? "" : (s.Key ?? ""));
        _applying = true;
        try { AILife.Starting(c, s); AIExpedition.Starting(server, player, c, s, now); FarmScriptOnStarting(server, player, c, s); AIBody.StartSkill(server, player, s, now); }
        finally { _applying = false; AIMoveTacticClient.SetApplyingSkillKey(""); }
        if (AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running && MoveRunState.IsDestFarKey(AIBody.Current.Key))
            AIMoveTacticClient.TryExtendDetourDryForPendingDirectWalk(AIBody.Current.Key);
        else if (!c.farIsFrontier && MoveRunState.IsDestFarKey(s.Key))
            AIMoveTacticClient.ClearDetourDryDirectWalkPending(s.Key);
        S._runKey = s.Key ?? ""; S._runProgress = c.progress;
    }
}
