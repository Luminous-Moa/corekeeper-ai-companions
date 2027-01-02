// Pure walk-step rules: walk status, hard timeout policy, directional stuck memory, default stuck cap, leaf collision check, door-aware arrival, and BaseDig end classification.
using System;
using System.Collections.Generic;

public enum WalkStatus { Moving, Arrived, Failed }

public readonly struct WalkStuckEdge : IEquatable<WalkStuckEdge>
{
    public readonly int FromX, FromY, ToX, ToY;

    public WalkStuckEdge(int fromX, int fromY, int toX, int toY)
    {
        FromX = fromX;
        FromY = fromY;
        ToX = toX;
        ToY = toY;
    }

    public bool Equals(WalkStuckEdge other)
        => FromX == other.FromX && FromY == other.FromY && ToX == other.ToX && ToY == other.ToY;

    public override bool Equals(object obj) => obj is WalkStuckEdge e && Equals(e);
    public override int GetHashCode() => unchecked((((FromX * 397 ^ FromY) * 397 ^ ToX) * 397) ^ ToY);
}

// Short-lived directional blocked-edge memory for local obstacle detours.
public sealed class WalkStuckMemory
{
    public const float DefaultTtlSeconds = 12f;
    public const int DefaultClearDist = 2;

    private readonly Dictionary<WalkStuckEdge, float> _blocked = new Dictionary<WalkStuckEdge, float>();

    public int Count => _blocked.Count;

    public void BlockEdge(int fromX, int fromY, int toX, int toY, float now, float ttlSeconds = DefaultTtlSeconds)
    {
        if (fromX == toX && fromY == toY) return;
        float ttl = ttlSeconds > 0f ? ttlSeconds : DefaultTtlSeconds;
        float until = now + ttl;
        var key = new WalkStuckEdge(fromX, fromY, toX, toY);
        if (_blocked.TryGetValue(key, out float prev) && prev >= until) return;
        _blocked[key] = until;
    }

    public bool IsEdgeBlocked(int fromX, int fromY, int toX, int toY, float now)
    {
        var key = new WalkStuckEdge(fromX, fromY, toX, toY);
        if (!_blocked.TryGetValue(key, out float until)) return false;
        if (now >= until)
        {
            _blocked.Remove(key);
            return false;
        }
        return true;
    }

    public bool HasActiveFrom(int fromX, int fromY, float now)
    {
        PruneExpired(now);
        foreach (var kv in _blocked)
            if (kv.Key.FromX == fromX && kv.Key.FromY == fromY) return true;
        return false;
    }

    public bool HasAnyActive(float now)
    {
        PruneExpired(now);
        return _blocked.Count > 0;
    }

    public void ClearFarFrom(int curX, int curY, int maxDist = DefaultClearDist)
    {
        if (_blocked.Count == 0) return;
        List<WalkStuckEdge> drop = null;
        foreach (var kv in _blocked)
        {
            int dist = Math.Max(Math.Abs(kv.Key.FromX - curX), Math.Abs(kv.Key.FromY - curY));
            if (dist >= maxDist)
            {
                if (drop == null) drop = new List<WalkStuckEdge>();
                drop.Add(kv.Key);
            }
        }
        if (drop != null)
            for (int i = 0; i < drop.Count; i++) _blocked.Remove(drop[i]);
    }

    public void PruneExpired(float now)
    {
        if (_blocked.Count == 0) return;
        List<WalkStuckEdge> drop = null;
        foreach (var kv in _blocked)
        {
            if (now >= kv.Value)
            {
                if (drop == null) drop = new List<WalkStuckEdge>();
                drop.Add(kv.Key);
            }
        }
        if (drop != null)
            for (int i = 0; i < drop.Count; i++) _blocked.Remove(drop[i]);
    }

    public void ClearAll() => _blocked.Clear();
}

// Short-lived per-agent memory of recently stuck directional edges carried across walk restarts.
public sealed class RecentStuckEdgeMemory
{
    public const float DefaultTtlSeconds = 18f;
    private const int MaxEdgesPerAgent = 16;
    private const int MaxAgents = 64;

    private string _world = "";
    private readonly Dictionary<string, Dictionary<WalkStuckEdge, float>> _byAgent =
        new Dictionary<string, Dictionary<WalkStuckEdge, float>>(StringComparer.Ordinal);

    public void Record(string agentId, int fromX, int fromY, int toX, int toY, float now, float ttlSeconds = DefaultTtlSeconds)
    {
        if (fromX == toX && fromY == toY) return;
        string id = agentId ?? "";
        float ttl = ttlSeconds > 0f ? ttlSeconds : DefaultTtlSeconds;
        float until = now + ttl;
        if (!_byAgent.TryGetValue(id, out var edges))
        {
            if (_byAgent.Count >= MaxAgents) PruneAll(now);
            if (_byAgent.Count >= MaxAgents) _byAgent.Clear();
            _byAgent[id] = edges = new Dictionary<WalkStuckEdge, float>();
        }
        PruneMap(edges, now);
        var key = new WalkStuckEdge(fromX, fromY, toX, toY);
        if (edges.TryGetValue(key, out float prev) && prev >= until) return;
        if (!edges.ContainsKey(key) && edges.Count >= MaxEdgesPerAgent)
        {
            WalkStuckEdge oldest = default;
            float minUntil = float.MaxValue;
            foreach (var kv in edges)
            {
                if (kv.Value < minUntil) { minUntil = kv.Value; oldest = kv.Key; }
            }
            if (minUntil < float.MaxValue) edges.Remove(oldest);
        }
        edges[key] = until;
    }

    // Copies unexpired nearby stuck edges into target; edges that fail stillBlocked are pruned immediately.
    public int CopyTo(
        string agentId,
        int curX,
        int curY,
        float now,
        WalkStuckMemory target,
        int maxDist = WalkStuckMemory.DefaultClearDist,
        Func<int, int, int, int, bool> stillBlocked = null)
    {
        if (target == null) return 0;
        string id = agentId ?? "";
        if (!_byAgent.TryGetValue(id, out var edges) || edges.Count == 0) return 0;
        PruneMap(edges, now);
        if (edges.Count == 0)
        {
            _byAgent.Remove(id);
            return 0;
        }
        int copied = 0;
        List<WalkStuckEdge> cleared = null;
        foreach (var kv in edges)
        {
            int dist = Math.Max(Math.Abs(kv.Key.FromX - curX), Math.Abs(kv.Key.FromY - curY));
            if (dist >= maxDist) continue;
            float rem = kv.Value - now;
            if (rem <= 0f) continue;
            if (stillBlocked != null && !stillBlocked(kv.Key.FromX, kv.Key.FromY, kv.Key.ToX, kv.Key.ToY))
            {
                if (cleared == null) cleared = new List<WalkStuckEdge>();
                cleared.Add(kv.Key);
                continue;
            }
            target.BlockEdge(kv.Key.FromX, kv.Key.FromY, kv.Key.ToX, kv.Key.ToY, now, rem);
            copied++;
        }
        if (cleared != null)
        {
            for (int i = 0; i < cleared.Count; i++) edges.Remove(cleared[i]);
            if (edges.Count == 0) _byAgent.Remove(id);
        }
        return copied;
    }

    public int CountFor(string agentId, float now)
    {
        string id = agentId ?? "";
        if (!_byAgent.TryGetValue(id, out var edges)) return 0;
        PruneMap(edges, now);
        if (edges.Count == 0)
        {
            _byAgent.Remove(id);
            return 0;
        }
        return edges.Count;
    }

    // Clears all agents when the world changes; within the same world, clears only the specified agent.
    public void ResetForMember(string worldId, string agentId)
    {
        string w = worldId ?? "";
        if (_world != w)
        {
            _world = w;
            _byAgent.Clear();
            return;
        }
        _byAgent.Remove(agentId ?? "");
    }

    public void ClearAgent(string agentId) => _byAgent.Remove(agentId ?? "");

    public void ClearAll()
    {
        _byAgent.Clear();
        _world = "";
    }

    private void PruneAll(float now)
    {
        List<string> empty = null;
        foreach (var kv in _byAgent)
        {
            PruneMap(kv.Value, now);
            if (kv.Value.Count == 0)
            {
                if (empty == null) empty = new List<string>();
                empty.Add(kv.Key);
            }
        }
        if (empty != null)
            for (int i = 0; i < empty.Count; i++) _byAgent.Remove(empty[i]);
    }

    private static void PruneMap(Dictionary<WalkStuckEdge, float> map, float now)
    {
        if (map.Count == 0) return;
        List<WalkStuckEdge> drop = null;
        foreach (var kv in map)
        {
            if (now >= kv.Value)
            {
                if (drop == null) drop = new List<WalkStuckEdge>();
                drop.Add(kv.Key);
            }
        }
        if (drop != null)
            for (int i = 0; i < drop.Count; i++) map.Remove(drop[i]);
    }
}

public enum BodyStuckAction { Wait, Detour, Fail }

public readonly struct StallPolicy
{
    public readonly float HardTimeoutSeconds;
    public readonly string TimeoutReason;
    public readonly string TimeoutReasonShape;

    public StallPolicy(float hardTimeoutSeconds, string timeoutReason = null, string timeoutReasonShape = null)
    {
        HardTimeoutSeconds = hardTimeoutSeconds > 0f ? hardTimeoutSeconds : 0f;
        TimeoutReason = !string.IsNullOrEmpty(timeoutReason)
            ? timeoutReason
            : HardTimeoutSeconds > 0f ? $"{(int)Math.Round(HardTimeoutSeconds)}초 안에 못 감" : "시간 초과";
        TimeoutReasonShape = !string.IsNullOrEmpty(timeoutReasonShape)
            ? timeoutReasonShape
            : !string.IsNullOrEmpty(timeoutReason)
                ? timeoutReason
                : HardTimeoutSeconds > 0f ? "#초 안에 못 감" : "시간 초과";
    }

    public bool HasHardTimeout => HardTimeoutSeconds > 0f;
    public static readonly StallPolicy Default = default;
    public static StallPolicy HardSeconds(float seconds, string reason = null, string reasonShape = null) => new StallPolicy(seconds, reason, reasonShape);
}

public enum BaseDigJobEnd { StillOpen, DoneOrSeal, StoppedSkipped, StoppedOther }

public readonly struct BaseDigResult
{
    public readonly bool Failed;
    public readonly bool CarryWalk;
    public readonly string Reason;

    public BaseDigResult(bool failed, bool carryWalk, string reason)
    {
        Failed = failed;
        CarryWalk = carryWalk;
        Reason = reason ?? "";
    }
}

public static class AIWalkStepRules
{
    public const int DefaultMaxStucks = 5;
    public const int DefaultMaxBodyStucks = 6;
    public const float StuckProgressDistance = 0.4f;
    public const float StuckAnchorEscapeDistance = 1.2f;
    public const float StuckTargetGainDistance = 0.6f;
    public const float BodyBypassEdgeTtlSeconds = 8f;
    public const float ImmobileEnemySpeedThreshold = 0.01f;

    // Resets obstacle and body stuck counters only after escaping the first stuck anchor or reducing goal distance.
    public static bool ResetStucksOnRealProgress(
        float distFromAnchor,
        float targetDistReduction,
        ref int consecutiveStucks,
        ref int bodyStucks)
    {
        bool escapedAnchor = !float.IsNaN(distFromAnchor) && distFromAnchor >= StuckAnchorEscapeDistance;
        bool gainedTarget = !float.IsNaN(targetDistReduction) && targetDistReduction >= StuckTargetGainDistance;
        if (!escapedAnchor && !gainedTarget) return false;
        consecutiveStucks = 0;
        bodyStucks = 0;
        return true;
    }

    // Decides whether a body-blocked stuck fails at the cap, detours via a side tile with a verified bypass path, or waits.
    public static BodyStuckAction DecideBodyStuck(
        bool hasOpenEscape,
        bool hasBypassPath,
        ref int bodyStucks,
        out SkillEnd failCode,
        int maxBodyStucks = DefaultMaxBodyStucks)
    {
        bodyStucks++;
        if (bodyStucks >= maxBodyStucks)
        {
            failCode = SkillEnd.Stuck;
            return BodyStuckAction.Fail;
        }
        failCode = SkillEnd.None;
        return hasOpenEscape && hasBypassPath ? BodyStuckAction.Detour : BodyStuckAction.Wait;
    }

    // Identifies living, non-destroyed EnemyCD entities that have neither base movement speed nor alternative movement components.
    public static bool IsImmobileEnemy(
        bool isEnemy,
        bool isDestroyed,
        bool hasHealth,
        int health,
        bool hasMoveSpeed,
        float originalSpeed,
        bool hasAltMovement)
    {
        if (!isEnemy || isDestroyed || hasAltMovement) return false;
        if (hasHealth && health <= 0) return false;
        if (!hasMoveSpeed) return true;
        return float.IsNaN(originalSpeed) || originalSpeed <= ImmobileEnemySpeedThreshold;
    }

    // Records a consecutive obstacle stuck and fails with SkillEnd.Stuck once maxStucks is reached.
    public static bool ShouldFailStuck(
        ref int consecutiveStucks,
        out SkillEnd failCode,
        int maxStucks = DefaultMaxStucks)
    {
        consecutiveStucks++;
        if (consecutiveStucks >= maxStucks)
        {
            failCode = SkillEnd.Stuck;
            return true;
        }
        failCode = SkillEnd.None;
        return false;
    }

    // Determines whether any solid leaf of an object's collider collides with any solid leaf of the player's collider.
    public static bool ObjectCollidesWithPlayer(
        IList<AICritterWalk.Leaf> playerLeaves,
        IList<AICritterWalk.Leaf> objLeaves,
        Func<AICritterWalk.Leaf, AICritterWalk.Leaf, bool> enabled,
        out bool fallback)
    {
        fallback = false;
        if (objLeaves == null || objLeaves.Count == 0)
        {
            fallback = true;
            return true;
        }
        bool anyObjSolid = false;
        for (int i = 0; i < objLeaves.Count; i++)
        {
            if (objLeaves[i].Solid) { anyObjSolid = true; break; }
        }
        if (!anyObjSolid) return false;
        bool anyPlayerSolid = false;
        if (playerLeaves != null)
        {
            for (int i = 0; i < playerLeaves.Count; i++)
            {
                if (playerLeaves[i].Solid) { anyPlayerSolid = true; break; }
            }
        }
        if (!anyPlayerSolid)
        {
            fallback = true;
            return true;
        }
        return AICritterWalk.Blocks(playerLeaves, objLeaves, enabled);
    }

    // Arrival is allowed once reached, unless an active door step holds the door open without bypass.
    public static bool CanArrive(bool reached, bool holdsDoor, bool bypassDoorWait = false)
        => reached && (!holdsDoor || bypassDoorWait);

    // Strictly greater than the configured limit triggers the hard timeout.
    public static bool HardTimeoutReached(in StallPolicy policy, float elapsedSeconds)
        => policy.HasHardTimeout && elapsedSeconds > policy.HardTimeoutSeconds;

    // Drops a skill's frame input when that skill was stopped, replaced, or transitioned into/out of a closing tail before Emit.
    public static bool ShouldDropFrameInput(bool hadSkill, bool sameSkill, bool running, bool tailBefore, bool tailAfter)
        => hadSkill && (!sameSkill || !running || tailBefore != tailAfter);

    public static bool ShouldNotifyMoveHeld(float rawX, float rawY, float filteredX, float filteredY)
        => rawX * rawX + rawY * rawY >= 1e-6f && filteredX * filteredX + filteredY * filteredY < 1e-6f;

    public static float ClampHoldDelta(float dt) => dt <= 0f ? 0f : Math.Min(dt, 0.25f);

    // Classifies whether a child walk failure belongs to walk/route failure (including Tunnel plan failures) vs non-walk execution failure.
    public static bool IsErrandWalkFailure(bool walkOwnsReason, SkillEnd end, WalkStop stop)
        => walkOwnsReason || AIOutcomes.NoPath(end) || stop != WalkStop.None;

    // Maps a BasePlanDig job's current state into BaseDigJobEnd for outcome classification.
    public static BaseDigJobEnd JobEndOf(bool open, string phase, string state, string stopWhy)
    {
        if (open && phase == "dig") return BaseDigJobEnd.StillOpen;
        if (state == "stopped")
            return stopWhy == "skipped" ? BaseDigJobEnd.StoppedSkipped : BaseDigJobEnd.StoppedOther;
        if (state == "done" || (open && phase != "dig")) return BaseDigJobEnd.DoneOrSeal;
        return BaseDigJobEnd.StoppedOther;
    }

    // Formats the 6-tile turn limit summary separating direct digs from already-open tiles.
    public static string TurnLimitText(int dugByMe, int done)
        => dugByMe == done ? $"한 차례 {dugByMe}칸 캠"
            : dugByMe > 0 ? $"한 차례 {dugByMe}칸 캠 · 이미 열린 {done - dugByMe}칸 정리"
            : $"이미 열린 {done}칸 정리";

    // Classifies BaseDig completion from direct digs, walk failures, and job end state.
    public static BaseDigResult BaseDigOutcome(int dugByMe, bool hadWalkFail, BaseDigJobEnd jobEnd,
        string nextWhy, string lastWalkReason, bool waitingOnly = true)
    {
        string why = nextWhy ?? "";
        string walkWhy = lastWalkReason ?? "";

        if (dugByMe <= 0)
        {
            if (hadWalkFail)
                return new BaseDigResult(true, true, walkWhy);
            if (jobEnd == BaseDigJobEnd.StoppedSkipped)
                return new BaseDigResult(true, false, "캐지 못하고 일감 중단(전부 보호·건너뜀)");
            if (jobEnd == BaseDigJobEnd.DoneOrSeal)
                return new BaseDigResult(false, false, "일감 끝(이미 열려 완료)");
            if (jobEnd == BaseDigJobEnd.StillOpen)
                return new BaseDigResult(false, false, waitingOnly && why == "지금 캘 칸 없음" ? "지금 캘 칸 없음(보류·대기 중)" : why);
            return new BaseDigResult(false, false, why);
        }

        if (hadWalkFail)
            return new BaseDigResult(false, false, $"{dugByMe}칸 캠 · 나머지 막힘({walkWhy})");

        if (jobEnd == BaseDigJobEnd.StillOpen && waitingOnly && why == "지금 캘 칸 없음")
            return new BaseDigResult(false, false, "지금 캘 칸 없음(보류·대기 중)");

        return new BaseDigResult(false, false, why);
    }
}
