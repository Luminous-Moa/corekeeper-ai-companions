// AIBossHunt — boss hunting goal (GoalKind.Hunt): target validation, movement to boss location,
// combat handoff contract, kill/retreat completion, and absence confirmation.
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public struct BossHuntMemberStatus
{
    public bool Active;
    public ObjectID BossId;
    public bool HasTarget;
    public int2 Target;
    public bool HasArenaTile;
    public int2 ArenaTile;
    public bool IsMobileBoss;
    public bool WaitingAmbushOrIntercept;
    public bool Supported;
    public int GoalRevision;
    public string LastEndOutcome;
    public string LastEndWhy;
    public ObjectID LastEndBossId;
    public int LastEndGoalRevision;
}

public static class AIBossHunt
{
    public const float TargetMatchRadius = 35f;
    public const float KillMatchRadius = 45f;
    public const float ArriveCheckRadius = 12f;
    public const float LiveConfirmRadius = 25f;
    public const float EngageWaitRadius = 8f;
    public const float EmptyCheckWalkRadius = 4f;
    public const float EmptyConfirmSeconds = 3f;
    public const int ForgetRadius = 35;
    private const float OrbitalMarkerSampleInterval = 0.5f;
    private const float OrbitalMaxSampleAgeSeconds = 10f;
    private const float OrbitalPlayerSpeed = 4.5f;
    private const float OrbitalLeadMargin = 8f;
    private const float OrbitalMaxLookahead = 90f;

    private sealed class State
    {
        public bool HasTarget;
        public int2 Target;
        public bool HasArenaTile;
        public int2 ArenaTile;
        public ObjectID BossId;
        public float EmptySince = -1f;
        public bool Killed;
        public string DoneNote = "";
        public bool Retreated;
        public string StalledWhy = "";
        public StepWhy StalledKind = StepWhy.None;
        public string LastWhy = "";
        public bool WaitingAmbushOrIntercept;
        public bool HasMarkerSample;
        public float3 PrevMarkerPos;
        public float PrevMarkerAt;
        public float3 LastMarkerPos;
        public float LastMarkerAt;
        public bool UsingScannerIntercept;
        public string LastEndOutcome = "";
        public string LastEndWhy = "";
        public ObjectID LastEndBossId = ObjectID.None;
        public int LastEndGoalRevision;
    }

    private static State S => AIAgent.Cur.Get<State>(AISlot.BossHunt);

    private static State PeekState() => AIAgent.Cur?.Peek<State>(AISlot.BossHunt);

    internal static ObjectID PeekCurrentBossId()
    {
        var g = AIGoals.Goal;
        var s = PeekState();
        return EffectiveBossId(g, s);
    }

    private static void RecordEnd(State s, string outcome, string why, ObjectID bossId, int goalRev, bool preserveExistingForRev = false)
    {
        if (s == null) return;
        string norm = AICombatBoss.NormalizeBossHuntEndOutcome(outcome);
        if (string.IsNullOrEmpty(norm)) return;
        if (preserveExistingForRev && s.LastEndGoalRevision == goalRev && !string.IsNullOrEmpty(s.LastEndOutcome))
        {
            if (s.LastEndOutcome == norm && !string.IsNullOrEmpty(s.LastEndWhy))
            {
                if (s.LastEndBossId == ObjectID.None && bossId != ObjectID.None) s.LastEndBossId = bossId;
                return;
            }
            if ((s.LastEndOutcome == "completed" || s.LastEndOutcome == "blocked") && norm == "cancelled")
                return;
        }
        s.LastEndOutcome = norm;
        s.LastEndWhy = why ?? "";
        s.LastEndBossId = bossId;
        s.LastEndGoalRevision = goalRev;
    }

    public static void NoteGoalEnded(AIGoal endedGoal, string outcome, string why, int goalRev, ObjectID bossIdOverride = ObjectID.None, bool hasExplicitBossId = false)
    {
        if (endedGoal == null || endedGoal.kind != GoalKind.Hunt) return;
        var s = S;
        ObjectID bid = hasExplicitBossId
            ? bossIdOverride
            : (bossIdOverride != ObjectID.None ? bossIdOverride : EffectiveBossId(endedGoal, s));
        RecordEnd(s, outcome, why, bid, goalRev, preserveExistingForRev: true);
    }

    public static bool TryReadMemberHunt(string memberNameOrId, out BossHuntMemberStatus status)
    {
        status = default;
        if (string.IsNullOrWhiteSpace(memberNameOrId)) return false;
        var agent = AIAgent.Find(memberNameOrId);
        if (agent == null) return false;
        return TryReadMemberHunt(agent, out status);
    }

    public static bool TryReadMemberHunt(AIAgent agent, out BossHuntMemberStatus status)
    {
        status = default;
        if (agent == null) return false;
        var g = AIGoals.PeekGoal(agent);
        var s = agent.Peek<State>(AISlot.BossHunt);
        int rev = AIGoals.PeekGoalRevision(agent);
        bool active = g != null && g.kind == GoalKind.Hunt
            && (s == null || (!s.Killed && !s.Retreated && string.IsNullOrEmpty(s.StalledWhy)));
        ObjectID bossId = active ? EffectiveBossId(g, s) : ObjectID.None;
        if (active && bossId != ObjectID.None)
        {
            int2 attemptTile = AICombatBoss.IsMobileSingle((int)bossId)
                ? int2.zero
                : (s != null && s.HasArenaTile ? s.ArenaTile : (s != null && s.HasTarget ? s.Target : int2.zero));
            if (AICombatBossRead.IsAttemptGaveUpForAgent(agent.Id, bossId, attemptTile, Time.realtimeSinceStartup, out _))
            {
                active = false;
                bossId = ObjectID.None;
            }
        }
        bool supported = active && bossId != ObjectID.None && AICombatBoss.IsSupported((int)bossId);
        bool isMobile = active && bossId != ObjectID.None && AICombatBoss.IsMobileSingle((int)bossId);
        status = new BossHuntMemberStatus
        {
            Active = active,
            BossId = bossId,
            HasTarget = active && s != null && s.HasTarget,
            Target = active && s != null && s.HasTarget ? s.Target : default,
            HasArenaTile = active && s != null && s.HasArenaTile,
            ArenaTile = active && s != null && s.HasArenaTile ? s.ArenaTile : default,
            IsMobileBoss = isMobile,
            WaitingAmbushOrIntercept = active && s != null && s.WaitingAmbushOrIntercept,
            Supported = supported,
            GoalRevision = rev,
            LastEndOutcome = s != null ? (s.LastEndOutcome ?? "") : "",
            LastEndWhy = s != null ? (s.LastEndWhy ?? "") : "",
            LastEndBossId = s != null ? s.LastEndBossId : ObjectID.None,
            LastEndGoalRevision = s != null ? s.LastEndGoalRevision : 0,
        };
        return true;
    }

    private static string UnsupportedBossText(string name)
        => $"아직 지원하지 않는 보스 '{name}' — 지원 보스({AICombatBoss.SupportedCount}종): {AICombatBoss.SupportedNamesJoined("·")}";

    private static ObjectID EffectiveBossId(AIGoal g, State s)
        => g != null && g.item != ObjectID.None ? g.item : (s != null ? s.BossId : ObjectID.None);

    private static bool IsMobileSingleGoal(AIGoal g, State s)
        => AICombatBoss.IsMobileSingle((int)EffectiveBossId(g, s));

    private static int2 AttemptTile(AIGoal g, State s)
        => IsMobileSingleGoal(g, s) ? int2.zero : (s.HasArenaTile ? s.ArenaTile : s.Target);

    private static bool MatchesTarget(AIGoal g, State s, ObjectID bossId, float3 bossPos, float maxRadius)
    {
        if (g == null || g.kind != GoalKind.Hunt) return false;
        return AICombatBoss.MatchesHuntTarget(
            (int)g.item, s != null ? (int)s.BossId : 0,
            s != null && s.HasTarget, s != null ? s.Target.x : 0f, s != null ? s.Target.y : 0f,
            (int)bossId, bossPos.x, bossPos.z, maxRadius);
    }

    private static bool TryCheckAttemptBlocked(AIGoal g, State s, float now, out string stallWhy, out StepWhy stallKind)
    {
        stallWhy = null;
        stallKind = StepWhy.None;
        if (g == null || s == null || !s.HasTarget) return false;
        ObjectID bid = EffectiveBossId(g, s);
        int2 arena = AttemptTile(g, s);
        if (AICombatBossRead.IsAttemptGaveUp(bid, arena, now, out string gWhy, out StepWhy gKind))
        {
            stallWhy = string.IsNullOrEmpty(gWhy) ? "보스전에서 물러남" : gWhy;
            stallKind = gKind != StepWhy.None ? gKind : AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.Retreat);
            return true;
        }
        int downs = AICombatBossRead.GetAttemptDowns(bid, arena);
        if (downs >= AICombatBoss.GiveUpDowns)
        {
            stallWhy = $"같은 보스전 시도에서 {downs}회 쓰러져 사냥 중단";
            stallKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.ConsecutiveDowns);
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ combat contract

    public static bool IsHuntActive()
    {
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Hunt) return false;
        var s = PeekState();
        if (s != null && (s.Killed || s.Retreated || !string.IsNullOrEmpty(s.StalledWhy))) return false;
        return true;
    }

    public static bool IsHuntTarget(ObjectID bossId, float3 bossPos)
    {
        if (!IsHuntActive()) return false;
        if (!AICombatBoss.IsSupported((int)bossId)) return false;
        var g = AIGoals.Goal;
        var s = PeekState();
        return MatchesTarget(g, s, bossId, bossPos, TargetMatchRadius);
    }

    public static void NotifyBossRetreat(ObjectID bossId, float3 bossPos, string why, StepWhy kind = StepWhy.BossDefeat)
    {
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Hunt) return;
        var s = S;
        if (!AICombatBoss.CanPropagateHuntKill(s.Killed, s.Retreated, s.StalledWhy)) return;
        if (!MatchesTarget(g, s, bossId, bossPos, KillMatchRadius)) return;
        s.Retreated = true;
        s.WaitingAmbushOrIntercept = false;
        s.StalledWhy = string.IsNullOrEmpty(why) ? "보스전에서 물러남" : why;
        s.StalledKind = kind != StepWhy.None ? kind : AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.Retreat);
        RecordEnd(s, "blocked", s.StalledWhy, bossId != ObjectID.None ? bossId : EffectiveBossId(g, s), AIGoals.PeekGoalRevision());
        AIPlayerSpikeMod.Log($"BOSSHUNT: retreat notified ({bossId}) — {s.StalledWhy}");
        AIGoals.CheckSoon();
    }

    private static void MarkBossKilledForCurrent(ObjectID bossId, float3 bossPos, int2 killTile, bool isMobile, string propagatedFrom = null)
    {
        if (isMobile) AIMemory.ForgetBossById(bossId);
        else if (bossId != ObjectID.None) AIMemory.ForgetBossNear(bossId, killTile, ForgetRadius);
        try { AIWayLayer.Memory.ClearBossFledNear(bossPos.x, bossPos.z, 30f); } catch { }
        if (bossId != ObjectID.None)
        {
            try { AICombatBossRead.ClearAttempt(bossId, isMobile ? int2.zero : killTile); } catch { }
        }
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Hunt) return;
        var s = S;
        if (!AICombatBoss.CanPropagateHuntKill(s.Killed, s.Retreated, s.StalledWhy)) return;
        if (!MatchesTarget(g, s, bossId, bossPos, KillMatchRadius)) return;
        if (bossId != ObjectID.None && !isMobile)
        {
            if (s.HasArenaTile && !math.all(s.ArenaTile == killTile))
            {
                try { AICombatBossRead.ClearAttempt(bossId, s.ArenaTile); } catch { }
            }
            if (s.HasTarget && !math.all(s.Target == killTile) && (!s.HasArenaTile || !math.all(s.Target == s.ArenaTile)))
            {
                try { AICombatBossRead.ClearAttempt(bossId, s.Target); } catch { }
            }
        }
        s.Killed = true;
        s.WaitingAmbushOrIntercept = false;
        s.DoneNote = $"{bossId} 처치 완료";
        RecordEnd(s, "completed", s.DoneNote, bossId != ObjectID.None ? bossId : EffectiveBossId(g, s), AIGoals.PeekGoalRevision());
        if (string.IsNullOrEmpty(propagatedFrom))
            AIPlayerSpikeMod.Log($"BOSSHUNT: kill confirmed — {s.DoneNote} at ({killTile.x},{killTile.y})");
        else
            AIPlayerSpikeMod.Log($"BOSSHUNT: kill propagated from {propagatedFrom} to {AIAgent.Cur.Name} — {s.DoneNote} at ({killTile.x},{killTile.y})");
        AIGoals.CheckSoon();
    }

    public static void NotifyBossKilled(ObjectID bossId, float3 bossPos)
    {
        int2 killTile = AIBody.TileOf(bossPos);
        bool isMobile = AICombatBoss.IsMobileSingle((int)bossId);
        var origin = AIAgent.Cur;
        MarkBossKilledForCurrent(bossId, bossPos, killTile, isMobile);
        if (bossId == ObjectID.None) return;
        string originName = origin != null ? origin.Name : "unknown";
        for (int i = 0; i < AIAgent.All.Length; i++)
        {
            var other = AIAgent.All[i];
            if (other == null || ReferenceEquals(other, origin) || !AIPlayerSpikeMod.IsJoined(other)) continue;
            var og = AIGoals.PeekGoal(other);
            if (og == null || og.kind != GoalKind.Hunt) continue;
            var os = other.Peek<State>(AISlot.BossHunt);
            if (os != null && !AICombatBoss.CanPropagateHuntKill(os.Killed, os.Retreated, os.StalledWhy)) continue;
            if (!MatchesTarget(og, os, bossId, bossPos, KillMatchRadius)) continue;
            using (AIAgent.Enter(other))
                MarkBossKilledForCurrent(bossId, bossPos, killTile, isMobile, originName);
        }
    }

    public static void CheckKillDuringDown(ObjectID bossId, float3 bossPos)
    {
        if (bossId == ObjectID.None) return;
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Hunt) return;
        var s = PeekState();
        if (s == null || s.Killed) return;
        if (!MatchesTarget(g, s, bossId, bossPos, KillMatchRadius)) return;
        NotifyBossKilled(bossId, bossPos);
    }

    public static void NoteBossSeenAlive(ObjectID bossId, float3 pos)
    {
        if (bossId == ObjectID.None) return;
        AIMemory.RememberBoss(bossId, pos);
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Hunt) return;
        var s = PeekState();
        if (s == null || s.Killed || s.Retreated) return;
        if (g.item != ObjectID.None && g.item != bossId) return;
        if (g.item == ObjectID.None && s.BossId != ObjectID.None && s.BossId != bossId) return;
        if (!AICombatBoss.IsSupported((int)bossId)) return;
        bool isMobile = AICombatBoss.IsMobileSingle((int)bossId);
        bool isMobileTarget = isMobile && EffectiveBossId(g, s) == bossId;
        if (isMobileTarget || !s.HasTarget || math.distance((float2)s.Target, pos.xz) <= TargetMatchRadius)
        {
            if (s.BossId == ObjectID.None)
            {
                s.BossId = bossId;
                try { AICombatBossRead.OnHuntGoalStarted(bossId); } catch { }
            }
            if (!s.HasTarget)
            {
                s.Target = AIBody.TileOf(pos);
                s.HasTarget = true;
                s.ArenaTile = isMobile ? int2.zero : s.Target;
                s.HasArenaTile = true;
            }
            s.EmptySince = -1f;
        }
    }

    // ------------------------------------------------------------------ validation and lifecycle

    private static string NormText(string value)
    {
        if (value == AILifeGoalForm.InvalidSelector) return AILifeGoalForm.InvalidSelector;
        if (string.IsNullOrWhiteSpace(value)) return null;
        string t = value.Trim();
        return t == "null" ? null : t;
    }

    private static string ValidateForm(PlanStep s, out string normItem, out string normWhere)
        => ValidateForm(s, out normItem, out normWhere, out _);

    private static string ValidateForm(PlanStep s, out string normItem, out string normWhere, out StepWhy failKind)
    {
        normItem = null;
        normWhere = null;
        failKind = StepWhy.None;
        if (s == null) return "hunt 단계가 비어 있음";
        if (s.Count != -1 || s.Keep != -1 || s.Slot != -1
            || s.Slots != null || s.AllGiven || s.SlotsInvalid || s.AllInvalid)
            return "hunt는 item·where만 받음(count·keep·slot 없음)";
        string item = NormText(s.Item);
        string where = NormText(s.Where);
        if (item == AILifeGoalForm.InvalidSelector || where == AILifeGoalForm.InvalidSelector)
            return "hunt의 item/where는 문자열이어야 함";
        if (item == null && where == null)
            return "hunt는 보스 이름(item) 또는 위치(where)가 필요함";
        if (item != null && !AICombatBoss.IsSupportedName(item))
        {
            failKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.UnsupportedBoss);
            return UnsupportedBossText(item);
        }
        if (where != null)
        {
            if (!AIPlaces.Parse(where, out var r, out string err)) return err;
            if (r.Kind != "boss" && r.Kind != "tile")
                return "hunt의 where는 boss:<보스ID>@x,y 또는 tile:x,y만 가능";
            if (r.Kind == "boss")
            {
                if (!AICombatBoss.IsSupportedName(r.Item))
                {
                    failKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.UnsupportedBoss);
                    return UnsupportedBossText(r.Item);
                }
                if (item != null && !string.Equals(item, r.Item, StringComparison.OrdinalIgnoreCase))
                    return $"hunt의 item('{item}')과 where('{where}')의 보스가 다름";
            }
        }
        normItem = item;
        normWhere = where;
        return null;
    }

    public static string CheckForm(PlanStep s) => ValidateForm(s, out _, out _, out _);

    public static string CheckForm(PlanStep s, out StepWhy failKind) => ValidateForm(s, out _, out _, out failKind);

    public static string CheckGoal(World server, Entity player, string item, string where)
        => CheckGoal(server, player, item, where, out _);

    public static string CheckGoal(World server, Entity player, string item, string where, out StepWhy failKind)
    {
        string form = ValidateForm(new PlanStep("hunt", item, -1, where), out string it, out string wh, out failKind);
        if (form != null) return form;
        if (wh == null)
        {
            if (it == null || !Enum.TryParse(it, true, out ObjectID bossId) || bossId == ObjectID.None)
            {
                failKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.UnsupportedBoss);
                return UnsupportedBossText(item ?? "");
            }
            float3 pos = AIBody.Pos(server, player);
            if (!AIMemory.TryFindRememberedBoss(bossId, pos, out _)
                && !AICombatBossRead.TryFindActiveBossMarker(server, bossId, out _))
            {
                failKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.LocationUnknown);
                return "그 보스 위치를 아직 모름 — 위치를 알거나 알려 준 뒤 사냥 가능";
            }
        }
        return null;
    }

    public static bool ParseHostArgs(string[] parts, out string bossItem, out string where, out string usageErr)
    {
        bossItem = null; where = null; usageErr = null;
        if (parts == null || parts.Length < 4)
        {
            usageErr = "사용법: /ai goal 사냥 <보스ID> [x y] | /ai goal 사냥 <boss:ID@x,y | tile:x,y>";
            return false;
        }
        string arg3 = parts[3];
        if (arg3.StartsWith("boss:", StringComparison.OrdinalIgnoreCase) || arg3.StartsWith("tile:", StringComparison.OrdinalIgnoreCase))
        {
            where = arg3;
            return true;
        }
        bossItem = arg3;
        if (parts.Length >= 6 && int.TryParse(parts[4], out int x) && int.TryParse(parts[5], out int y))
        {
            where = AIPlaces.TileId(x, y);
            return true;
        }
        if (parts.Length >= 5)
        {
            where = parts[4];
            return true;
        }
        return true;
    }

    public static void OnGoalSet(World server, Entity player, AIGoal g)
    {
        var prev = PeekState();
        var s = new State
        {
            BossId = g.item,
            LastEndOutcome = prev != null ? prev.LastEndOutcome : "",
            LastEndWhy = prev != null ? prev.LastEndWhy : "",
            LastEndBossId = prev != null ? prev.LastEndBossId : ObjectID.None,
            LastEndGoalRevision = prev != null ? prev.LastEndGoalRevision : 0,
        };
        AIAgent.Cur.Slots[AISlot.BossHunt] = s;
        try
        {
            float now = Time.realtimeSinceStartup;
            string w = NormText(g.where);
            if (w != null && AIPlaces.Parse(w, out var r, out _) && (r.Kind == "boss" || r.Kind == "tile"))
            {
                s.HasTarget = true;
                s.Target = new int2(r.X, r.Y);
                if (r.Kind == "boss" && g.item == ObjectID.None && Enum.TryParse(r.Item, true, out ObjectID wid) && wid != ObjectID.None)
                {
                    g.item = wid;
                    g.itemName = wid.ToString();
                    s.BossId = wid;
                }
                ObjectID effId = EffectiveBossId(g, s);
                if (r.Kind == "boss" && AICombatBoss.IsMobileSingle((int)effId)
                    && AICombatBossRead.TryFindActiveBossMarker(server, effId, out float3 liveMarker))
                {
                    SeedMarkerSample(s, liveMarker, now);
                    s.Target = AIBody.TileOf(liveMarker);
                }
                g.where = AIPlaces.Format(r);
            }
            else if (g.item != ObjectID.None)
            {
                if (AICombatBossRead.TryFindActiveBossMarker(server, g.item, out float3 markerPos))
                {
                    int2 markerTile = AIBody.TileOf(markerPos);
                    s.HasTarget = true;
                    s.Target = markerTile;
                    g.where = AIPlaces.ObjectId("boss", g.item.ToString(), markerTile.x, markerTile.y);
                    if (AICombatBoss.IsMobileSingle((int)g.item)) SeedMarkerSample(s, markerPos, now);
                }
                else if (AIMemory.TryFindRememberedBoss(g.item, AIBody.Pos(server, player), out int2 memTile))
                {
                    s.HasTarget = true;
                    s.Target = memTile;
                    g.where = AIPlaces.ObjectId("boss", g.item.ToString(), memTile.x, memTile.y);
                }
            }
            if (s.HasTarget)
            {
                s.ArenaTile = IsMobileSingleGoal(g, s) ? int2.zero : s.Target;
                s.HasArenaTile = true;
            }
            ObjectID goalBossId = EffectiveBossId(g, s);
            if (goalBossId != ObjectID.None)
            {
                try { AICombatBossRead.OnHuntGoalStarted(goalBossId); } catch { }
            }
            AIPlayerSpikeMod.Log($"BOSSHUNT: goal set — item={(g.item == ObjectID.None ? "any" : g.item.ToString())}, target={(s.HasTarget ? $"({s.Target.x},{s.Target.y})" : "none")}");
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("bosshunt: goal set failed", e);
        }
    }

    private static void SeedMarkerSample(State s, float3 markerPos, float now)
    {
        s.HasMarkerSample = true;
        s.PrevMarkerPos = markerPos;
        s.PrevMarkerAt = now;
        s.LastMarkerPos = markerPos;
        s.LastMarkerAt = now;
    }

    public static bool TryTarget(out int2 dest, out string label)
    {
        dest = default; label = "";
        var g = AIGoals.Goal;
        var s = PeekState();
        if (g == null || g.kind != GoalKind.Hunt || s == null || !s.HasTarget) return false;
        dest = s.Target;
        label = g.item != ObjectID.None ? $"보스 {g.item} ({s.Target.x},{s.Target.y})" : $"보스 ({s.Target.x},{s.Target.y})";
        return true;
    }

    // ------------------------------------------------------------------ candidates, completion, stall

    public static List<AICandidate> Candidates(World server, Entity player, AIObservation o, string curKey)
    {
        var res = new List<AICandidate>();
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Hunt) return res;
        var s = S;
        if (s.Killed || s.Retreated || !string.IsNullOrEmpty(s.StalledWhy)) return res;
        if (!s.HasTarget)
        {
            s.StalledWhy = "그 보스 위치를 아직 모름 — 위치를 알거나 알려 준 뒤 사냥 가능";
            s.StalledKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.LocationUnknown);
            RecordEnd(s, "blocked", s.StalledWhy, EffectiveBossId(g, s), AIGoals.PeekGoalRevision());
            AIGoals.CheckSoon();
            return res;
        }

        float now = Time.realtimeSinceStartup;
        if (TryCheckAttemptBlocked(g, s, now, out string attemptWhy, out StepWhy attemptKind))
        {
            s.Retreated = true;
            s.WaitingAmbushOrIntercept = false;
            s.StalledWhy = attemptWhy;
            s.StalledKind = attemptKind;
            RecordEnd(s, "blocked", s.StalledWhy, EffectiveBossId(g, s), AIGoals.PeekGoalRevision());
            AIPlayerSpikeMod.Log($"BOSSHUNT: attempt blocked before approach — {attemptWhy}");
            AIGoals.CheckSoon();
            return res;
        }

        float3 pos = o != null ? o.pos : AIBody.Pos(server, player);
        ObjectID wantItem = EffectiveBossId(g, s);
        if (FindLiveBossNear(server, pos, s.Target, wantItem, out Entity liveEntity, out ObjectID liveId, out float3 livePos, out int2 arenaTile, out ObjectID unsupportedId))
        {
            bool liveMobile = AICombatBoss.IsMobileSingle((int)liveId);
            s.ArenaTile = liveMobile ? int2.zero : arenaTile;
            s.HasArenaTile = true;
            NoteBossSeenAlive(liveId, liveMobile ? livePos : new float3(arenaTile.x, livePos.y, arenaTile.y));
            s.EmptySince = -1f;
            s.LastWhy = "";
            float d = math.distance(pos.xz, livePos.xz);
            bool canEngageNow = false;
            if (d <= EngageWaitRadius && liveEntity != Entity.Null)
            {
                bool targetsMe = false;
                try { targetsMe = AIEdge.TargetsMe(server, liveEntity, player); } catch { }
                bool hitMe = AICombatBossRead.BossHitMeRecently(liveEntity, now);
                canEngageNow = AICombatBossRead.CanEnterBossProactive(server, player, liveEntity, liveId, livePos, d, targetsMe, hitMe);
            }
            s.WaitingAmbushOrIntercept = canEngageNow;
            int2 bossTile = AIBody.TileOf(livePos);
            if (!canEngageNow)
            {
                s.LastWhy = AIPlaceGoal.WalkTo(server, player, curKey, bossTile, $"보스 {liveId} ({bossTile.x},{bossTile.y})", "보스와 교전하려고", res);
            }
            else if (curKey != "hunt:engage")
            {
                res.Add(new AICandidate
                {
                    kind = "wait",
                    key = "hunt:engage",
                    tile = bossTile,
                    progress = true,
                    targetLabel = $"보스 {liveId}",
                });
            }
            return res;
        }

        if (g.item == ObjectID.None && unsupportedId != ObjectID.None)
        {
            s.WaitingAmbushOrIntercept = false;
            s.StalledWhy = UnsupportedBossText(unsupportedId.ToString());
            s.StalledKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.UnsupportedBoss);
            RecordEnd(s, "blocked", s.StalledWhy, unsupportedId, AIGoals.PeekGoalRevision());
            AIPlayerSpikeMod.Log($"BOSSHUNT: unsupported boss {unsupportedId} found at ({s.Target.x},{s.Target.y})");
            AIGoals.CheckSoon();
            return res;
        }

        if (IsMobileSingleGoal(g, s))
        {
            HandleMobileBossOutOfView(server, player, g, s, pos, curKey, now, res);
            return res;
        }

        float targetDist = math.distance(pos.xz, (float2)s.Target);
        bool targetVisible = AIVision.CanSee(pos, (float2)s.Target);
        if (targetVisible && targetDist <= ArriveCheckRadius && !AIBrain.InCombatNow)
        {
            if (AdvanceEmptyCheck(g, s, now)) return res;
            if (targetDist > EmptyCheckWalkRadius)
            {
                s.LastWhy = AIPlaceGoal.WalkTo(server, player, curKey, s.Target, TargetLabel(g, s), "보스 자리를 확인하려고", res);
            }
            else if (curKey != "hunt:check")
            {
                res.Add(new AICandidate
                {
                    kind = "wait",
                    key = "hunt:check",
                    tile = s.Target,
                    progress = true,
                    targetLabel = TargetLabel(g, s),
                });
            }
            return res;
        }

        s.EmptySince = -1f;
        s.LastWhy = AIPlaceGoal.WalkTo(server, player, curKey, s.Target, TargetLabel(g, s), "보스를 사냥하려고", res);
        return res;
    }

    private enum MobileBossOutOfViewMode
    {
        TimedOut,
        ScannerIntercept,
        AmbushAtSpot,
        ApproachAmbush,
    }

    // Evaluates a mobile single boss's out-of-view state and shared unseen timeout for both Candidates and TryEndStalled.
    private static MobileBossOutOfViewMode EvaluateMobileBossOutOfView(World server, ObjectID bossId, in BossSpec spec, State s, float3 pos, float now, out float3 markerPos)
    {
        markerPos = float3.zero;
        if (spec.SupportsOrbitalIntercept && AICombatBossRead.TryFindActiveBossMarker(server, bossId, out markerPos))
        {
            if (AdvanceMobileBossWaitTimeout(bossId, in spec, s, now))
                return MobileBossOutOfViewMode.TimedOut;
            return MobileBossOutOfViewMode.ScannerIntercept;
        }

        if (s.UsingScannerIntercept)
        {
            s.UsingScannerIntercept = false;
            s.HasMarkerSample = false;
        }

        float targetDist = math.distance(pos.xz, (float2)s.Target);
        bool targetVisible = AIVision.CanSee(pos, (float2)s.Target);
        if (targetVisible && targetDist <= EmptyCheckWalkRadius)
        {
            if (AdvanceMobileBossWaitTimeout(bossId, in spec, s, now))
                return MobileBossOutOfViewMode.TimedOut;
            return MobileBossOutOfViewMode.AmbushAtSpot;
        }

        s.EmptySince = -1f;
        return MobileBossOutOfViewMode.ApproachAmbush;
    }

    private static void HandleMobileBossOutOfView(World server, Entity player, AIGoal g, State s, float3 pos, string curKey, float now, List<AICandidate> res)
    {
        ObjectID bossId = EffectiveBossId(g, s);
        AICombatBoss.TryGetSpec((int)bossId, out var spec);
        string bossLabel = !string.IsNullOrEmpty(spec.Name) ? spec.Name : bossId.ToString();

        var mode = EvaluateMobileBossOutOfView(server, bossId, in spec, s, pos, now, out float3 mPos);
        if (mode == MobileBossOutOfViewMode.TimedOut) return;

        if (mode == MobileBossOutOfViewMode.ScannerIntercept)
        {
            if (!s.HasMarkerSample
                || now - s.LastMarkerAt > OrbitalMaxSampleAgeSeconds
                || now - s.PrevMarkerAt > OrbitalMaxSampleAgeSeconds)
            {
                SeedMarkerSample(s, mPos, now);
            }
            else if (now - s.LastMarkerAt >= OrbitalMarkerSampleInterval)
            {
                s.PrevMarkerPos = s.LastMarkerPos;
                s.PrevMarkerAt = s.LastMarkerAt;
                s.LastMarkerPos = mPos;
                s.LastMarkerAt = now;
            }
            float dt = math.max(0f, now - s.PrevMarkerAt);
            float vx = dt >= 0.4f ? (mPos.x - s.PrevMarkerPos.x) / dt : 0f;
            float vz = dt >= 0.4f ? (mPos.z - s.PrevMarkerPos.z) / dt : 0f;
            AICombatBoss.PredictOrbitalIntercept(
                pos.x, pos.z,
                s.PrevMarkerPos.x, s.PrevMarkerPos.z,
                mPos.x, mPos.z,
                dt, OrbitalPlayerSpeed, OrbitalLeadMargin, OrbitalMaxLookahead,
                out float ix, out float iz);
            if (!s.UsingScannerIntercept
                || AICombatBoss.ShouldUpdateIntercept(s.Target.x, s.Target.y, ix, iz, mPos.x, mPos.z, vx, vz))
            {
                s.Target = new int2((int)math.round(ix), (int)math.round(iz));
                s.UsingScannerIntercept = true;
            }
            float interceptDist = math.distance(pos.xz, (float2)s.Target);
            s.WaitingAmbushOrIntercept = interceptDist <= EngageWaitRadius;
            if (interceptDist > EngageWaitRadius)
            {
                s.LastWhy = AIPlaceGoal.WalkTo(server, player, curKey, s.Target, $"{bossLabel} 요격 지점 ({s.Target.x},{s.Target.y})", "보스를 요격하려고", res);
            }
            else if (!AIBrain.InCombatNow && curKey != "hunt:intercept")
            {
                res.Add(new AICandidate
                {
                    kind = "wait",
                    key = "hunt:intercept",
                    tile = s.Target,
                    progress = true,
                    targetLabel = $"{bossLabel} 요격 지점 ({s.Target.x},{s.Target.y})",
                });
            }
            return;
        }

        if (mode == MobileBossOutOfViewMode.AmbushAtSpot)
        {
            s.WaitingAmbushOrIntercept = true;
            if (!AIBrain.InCombatNow && curKey != "hunt:ambush")
            {
                res.Add(new AICandidate
                {
                    kind = "wait",
                    key = "hunt:ambush",
                    tile = s.Target,
                    progress = true,
                    targetLabel = $"{bossLabel} 매복 대기 ({s.Target.x},{s.Target.y})",
                });
            }
            return;
        }

        s.WaitingAmbushOrIntercept = false;
        s.LastWhy = AIPlaceGoal.WalkTo(server, player, curKey, s.Target, TargetLabel(g, s), "보스가 지나갈 경로 자리로 이동하려고", res);
    }

    public static bool GoalDone(World server, Entity player, out string note)
    {
        note = "";
        var g = AIGoals.Goal;
        var s = PeekState();
        if (g == null || g.kind != GoalKind.Hunt || s == null) return false;
        if (s.Killed)
        {
            note = string.IsNullOrEmpty(s.DoneNote) ? "보스 처치 완료" : s.DoneNote;
            return true;
        }
        return false;
    }

    public static bool TryEndStalled(World server, Entity player, float now, out string why)
        => TryEndStalled(server, player, now, out why, out _);

    public static bool TryEndStalled(World server, Entity player, float now, out string why, out StepWhy kind)
    {
        why = "";
        kind = StepWhy.None;
        var g = AIGoals.Goal;
        var s = PeekState();
        if (g == null || g.kind != GoalKind.Hunt || s == null || s.Killed) return false;
        if (s.Retreated || !string.IsNullOrEmpty(s.StalledWhy))
        {
            why = string.IsNullOrEmpty(s.StalledWhy) ? "보스전에서 물러남" : s.StalledWhy;
            kind = s.StalledKind != StepWhy.None
                ? s.StalledKind
                : AICombatBoss.StepWhyForBossHuntBlock(s.Retreated ? BossHuntBlockReason.Retreat : BossHuntBlockReason.BossAbsent);
            RecordEnd(s, "blocked", why, EffectiveBossId(g, s), AIGoals.PeekGoalRevision(), preserveExistingForRev: true);
            return true;
        }
        if (TryCheckAttemptBlocked(g, s, now, out string attemptWhy, out StepWhy attemptKind))
        {
            s.Retreated = true;
            s.WaitingAmbushOrIntercept = false;
            s.StalledWhy = attemptWhy;
            s.StalledKind = attemptKind;
            why = attemptWhy;
            kind = attemptKind;
            RecordEnd(s, "blocked", why, EffectiveBossId(g, s), AIGoals.PeekGoalRevision());
            return true;
        }
        if (!s.HasTarget || AIBrain.InCombatNow)
        {
            s.EmptySince = -1f;
            return false;
        }
        float3 pos = AIBody.Pos(server, player);
        float dist = math.distance(pos.xz, (float2)s.Target);
        ObjectID wantItem = EffectiveBossId(g, s);
        if (IsMobileSingleGoal(g, s))
        {
            if (FindLiveBossNear(server, pos, s.Target, wantItem, out _, out ObjectID liveMobileId, out float3 liveMobilePos, out _, out _))
            {
                s.ArenaTile = int2.zero;
                s.HasArenaTile = true;
                NoteBossSeenAlive(liveMobileId, liveMobilePos);
                s.EmptySince = -1f;
                return false;
            }
            AICombatBoss.TryGetSpec((int)wantItem, out var mobileSpec);
            if (EvaluateMobileBossOutOfView(server, wantItem, in mobileSpec, s, pos, now, out _) == MobileBossOutOfViewMode.TimedOut)
            {
                why = s.StalledWhy;
                kind = s.StalledKind != StepWhy.None ? s.StalledKind : AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.AmbushTimeout);
                return true;
            }
            return false;
        }

        if (dist > ArriveCheckRadius || !AIVision.CanSee(pos, (float2)s.Target))
        {
            s.EmptySince = -1f;
            return false;
        }
        if (FindLiveBossNear(server, pos, s.Target, wantItem, out _, out ObjectID liveId, out float3 livePos, out int2 arenaTile, out ObjectID unsupportedId))
        {
            bool liveMobile = AICombatBoss.IsMobileSingle((int)liveId);
            s.ArenaTile = liveMobile ? int2.zero : arenaTile;
            s.HasArenaTile = true;
            NoteBossSeenAlive(liveId, liveMobile ? livePos : new float3(arenaTile.x, livePos.y, arenaTile.y));
            s.EmptySince = -1f;
            return false;
        }
        if (g.item == ObjectID.None && unsupportedId != ObjectID.None)
        {
            s.WaitingAmbushOrIntercept = false;
            s.StalledWhy = UnsupportedBossText(unsupportedId.ToString());
            s.StalledKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.UnsupportedBoss);
            RecordEnd(s, "blocked", s.StalledWhy, unsupportedId, AIGoals.PeekGoalRevision());
            why = s.StalledWhy;
            kind = s.StalledKind;
            return true;
        }
        if (AdvanceEmptyCheck(g, s, now))
        {
            why = s.StalledWhy;
            kind = s.StalledKind != StepWhy.None ? s.StalledKind : AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.BossAbsent);
            return true;
        }
        return false;
    }

    public static string StallNote(World server, Entity player)
    {
        var s = PeekState();
        if (s == null) return "";
        if (!string.IsNullOrEmpty(s.StalledWhy)) return s.StalledWhy;
        return s.LastWhy ?? "";
    }

    public static List<string> CanDoTargets(World server)
    {
        try
        {
            return AIReportWorldGather.HuntTargetsFromBossPlaces(AIReportWorldGather.CaptureBossPlaces(server));
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("bosshunt: can_do targets failed", e);
            return new List<string>();
        }
    }

    private static string TargetLabel(AIGoal g, State s)
        => g.item != ObjectID.None ? $"보스 {g.item} ({s.Target.x},{s.Target.y})" : $"보스 자리 ({s.Target.x},{s.Target.y})";

    private static bool AdvanceEmptyCheck(AIGoal g, State s, float now)
    {
        if (s.EmptySince < 0f) s.EmptySince = now;
        if (now - s.EmptySince < EmptyConfirmSeconds) return false;
        MarkMissingStalled(g, s);
        return true;
    }

    private static bool AdvanceMobileBossWaitTimeout(ObjectID bossId, in BossSpec spec, State s, float now)
    {
        if (spec.AmbushWaitSeconds <= 0f || AIBrain.InCombatNow)
        {
            s.EmptySince = -1f;
            return false;
        }
        if (s.EmptySince < 0f) s.EmptySince = now;
        float waitSec = spec.AmbushWaitSeconds;
        if (now - s.EmptySince < waitSec) return false;
        AIMemory.ForgetBossById(bossId);
        string bossLabel = !string.IsNullOrEmpty(spec.Name) ? spec.Name : bossId.ToString();
        s.WaitingAmbushOrIntercept = false;
        s.StalledWhy = $"{waitSec:F0}초 동안 {bossLabel}을(를) 만나지 못함 — 이미 처치되었거나 경로 밖 좌표일 수 있음";
        s.StalledKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.AmbushTimeout);
        RecordEnd(s, "blocked", s.StalledWhy, bossId, AIGoals.PeekGoalRevision());
        AIPlayerSpikeMod.Log($"BOSSHUNT: {bossLabel} unseen for {waitSec:F0}s near ({s.Target.x},{s.Target.y}) — forgotten and stalled");
        AIGoals.CheckSoon();
        return true;
    }

    private static void MarkMissingStalled(AIGoal g, State s)
    {
        int forgetRadius = g.item == ObjectID.None ? AIBossMemRules.AbsentForgetRadius : ForgetRadius;
        AIMemory.ForgetBossNear(g.item, s.Target, forgetRadius);
        s.WaitingAmbushOrIntercept = false;
        s.StalledWhy = g.item != ObjectID.None
            ? $"그 자리({s.Target.x},{s.Target.y})에 해당 보스({g.item})가 없음"
            : $"그 자리({s.Target.x},{s.Target.y})에 해당 보스가 없음";
        s.StalledKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.BossAbsent);
        RecordEnd(s, "blocked", s.StalledWhy, EffectiveBossId(g, s), AIGoals.PeekGoalRevision());
        AIPlayerSpikeMod.Log($"BOSSHUNT: boss absent at ({s.Target.x},{s.Target.y}) for {EmptyConfirmSeconds:F0}s — forgotten (r={forgetRadius}) and stalled");
        AIExperience.BossAbsent(EffectiveBossId(g, s), s.Target);
        AIGoals.CheckSoon();
    }

    private static bool FindLiveBossNear(World server, float3 pos, int2 target, ObjectID wantItem, out Entity liveEntity, out ObjectID liveId, out float3 livePos, out int2 arenaTile, out ObjectID unsupportedId)
    {
        liveEntity = Entity.Null;
        liveId = ObjectID.None;
        livePos = float3.zero;
        arenaTile = target;
        unsupportedId = ObjectID.None;
        float bestDist = float.MaxValue;
        float bestUnsupportedDist = float.MaxValue;
        bool arrivedAtTarget = math.distance(pos.xz, (float2)target) <= ArriveCheckRadius;
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(
            ComponentType.ReadOnly<BossCD>(),
            ComponentType.ReadOnly<HealthCD>(),
            ComponentType.ReadOnly<LocalTransform>(),
            ComponentType.ReadOnly<ObjectDataCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        using (var hps = q.ToComponentDataArray<HealthCD>(Allocator.Temp))
        using (var trs = q.ToComponentDataArray<LocalTransform>(Allocator.Temp))
        using (var ods = q.ToComponentDataArray<ObjectDataCD>(Allocator.Temp))
        {
            for (int i = 0; i < ents.Length; i++)
            {
                if (hps[i].health <= 0) continue;
                var e = ents[i];
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                var id = ods[i].objectID;
                if (id == ObjectID.None) continue;
                float3 bp = trs[i].Position;
                float distToMe = math.distance(pos.xz, bp.xz);
                float distToTarget = math.distance((float2)target, bp.xz);
                bool mobileBoss = AICombatBoss.IsMobileSingle((int)id) && wantItem == id;
                if (!mobileBoss && distToTarget > TargetMatchRadius) continue;
                bool visibleOrNear = mobileBoss
                    ? (AIVision.CanSee(pos, bp.xz) || distToMe <= LiveConfirmRadius)
                    : (AIVision.CanSee(pos, bp.xz)
                        || distToMe <= ArriveCheckRadius + 10f
                        || (arrivedAtTarget && distToTarget <= LiveConfirmRadius));
                if (!visibleOrNear) continue;

                bool supported = AICombatBoss.IsSupported((int)id);
                float rankDist = mobileBoss ? distToMe : distToTarget;
                if (supported && (wantItem == ObjectID.None || wantItem == id))
                {
                    if (rankDist < bestDist)
                    {
                        bestDist = rankDist;
                        liveEntity = e;
                        liveId = id;
                        livePos = bp;
                        arenaTile = AICombatBoss.IsMobileSingle((int)id)
                            ? int2.zero
                            : AICombatBossRead.ResolveBossArenaTile(server, e, bp);
                    }
                }
                else if (!supported && distToTarget < bestUnsupportedDist)
                {
                    bestUnsupportedDist = distToTarget;
                    unsupportedId = id;
                }
            }
        }
        return liveId != ObjectID.None;
    }
}
