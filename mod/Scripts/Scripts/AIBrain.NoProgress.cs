// AIBrain — the no-progress watch's wiring (반복오류 2026-11-11, Core/AINoProgress.cs has the rule and its numbers).
// Script choices update the watch. Each build uses its verdict to order choices and mark repeats.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBrain
{
    // per character (member id); not part of the recorded brain state: it only orders and marks choices
    private static readonly Dictionary<string, NoProgressWatch> _npWatch = new Dictionary<string, NoProgressWatch>(StringComparer.Ordinal);
    private static readonly Dictionary<string, NoProgressVerdict> _npNow = new Dictionary<string, NoProgressVerdict>(StringComparer.Ordinal);
    private static NoProgressWatch NpWatch
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            if (!_npWatch.TryGetValue(id, out var w)) _npWatch[id] = w = new NoProgressWatch();
            return w;
        }
    }
    // the verdict of the build in progress (set by NoProgressBegin; a verdict that is not stalled when none was read)
    internal static NoProgressVerdict NoProgressNow => _npNow.TryGetValue(AIAgent.Cur.Id ?? "", out var v) && v != null ? v : new NoProgressVerdict();
    // 사용자 결정 2026-11-11: wandering in the same place brings the wall-breaking way out to the front
    internal static bool DigOutWanted
    {
        get
        {
            if (DestApproachOn && DestApproachWalkOnly) return false;
            if (DestApproachOn && !DestApproachWalkOnly) return AINoProgress.DigOutWanted(NoProgressNow, Goal.kind, true);
            bool followOffScreen = Goal.kind == GoalKind.Follow && _buildingJob != null
                && _buildingJob.FollowHost.Known && !_buildingJob.FollowHost.Visible && !_buildingJob.FollowHost.Near;
            return AINoProgress.DigOutWanted(NoProgressNow, Goal.kind, followOffScreen);
        }
    }

    private static NoProgressFacts NpFacts(World server, Entity player)
    {
        var kind = Goal.IsReal ? Goal.kind : GoalKind.None;
        bool followOffScreen = false;
        if (kind == GoalKind.Follow)
        {
            try
            {
                if (_buildingJob != null && (_buildingJob.FollowHost.Known || !_buildingJob.FollowHost.Alive))
                    followOffScreen = _buildingJob.FollowHost.Known && !_buildingJob.FollowHost.Visible && !_buildingJob.FollowHost.Near;
                else if (AITeammates.Target(server, player, Goal.where ?? "", out Entity te, out float3 tpos, out _, out _, out _, out _)
                    && AITeammates.IsTargetAlive(server, te))
                {
                    float3 mePos = AIBody.Pos(server, player);
                    bool visible = AIVision.CanSee(mePos, tpos.xz);
                    bool near = visible && AIRunGate.HostWatch(true, true, math.distance(mePos.xz, tpos.xz));
                    followOffScreen = !visible && !near;
                }
            }
            catch { followOffScreen = false; }
        }
        var f = new NoProgressFacts { goalRev = AIGoals.GoalRevision, goalKind = kind,
            goalItem = Goal.IsReal && Goal.item != ObjectID.None ? Goal.item.ToString() : "", inCombat = S._inCombat || AICombatChoices.On, at = Time.realtimeSinceStartup,
            followOffScreen = followOffScreen };
        try
        {
            var bag = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in AIBody.InventoryCounts(server, player)) if (kv.Value > 0) bag[kv.Key.ToString()] = kv.Value;
            f.bag = bag;
        }
        catch { f.bag = null; }
        try { f.seenCells = AITravel.ProgressBucketCount; } catch { f.seenCells = -1; }
        // 검수 1 고칠 것 4: the running action's own confirmed work (tiles of a farm batch, items cooked / crafted / moved)
        try { var cur = AIBody.Current; if (cur != null && cur.Status == SkillStatus.Running && cur is ILifeResult lr) { f.run = cur.Run; f.runWork = lr.ConfirmedWork; } } catch { }
        return f;
    }

    // C: a dig walk that ended in its Start already "there" is not offered again from the same spot (Core InstantDoneMemory)
    private static readonly Dictionary<string, InstantDoneMemory> _npInstant = new Dictionary<string, InstantDoneMemory>(StringComparer.Ordinal);
    private static InstantDoneMemory NpInstant
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            if (!_npInstant.TryGetValue(id, out var m)) _npInstant[id] = m = new InstantDoneMemory();
            return m;
        }
    }
    // from OnSkillEnded
    private static void InstantDoneNote(AISkill s, float now)
    {
        if (!(s is TunnelSkill t) || s.Status != SkillStatus.Done || !t.ArrivedAtStart || string.IsNullOrEmpty(s.Key)) return;
        var m = NpInstant;
        m.Note(s.Key, t.ArrivedAtStartPos.x, t.ArrivedAtStartPos.z, now, t.Target.x, t.Target.y, t.EffectiveArriveTiles);
        AIPlayerSpikeMod.Log($"NOPROGRESS: walk {s.Key} ended at once at ({t.ArrivedAtStartPos.x:F2},{t.ArrivedAtStartPos.z:F2}) ({m.Count} in a row); not offered again from this spot for {InstantDoneMemory.HoldSeconds:F0}s");
    }
    // in the build, after the goal refinement: the held walk is left out (its fact goes to the upper LLM's events once)
    private static List<AICandidate> InstantDoneHold(World server, Entity player, List<AICandidate> candidates)
    {
        try
        {
            var m = NpInstant; var pos = AIBody.Pos(server, player); float now = Time.realtimeSinceStartup;
            foreach (var c in m.Hold(candidates, c => c.kind == "dig", c => c.key, pos.x, pos.z, now))
            {
                float dist = math.distance(pos.xz, (float2)c.tile);
                string fact = InstantDoneMemory.Fact(c.key, dist);
                if (AIInputTrim.LogChanged(ref m.Logged, fact)) { AIPlayerSpikeMod.Log("NOPROGRESS: " + fact); try { AIPlanner.AddInstantDoneEvent(c.key, dist); } catch { } }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: instant-done hold failed", e); }
        return candidates;
    }

    // Holds the no-progress watch window while the combat script owns an active fight under a watched goal.
    private static void NpWatchObserveCombat(float now)
    {
        var kind = Goal.IsReal ? Goal.kind : GoalKind.None;
        bool followHold = kind == GoalKind.Follow && (NpWatch.Count > 0 || NpWatch.Held);
        if (!AINoProgress.Watched(kind, followHold)) return;
        try
        {
            NpWatch.Observe(new NoProgressFacts
            {
                goalRev = AIGoals.GoalRevision,
                goalKind = kind,
                goalItem = Goal.IsReal && Goal.item != ObjectID.None ? Goal.item.ToString() : "",
                inCombat = true,
                at = now,
                followOffScreen = followHold,
            });
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: no-progress combat observe failed", e); }
    }

    // At the start of a choice build: the verdict this build's choices are ordered and marked by.
    private static void NoProgressBegin(World server, Entity player)
    {
        NoProgressVerdict v = null;
        try { v = NpWatch.Verdict(Time.realtimeSinceStartup, NpFacts(server, player)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: no-progress verdict failed", e); }
        _npNow[AIAgent.Cur.Id ?? ""] = v ?? new NoProgressVerdict();
    }

    // 탐험 지도 판정 2026-11-11 (Core/AIExploreJudge.Arrange): after the exits were brought forward — walking exits to new
    // ground, then the dig choices of the map verdict, then the exits back to known ground. Order only. A stalled window
    // (NoProgressSurface, next) still brings the way out to the front.
    private static readonly Dictionary<string, string> _judgeLogged = new Dictionary<string, string>(StringComparer.Ordinal);
    private static bool JudgeLogChanged(string line)
    {
        string id = AIAgent.Cur.Id ?? "";
        if (_judgeLogged.TryGetValue(id, out var last) && last == line) return false;
        _judgeLogged[id] = line; return true;
    }
    private static void ExploreArrange(List<AICandidate> candidates)
    {
        try { AIExploreJudge.Arrange(candidates, c => c.exploreExit, c => c.exploreDig); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: explore order failed", e); }
    }

    // The end of a choice build (after the exits were brought forward): order and marks only.
    private static void NoProgressSurface(List<AICandidate> candidates)
    {
        try
        {
            var v = NoProgressNow;
            if (!v.Stalled) return;
            // 검수 1 작은 것: a leading eat (hunger) stays ahead of the dig-out way like the combat choices
            var (marked, dug) = AINoProgress.Surface(candidates, v, DigOutWanted, c => c.kind, c => c.key, c => c.digOut,
                // 공식 284c1700의 순서 [전투…, 바로 실행 잎, 계속하기, 출구…, 나머지]: the dig-out way comes after the goal chest's direct errand too
                c => AIFieldChoices.IsCombat(c.kind, c.key) || c.combatHeal || c.kind == "eat" || AIInventoryMenu.IsGoalChestDirect(c), AIInventoryMenu.IsGoalChestDirect);
            AIPlayerSpikeMod.Log($"NOPROGRESS: choices ordered — repeated {marked} sent to the end, dig-out {dug} in front ({v.ShapesKey}; {v.Decisions} decisions in {v.Seconds:F0}s)");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: no-progress ordering failed", e); }
    }
}
