// Unity-free movement boundary arbiter types, cooldown/budget book, JSON wire contract, safety gate, and deterministic fallback.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public enum MoveTacticBlock : byte
{
    None = 0,
    DetourDry = 1,
    BreachFloor = 2,
    DigThrough = 3,
    SkipExit = 4,
    ReplanUpper = 5,
    HoeFloor = 6,
    FledPush = 7,
    FledWait = 8,
}

public enum MoveTacticTrigger : byte
{
    None = 0,
    HazardExitBounce = 1,
    HazardPathBlocked = 2,
    WallCapVsDetour = 3,
    MoveOscillation = 4,
    BlockFailedRetry = 5,
    FledZoneBlocked = 6,
}

public enum MoveTacticAskGate : byte
{
    Allowed = 0,
    WaitGap = 1,
    FuseSameSpot = 2,
    FuseNoProgress = 3,
    BridgeOffline = 4,
}

public struct MoveTacticSnapshot
{
    public string Member;
    public string World;
    public int AskId;
    public int GoalRev;
    public int LimitMs;
    public MoveTacticTrigger Trigger;

    public string GoalKind;
    public string GoalLabel;
    public float GoalDist;
    public bool GoalWalkOnly;

    public int MeHp;
    public int MeMaxHp;
    public int MeHpPct;
    public int MePotions;
    public int MeHealFoods;
    public int MePickDmg;
    public int MePickDurPct;
    public bool MeCanMine;
    public bool MeHasHoe, HoePresent, DetourConfirmed;
    public int MeHoeSize, MeHoeDurPct, HoeTiles, HoeEstPresses, FloorBreachDmg;
    public bool FledPresent, FledHadDown, FledGateOpen;
    public int FledSpotId, FledFlights;
    public CombatFleeCause FledKind;
    public float FledDeferLeftSec, FledDistToBase;

    public bool FloorPresent;
    public string FloorKind;
    public int FloorTiles;
    public int FloorTickDmg;
    public int FloorRouteSteps;

    public bool DetourPresent;
    public int DetourSteps;
    public int DetourExtraSteps;
    public int DetourFloorTiles;

    public bool DigPresent;
    public int DigSteps;
    public int DigWalls;
    public int DigWallCap;
    public int DigEstHits;
    public int DigFloorTiles;
    public bool DigExplosive;

    public int OtherDryExits;

    public int RecentBounces;
    public float RecentWindowSec;
    public MoveTacticBlock PrevBlock;
    public string PrevFailedWhy;

    public byte AllowedMask;
}

public sealed class MoveTacticReply
{
    public bool Ok;
    public int AskId;
    public int GoalRev;
    public MoveTacticBlock Block;
    public int HoldSec;
    public string Why = "";
    public string Error = "";
    public string Detail = "";
    public string Way = "";
    public string Model = "";
    public int Ms;
    public long HttpStatus = 200;
}

public struct MoveTacticActiveState
{
    public MoveTacticBlock Block;
    public float Until;
    public float StartedAt;
    public int AskId;
    public int GoalRev;
    public bool FromBridge;
    public string Reason;
    public int FledSpotId;
    public string BouncedKey;

    public bool IsActive(float now) => Block != MoveTacticBlock.None && now < Until;
}

public sealed class MoveTacticBook
{
    public const float MinCallGapSeconds = 3f;
    public const float FallbackCooldownSeconds = 3f;
    public const int SameSpotRadius = 8;
    public const int MaxCallsSameSpot = 4;
    public const int MaxCallsWithoutProgress = 5;
    public const float ProgressGainTiles = 12f;
    public const float HoeFloorMaxSeconds = 25f;
    public const float FledPushMaxSeconds = 20f;
    public const float FledWaitMaxSeconds = 15f;
    public const float DetourDryExploreMaxSeconds = 25f;
    public const int RequestLimitMs = 10000;
    public const float RequestTimeoutSeconds = 10f;
    public const int DefaultHoldSeconds = 6;
    public const int MinHoldSeconds = 4;
    public const int MaxHoldSeconds = 8;
    public const float BlockFailMemorySeconds = 20f;

    public enum ReplyOutcome : byte
    {
        IgnoredStale = 0,
        IgnoredCancelled = 1,
        Accepted = 2,
        FailedFallback = 3,
    }

    public int LastAskId { get; private set; }
    public bool HasPending { get; private set; }
    public bool PendingCancelled { get; private set; }
    public int PendingAskId { get; private set; }
    public int PendingGoalRev { get; private set; }
    public string PendingWorldGuid { get; private set; } = "";
    public string PendingApproachKey { get; private set; } = "";
    public float PendingSentAt { get; private set; } = -999f;
    public MoveTacticTrigger PendingTrigger { get; private set; }
    public byte PendingAllowedMask { get; private set; }

    public float NextAllowedAt { get; private set; } = -999f;
    public float FallbackCooldownUntil { get; private set; } = -999f;

    public int CallsGoalRev { get; private set; } = -1;
    public bool HasLastCallSpot { get; private set; }
    public int LastCallX { get; private set; }
    public int LastCallY { get; private set; }
    public int CallsAtSameSpot { get; private set; }
    public int CallsWithoutProgress { get; private set; }
    public bool HasProgressBaseline { get; private set; }
    public bool ProgressBaselineHasDest { get; private set; }
    public float BestGoalDist { get; private set; } = -1f;
    public int StreakStartX { get; private set; }
    public int StreakStartY { get; private set; }

    public int FuseReplanSentRev { get; private set; } = -1;
    public MoveTacticBlock LastFailedBlock { get; private set; }
    public string LastFailedWhy { get; private set; } = "";
    public float LastFailedAt { get; private set; } = -999f;
    private readonly float[] _blockFailedAt = { -999f, -999f, -999f, -999f, -999f, -999f, -999f, -999f, -999f };

    public void Reset()
    {
        LastAskId = 0;
        DropPending();
        PendingCancelled = false;
        NextAllowedAt = -999f;
        FallbackCooldownUntil = -999f;
        CallsGoalRev = -1;
        HasLastCallSpot = false;
        LastCallX = 0;
        LastCallY = 0;
        CallsAtSameSpot = 0;
        CallsWithoutProgress = 0;
        HasProgressBaseline = false;
        ProgressBaselineHasDest = false;
        BestGoalDist = -1f;
        StreakStartX = 0;
        StreakStartY = 0;
        FuseReplanSentRev = -1;
        ClearAllFailures();
    }

    public void DropPending()
    {
        HasPending = false;
        PendingAskId = 0;
        PendingGoalRev = 0;
        PendingWorldGuid = "";
        PendingApproachKey = "";
        PendingSentAt = -999f;
        PendingTrigger = MoveTacticTrigger.None;
        PendingAllowedMask = 0;
    }

    public void CancelPending()
    {
        if (HasPending) PendingCancelled = true;
        DropPending();
    }

    public void ClearLastFailure()
    {
        LastFailedBlock = MoveTacticBlock.None;
        LastFailedWhy = "";
        LastFailedAt = -999f;
    }

    public void ClearAllFailures()
    {
        ClearLastFailure();
        for (int i = 0; i < _blockFailedAt.Length; i++)
            _blockFailedAt[i] = -999f;
    }

    public void RecordBlockFailed(MoveTacticBlock block, string why, float now)
    {
        if (block == MoveTacticBlock.None) return;
        int idx = (int)block;
        if (idx >= 0 && idx < _blockFailedAt.Length) _blockFailedAt[idx] = now;
        LastFailedBlock = block;
        LastFailedWhy = why ?? "";
        LastFailedAt = now;
    }

    public bool HasRecentFailure(float now)
        => LastFailedBlock != MoveTacticBlock.None && now - LastFailedAt <= BlockFailMemorySeconds;

    public bool HasRecentBlockFailure(MoveTacticBlock block, float now)
    {
        int idx = (int)block;
        return block != MoveTacticBlock.None && idx >= 0 && idx < _blockFailedAt.Length
            && now - _blockFailedAt[idx] <= BlockFailMemorySeconds;
    }

    public bool IsSameSpot(int x, int y)
        => HasLastCallSpot && Math.Abs(x - LastCallX) <= SameSpotRadius && Math.Abs(y - LastCallY) <= SameSpotRadius;

    private bool HasProgressReset(int curX, int curY, bool hasDest, float goalDist)
    {
        if (!HasProgressBaseline) return true;
        if (ProgressBaselineHasDest != hasDest) return true;
        if (hasDest)
            return !float.IsNaN(goalDist) && !float.IsInfinity(goalDist) && goalDist <= BestGoalDist - ProgressGainTiles;
        return Math.Max(Math.Abs(curX - StreakStartX), Math.Abs(curY - StreakStartY)) >= ProgressGainTiles;
    }

    public MoveTacticAskGate CheckAskGate(int goalRev, int curX, int curY, bool hasDest, float goalDist, float now, bool bridgeUsable = true)
    {
        if (!bridgeUsable) return MoveTacticAskGate.BridgeOffline;
        if (HasPending) return MoveTacticAskGate.WaitGap;
        if (CallsGoalRev == goalRev)
        {
            if (IsSameSpot(curX, curY) && CallsAtSameSpot >= MaxCallsSameSpot)
                return MoveTacticAskGate.FuseSameSpot;
            if (CallsWithoutProgress >= MaxCallsWithoutProgress && !HasProgressReset(curX, curY, hasDest, goalDist))
                return MoveTacticAskGate.FuseNoProgress;
        }
        if (now < NextAllowedAt) return MoveTacticAskGate.WaitGap;
        return MoveTacticAskGate.Allowed;
    }

    public bool CanBypassReplanGapForFuse(int goalRev) => FuseReplanSentRev != goalRev;
    public void NoteFuseReplanSent(int goalRev) { FuseReplanSentRev = goalRev; }

    public bool CanUseFallback(float now) => now >= FallbackCooldownUntil;
    public void NoteFallbackUsed(float now) { FallbackCooldownUntil = now + FallbackCooldownSeconds; }

    public int BeginRequest(
        float now,
        int goalRev,
        string worldGuid,
        string approachKey,
        int curX,
        int curY,
        MoveTacticTrigger trigger,
        byte allowedMask,
        bool hasDest = false,
        float goalDist = 0f)
    {
        if (CallsGoalRev != goalRev)
        {
            CallsGoalRev = goalRev;
            CallsAtSameSpot = 0;
            HasLastCallSpot = false;
            CallsWithoutProgress = 0;
            HasProgressBaseline = false;
            ProgressBaselineHasDest = false;
            BestGoalDist = -1f;
            StreakStartX = 0;
            StreakStartY = 0;
            ClearAllFailures();
        }
        else if (!IsSameSpot(curX, curY))
        {
            CallsAtSameSpot = 0;
        }
        if (HasProgressReset(curX, curY, hasDest, goalDist))
        {
            CallsWithoutProgress = 0;
            HasProgressBaseline = true;
            ProgressBaselineHasDest = hasDest;
            BestGoalDist = hasDest ? Math.Max(0f, goalDist) : -1f;
            StreakStartX = curX;
            StreakStartY = curY;
        }
        CallsAtSameSpot++;
        CallsWithoutProgress++;
        LastCallX = curX;
        LastCallY = curY;
        HasLastCallSpot = true;
        HasPending = true;
        PendingCancelled = false;
        PendingAskId = ++LastAskId;
        PendingGoalRev = goalRev;
        PendingWorldGuid = worldGuid ?? "";
        PendingApproachKey = approachKey ?? "";
        PendingSentAt = now;
        PendingTrigger = trigger;
        PendingAllowedMask = allowedMask;
        NextAllowedAt = now + MinCallGapSeconds;
        return PendingAskId;
    }

    public bool IsTimedOut(float now) => HasPending && now - PendingSentAt >= RequestTimeoutSeconds;

    public static int ClampHold(int holdSec)
    {
        if (holdSec <= 0) return DefaultHoldSeconds;
        if (holdSec < MinHoldSeconds) return MinHoldSeconds;
        if (holdSec > MaxHoldSeconds) return MaxHoldSeconds;
        return holdSec;
    }

    public ReplyOutcome TakeReply(
        MoveTacticReply reply,
        int curGoalRev,
        string curWorldGuid,
        string curApproachKey,
        byte curAllowedMask,
        float now,
        out MoveTacticBlock block,
        out int holdSec,
        out string reason)
    {
        block = MoveTacticBlock.None;
        holdSec = 0;
        reason = "";

        if (PendingCancelled)
        {
            PendingCancelled = false;
            DropPending();
            reason = "cancelled";
            return ReplyOutcome.IgnoredCancelled;
        }
        if (!HasPending)
        {
            reason = "no-pending";
            return ReplyOutcome.IgnoredStale;
        }

        string wg = curWorldGuid ?? "";
        string ak = curApproachKey ?? "";
        if (curGoalRev != PendingGoalRev
            || !string.Equals(wg, PendingWorldGuid, StringComparison.Ordinal)
            || !string.Equals(ak, PendingApproachKey, StringComparison.Ordinal))
        {
            DropPending();
            reason = "stale-key";
            return ReplyOutcome.IgnoredStale;
        }

        if (IsTimedOut(now))
        {
            DropPending();
            reason = "timeout";
            return ReplyOutcome.FailedFallback;
        }

        if (reply != null && reply.HttpStatus == 409)
        {
            DropPending();
            reason = "busy";
            return ReplyOutcome.FailedFallback;
        }

        if (reply != null && reply.Ok)
        {
            if (reply.AskId != PendingAskId || reply.GoalRev != PendingGoalRev)
            {
                reason = "stale-id";
                return ReplyOutcome.IgnoredStale;
            }
            if (reply.Block == MoveTacticBlock.None || !AIMoveTactic.HasBlock(PendingAllowedMask, reply.Block))
            {
                DropPending();
                reason = "disallowed-block";
                return ReplyOutcome.FailedFallback;
            }
            if (!AIMoveTactic.HasBlock(curAllowedMask, reply.Block))
            {
                DropPending();
                reason = "stale-mask";
                return ReplyOutcome.IgnoredStale;
            }
            block = reply.Block;
            holdSec = ClampHold(reply.HoldSec);
            reason = reply.Why ?? "";
            DropPending();
            return ReplyOutcome.Accepted;
        }

        if (reply != null && reply.AskId != 0 && reply.AskId != PendingAskId)
        {
            reason = "stale-err";
            return ReplyOutcome.IgnoredStale;
        }

        if (reply != null && string.Equals(reply.Error, "aborted", StringComparison.Ordinal))
        {
            DropPending();
            reason = "aborted";
            return ReplyOutcome.IgnoredCancelled;
        }

        reason = reply != null && !string.IsNullOrEmpty(reply.Error) ? reply.Error : "parse";
        DropPending();
        return ReplyOutcome.FailedFallback;
    }
}

public static class AIMoveTactic
{
    public const MoveTacticBlock LastBlock = MoveTacticBlock.FledWait;
    public const int FledShortDetourMaxExtraSteps = 25;
    public const int DigThroughMaxWalls = 12;
    public const float SkipExitDeferSeconds = 20f;

    public static byte Bit(MoveTacticBlock b)
        => b == MoveTacticBlock.None ? (byte)0 : (byte)(1 << ((int)b - 1));

    public static bool HasBlock(byte mask, MoveTacticBlock b)
        => b != MoveTacticBlock.None && (mask & Bit(b)) != 0;

    public static int CountBlocks(byte mask)
    {
        int n = 0;
        for (int i = (int)MoveTacticBlock.DetourDry; i <= (int)AIMoveTactic.LastBlock; i++)
            if (HasBlock(mask, (MoveTacticBlock)i)) n++;
        return n;
    }

    public static MoveTacticBlock FirstBlock(byte mask)
    {
        for (int i = (int)MoveTacticBlock.DetourDry; i <= (int)AIMoveTactic.LastBlock; i++)
        {
            var b = (MoveTacticBlock)i;
            if (HasBlock(mask, b)) return b;
        }
        return MoveTacticBlock.None;
    }

    // Single source of truth for breach_floor survival safety: requires >65 HP, >30% max HP, no combat/threat, no continuous hazard.
    public static bool IsSafeForBreach(int hp, int maxHp, bool inCombat, bool hasThreat, bool contPointHazard)
    {
        if (inCombat || hasThreat || contPointHazard) return false;
        if (maxHp <= 0 || hp <= 65) return false;
        return (long)hp * 100L > (long)maxHp * 30L;
    }

    public static bool CanBypassFledBoundary(bool globalDirect, bool searching, bool localDetour,
        int plainSteps, int detourSteps, int walls, int wallCap)
        => globalDirect || (!localDetour && searching)
            || (localDetour && plainSteps > 0 && detourSteps > 0 && walls <= wallCap
                && detourSteps - plainSteps <= FledShortDetourMaxExtraSteps);

    public static bool IsSafeForFledPushLive(int hp, int maxHp, int potions, int healFoods, bool inCombat, bool hasThreat, bool contPointHazard)
        => !inCombat && !hasThreat && !contPointHazard && maxHp > 0 && hp > 65
            && hp * 100L >= maxHp * 60L && potions + healFoods > 0;

    public static bool IsSafeForFledPush(int flights, CombatFleeCause kind, bool hadDown, float deferLeftSec,
        int hp, int maxHp, int potions, int healFoods, bool inCombat, bool hasThreat, bool contPointHazard)
        => flights == 1 && kind == CombatFleeCause.Health && !hadDown && deferLeftSec <= 0f
            && IsSafeForFledPushLive(hp, maxHp, potions, healFoods, inCombat, hasThreat, contPointHazard);

    private static bool CanSkipExit(in MoveTacticSnapshot snap)
        => snap.OtherDryExits > 0 && !(snap.DetourPresent && snap.DetourConfirmed)
            && ((!snap.FledPresent && snap.Trigger != MoveTacticTrigger.FledZoneBlocked)
                || string.Equals(snap.GoalKind, "explore", StringComparison.OrdinalIgnoreCase));

    public static byte ComputeAllowedMask(
        in MoveTacticSnapshot snap,
        bool inCombat,
        bool hasThreat,
        bool contPointHazard,
        bool toolShort,
        bool hasBouncedExit,
        bool digThroughFailedRecently,
        bool hoeFloorFailedRecently = false, bool fledPushFailedRecently = false, bool fledWaitFailedRecently = false,
        bool detourDryFailedRecently = false)
    {
        byte mask = 0;
        if (snap.DetourPresent && snap.DetourConfirmed)
            mask |= Bit(MoveTacticBlock.DetourDry);
        else if (hasBouncedExit && CanSkipExit(in snap))
            mask |= Bit(MoveTacticBlock.SkipExit);
        else if (snap.DetourPresent && !snap.FledPresent && !hasBouncedExit && !detourDryFailedRecently)
            mask |= Bit(MoveTacticBlock.DetourDry);
        if (snap.HoePresent && snap.MeHasHoe && !string.Equals(snap.GoalKind, "hunt", StringComparison.OrdinalIgnoreCase)
            && !inCombat && !hasThreat && !contPointHazard && !hoeFloorFailedRecently)
            mask |= Bit(MoveTacticBlock.HoeFloor);
        if (snap.FloorPresent && snap.FloorTiles > 0
            && IsSafeForBreach(snap.MeHp, snap.MeMaxHp, inCombat, hasThreat, contPointHazard))
            mask |= Bit(MoveTacticBlock.BreachFloor);
        if (snap.DigPresent && !snap.GoalWalkOnly && !snap.DigExplosive && !toolShort && snap.MeCanMine
            && snap.DigWalls > snap.DigWallCap && snap.DigWalls <= DigThroughMaxWalls && !digThroughFailedRecently)
            mask |= Bit(MoveTacticBlock.DigThrough);
        if (snap.FledPresent && snap.FledSpotId >= 0)
        {
            if (!fledPushFailedRecently && IsSafeForFledPush(snap.FledFlights, snap.FledKind, snap.FledHadDown,
                snap.FledDeferLeftSec, snap.MeHp, snap.MeMaxHp, snap.MePotions, snap.MeHealFoods, inCombat, hasThreat, contPointHazard))
                mask |= Bit(MoveTacticBlock.FledPush);
            if (!fledWaitFailedRecently) mask |= Bit(MoveTacticBlock.FledWait);
        }
        mask |= Bit(MoveTacticBlock.ReplanUpper);
        return mask;
    }

    public static MoveTacticTrigger CheckTrigger(
        in MoveTacticSnapshot snap,
        int travelBounceCount,
        int pathBounceCount,
        bool wallCapStalled,
        bool oscillationOrHeadLostImminent,
        bool prevBlockFailed, bool fledZoneBlocked = false)
    {
        if (fledZoneBlocked) return MoveTacticTrigger.FledZoneBlocked;
        if (prevBlockFailed) return MoveTacticTrigger.BlockFailedRetry;
        bool noDryAlt = snap.OtherDryExits == 0 && !snap.DetourPresent;
        if (travelBounceCount >= 2 || (travelBounceCount >= 1 && noDryAlt)) return MoveTacticTrigger.HazardExitBounce;
        if (pathBounceCount >= 2 || (pathBounceCount >= 1 && (noDryAlt || (snap.FloorPresent && !snap.DetourConfirmed)))) return MoveTacticTrigger.HazardPathBlocked;
        if (wallCapStalled) return MoveTacticTrigger.WallCapVsDetour;
        if (oscillationOrHeadLostImminent) return MoveTacticTrigger.MoveOscillation;
        return MoveTacticTrigger.None;
    }

    public static MoveTacticBlock PickFallbackBlock(in MoveTacticSnapshot snap, byte allowedMask)
    {
        if (HasBlock(allowedMask, MoveTacticBlock.SkipExit))
        {
            if (CanSkipExit(in snap)) return MoveTacticBlock.SkipExit;
            allowedMask = (byte)(allowedMask & ~Bit(MoveTacticBlock.SkipExit));
        }
        if (HasBlock(allowedMask, MoveTacticBlock.DetourDry) && snap.DetourPresent && snap.DetourExtraSteps <= 20)
            return MoveTacticBlock.DetourDry;
        if (HasBlock(allowedMask, MoveTacticBlock.HoeFloor) && snap.HoePresent && snap.HoeEstPresses <= 6)
            return MoveTacticBlock.HoeFloor;
        if (HasBlock(allowedMask, MoveTacticBlock.BreachFloor) && snap.FloorPresent && snap.FloorTiles > 0 && snap.FloorTiles <= 4)
            return MoveTacticBlock.BreachFloor;
        if (HasBlock(allowedMask, MoveTacticBlock.DigThrough) && snap.DigPresent && snap.DigWalls <= DigThroughMaxWalls)
            return MoveTacticBlock.DigThrough;
        if (HasBlock(allowedMask, MoveTacticBlock.FledPush) && snap.FledPresent)
            return MoveTacticBlock.FledPush;
        if (HasBlock(allowedMask, MoveTacticBlock.DetourDry))
            return MoveTacticBlock.DetourDry;
        if (HasBlock(allowedMask, MoveTacticBlock.HoeFloor))
            return MoveTacticBlock.HoeFloor;
        if (HasBlock(allowedMask, MoveTacticBlock.FledWait) && snap.FledPresent && snap.FledDeferLeftSec <= 20f)
            return MoveTacticBlock.FledWait;
        if (HasBlock(allowedMask, MoveTacticBlock.BreachFloor))
            return MoveTacticBlock.BreachFloor;
        if (HasBlock(allowedMask, MoveTacticBlock.ReplanUpper))
            return MoveTacticBlock.ReplanUpper;
        return FirstBlock(allowedMask);
    }
}

public static class MoveTacticJson
{
    public static string BlockToWire(MoveTacticBlock b)
    {
        switch (b)
        {
            case MoveTacticBlock.DetourDry: return "detour_dry";
            case MoveTacticBlock.BreachFloor: return "breach_floor";
            case MoveTacticBlock.DigThrough: return "dig_through";
            case MoveTacticBlock.SkipExit: return "skip_exit";
            case MoveTacticBlock.ReplanUpper: return "replan_upper";
            case MoveTacticBlock.HoeFloor: return "hoe_floor";
            case MoveTacticBlock.FledPush: return "fled_push";
            case MoveTacticBlock.FledWait: return "fled_wait";
            default: return "";
        }
    }

    public static bool TryParseBlock(string wire, out MoveTacticBlock block)
    {
        switch (wire)
        {
            case "detour_dry": block = MoveTacticBlock.DetourDry; return true;
            case "breach_floor": block = MoveTacticBlock.BreachFloor; return true;
            case "dig_through": block = MoveTacticBlock.DigThrough; return true;
            case "skip_exit": block = MoveTacticBlock.SkipExit; return true;
            case "replan_upper": block = MoveTacticBlock.ReplanUpper; return true;
            case "hoe_floor": block = MoveTacticBlock.HoeFloor; return true;
            case "fled_push": block = MoveTacticBlock.FledPush; return true;
            case "fled_wait": block = MoveTacticBlock.FledWait; return true;
            default: block = MoveTacticBlock.None; return false;
        }
    }

    public static string TriggerToWire(MoveTacticTrigger t)
    {
        switch (t)
        {
            case MoveTacticTrigger.HazardExitBounce: return "hazard_exit_bounce";
            case MoveTacticTrigger.HazardPathBlocked: return "hazard_path_blocked";
            case MoveTacticTrigger.WallCapVsDetour: return "wall_cap_vs_detour";
            case MoveTacticTrigger.MoveOscillation: return "move_oscillation";
            case MoveTacticTrigger.FledZoneBlocked: return "fled_zone_blocked";
            case MoveTacticTrigger.BlockFailedRetry: return "block_failed_retry";
            default: return "";
        }
    }

    static string Cause(CombatFleeCause kind)
    {
        switch (kind)
        {
            case CombatFleeCause.Health: return "health";
            case CombatFleeCause.EarlyHealth: return "early_health";
            case CombatFleeCause.Boss: return "boss";
            case CombatFleeCause.Unwinnable: return "unwinnable";
            case CombatFleeCause.Down: return "down";
            case CombatFleeCause.None: return "";
            default: return "other";
        }
    }

    public static string SerializeRequest(in MoveTacticSnapshot s)
    {
        var sb = new StringBuilder(640);
        sb.Append("{\"v\":1,\"member\":").Append(ExpJson.S(s.Member ?? ""))
          .Append(",\"world\":").Append(ExpJson.S(s.World ?? ""))
          .Append(",\"ask_id\":").Append(I(Math.Max(0, s.AskId)))
          .Append(",\"goal_rev\":").Append(I(Math.Max(0, s.GoalRev)))
          .Append(",\"limit_ms\":").Append(I(Math.Max(1000, Math.Min(30000, s.LimitMs > 0 ? s.LimitMs : MoveTacticBook.RequestLimitMs))))
          .Append(",\"trigger\":").Append(ExpJson.S(TriggerToWire(s.Trigger)))
          .Append(",\"goal\":{\"kind\":").Append(ExpJson.S(string.IsNullOrEmpty(s.GoalKind) ? "explore" : s.GoalKind))
          .Append(",\"label\":").Append(ExpJson.S(s.GoalLabel ?? ""))
          .Append(",\"dist\":").Append(F1(Math.Max(0f, s.GoalDist)))
          .Append(",\"walk_only\":").Append(B(s.GoalWalkOnly))
          .Append("},\"me\":{\"hp\":").Append(I(Math.Max(0, s.MeHp)))
          .Append(",\"max_hp\":").Append(I(Math.Max(1, s.MeMaxHp)))
          .Append(",\"hp_pct\":").Append(I(Math.Max(0, s.MeHpPct)))
          .Append(",\"potions\":").Append(I(Math.Max(0, s.MePotions)))
          .Append(",\"heal_foods\":").Append(I(Math.Max(0, s.MeHealFoods)))
          .Append(",\"pick_dmg\":").Append(I(Math.Max(0, s.MePickDmg)))
          .Append(",\"pick_dur_pct\":").Append(I(Math.Max(0, s.MePickDurPct)))
          .Append(",\"can_mine\":").Append(B(s.MeCanMine))
          .Append(",\"has_hoe\":").Append(B(s.MeHasHoe))
          .Append(",\"hoe_size\":").Append(I(s.MeHoeSize))
          .Append(",\"hoe_dur_pct\":").Append(I(s.MeHoeDurPct))
          .Append("},\"options\":{\"floor\":{\"present\":").Append(B(s.FloorPresent))
          .Append(",\"kind\":").Append(ExpJson.S(s.FloorKind ?? ""))
          .Append(",\"tiles\":").Append(I(Math.Max(0, s.FloorTiles)))
          .Append(",\"tick_dmg\":").Append(I(Math.Max(0, s.FloorTickDmg)))
          .Append(",\"breach_dmg\":").Append(I(s.FloorBreachDmg))
          .Append(",\"route_steps\":").Append(I(Math.Max(0, s.FloorRouteSteps)))
          .Append("},\"hoe\":{\"present\":").Append(B(s.HoePresent))
          .Append(",\"tiles\":").Append(I(s.HoeTiles))
          .Append(",\"est_presses\":").Append(I(s.HoeEstPresses))
          .Append(",\"hoe_dmg\":0")
          .Append("},\"detour\":{\"present\":").Append(B(s.DetourPresent))
          .Append(",\"steps\":").Append(I(Math.Max(0, s.DetourSteps)))
          .Append(",\"extra_steps\":").Append(I(s.DetourExtraSteps))
          .Append(",\"floor_tiles\":").Append(I(Math.Max(0, s.DetourFloorTiles)))
          .Append("},\"dig\":{\"present\":").Append(B(s.DigPresent))
          .Append(",\"steps\":").Append(I(Math.Max(0, s.DigSteps)))
          .Append(",\"walls\":").Append(I(Math.Max(0, s.DigWalls)))
          .Append(",\"wall_cap\":").Append(I(Math.Max(0, s.DigWallCap)))
          .Append(",\"est_hits\":").Append(I(Math.Max(0, s.DigEstHits)))
          .Append(",\"floor_tiles\":").Append(I(Math.Max(0, s.DigFloorTiles)))
          .Append(",\"explosive\":").Append(B(s.DigExplosive))
          .Append("},\"fled\":{\"present\":").Append(B(s.FledPresent))
          .Append(",\"flights\":").Append(I(s.FledFlights))
          .Append(",\"cause\":").Append(ExpJson.S(Cause(s.FledKind)))
          .Append(",\"defer_left_sec\":").Append(F1(s.FledDeferLeftSec))
          .Append(",\"gate_open\":").Append(B(s.FledGateOpen))
          .Append(",\"dist_to_base\":").Append(F1(s.FledDistToBase))
          .Append("},\"other_dry_exits\":").Append(I(Math.Max(0, s.OtherDryExits)))
          .Append("},\"recent\":{\"bounces\":").Append(I(Math.Max(0, s.RecentBounces)))
          .Append(",\"window_sec\":").Append(F1(Math.Max(0f, s.RecentWindowSec)))
          .Append(",\"prev_block\":").Append(s.PrevBlock == MoveTacticBlock.None ? "null" : ExpJson.S(BlockToWire(s.PrevBlock)))
          .Append(",\"prev_failed_why\":").Append(string.IsNullOrEmpty(s.PrevFailedWhy) ? "null" : ExpJson.S(s.PrevFailedWhy))
          .Append("},\"allowed_blocks\":[");

        bool first = true;
        for (int i = (int)MoveTacticBlock.DetourDry; i <= (int)AIMoveTactic.LastBlock; i++)
        {
            var blk = (MoveTacticBlock)i;
            if (!AIMoveTactic.HasBlock(s.AllowedMask, blk)) continue;
            if (!first) sb.Append(',');
            first = false;
            sb.Append(ExpJson.S(BlockToWire(blk)));
        }
        return sb.Append("]}").ToString();
    }

    public static MoveTacticReply ParseReply(string text, long httpStatus = 200)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (!(ExpJson.Parse(text) is Dictionary<string, object> d)) return null;
        if (!d.TryGetValue("ok", out var okObj) || !(okObj is bool ok)) return null;

        var r = new MoveTacticReply
        {
            Ok = ok,
            AskId = ExpJson.GetI(d, "ask_id"),
            GoalRev = ExpJson.GetI(d, "goal_rev"),
            Why = ExpJson.GetS(d, "why") ?? "",
            Error = ExpJson.GetS(d, "error") ?? "",
            Detail = ExpJson.GetS(d, "detail") ?? "",
            Way = ExpJson.GetS(d, "way") ?? "",
            Model = ExpJson.GetS(d, "model") ?? "",
            Ms = ExpJson.GetI(d, "ms"),
            HttpStatus = httpStatus,
        };

        if (ok)
        {
            string blkStr = ExpJson.GetS(d, "block") ?? "";
            if (!TryParseBlock(blkStr, out var blk))
            {
                r.Ok = false;
                r.Error = "parse";
                r.Detail = "unknown block: " + blkStr;
                return r;
            }
            r.Block = blk;
            int rawHold = d.TryGetValue("hold_sec", out var hv) && ExpJson.TryInt32(hv, out int hs) ? hs : MoveTacticBook.DefaultHoldSeconds;
            r.HoldSec = MoveTacticBook.ClampHold(rawHold);
        }
        return r;
    }

    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    private static string B(bool v) => v ? "true" : "false";
    private static string F1(float v)
        => (float.IsNaN(v) || float.IsInfinity(v) ? 0f : v).ToString("0.0", CultureInfo.InvariantCulture);
}
