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
    public const int DefaultMaxBodyStucks = 10;
    public const float StuckProgressDistance = 0.4f;

    // Resets obstacle and body stuck counters when movement reaches StuckProgressDistance.
    public static bool ResetStucksOnProgress(float movedDist, ref int consecutiveStucks, ref int bodyStucks)
    {
        if (movedDist < StuckProgressDistance) return false;
        consecutiveStucks = 0;
        bodyStucks = 0;
        return true;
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
