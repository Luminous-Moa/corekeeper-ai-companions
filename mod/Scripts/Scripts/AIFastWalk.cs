using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

internal readonly struct FastWalkStepResult
{
    public readonly WalkStatus Status;
    public readonly BodyInput Input;
    public readonly string ArrivedReason;
    public readonly string ArrivedFact;
    public readonly string FailFact;
    public readonly WalkFailWords FailWords;
    public readonly SkillEnd FailEnd;

    public FastWalkStepResult(
        WalkStatus status,
        BodyInput input,
        string arrivedReason = null,
        string arrivedFact = null,
        string failFact = null,
        WalkFailWords failWords = null,
        SkillEnd failEnd = SkillEnd.None)
    {
        Status = status;
        Input = input;
        ArrivedReason = arrivedReason;
        ArrivedFact = arrivedFact;
        FailFact = failFact;
        FailWords = failWords;
        FailEnd = failEnd;
    }
}

// Shared walking runner used by TunnelSkill.FastWalk and TunnelSkill planned-route walk segments.
internal sealed class AIFastWalkRunner
{
    internal static Func<World, Entity, bool> RidingBoat = (w, p) => false;
    internal static Func<int2, bool> KnownWater = t => false;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private int2 _target;
    private string _what = "";
    private float _lastLog;
    private bool _active;
    private bool _boatMode;

    public bool Active => _active;
    public bool HoldsDoor => _walk.HoldsDoor;
    public int2 Target => _target;
    public string Mode => _walk.Mode;
    public AIWalkStep Walk => _walk;

    // Clamps a walk segment end to the nearest known-walkable, unobstructed tile within AIFarDest.Radius.
    internal static int2 RangeEnd(AISkill owner, string who, World server, Entity player, int2 end, HashSet<int2> inView, out bool moved)
    {
        moved = false;
        if (inView == null) try { inView = AIObjects.BlockedInView(server, player, out _); } catch { }
        int2 me = AIEdge.StandTile(server, AIBody.Pos(server, player));
        BigObjectMemory big = null;
        try { big = AIObjects.BigSeen(player); } catch { }
        bool Standable(int x, int y) { var p = new int2(x, y); return AITravel.KnownWalkable(p) && (inView == null || !inView.Contains(p)) && (big == null || !big.Has(x, y)); }
        var at = AIFarDest.SegmentEnd((end.x, end.y), (me.x, me.y), Standable, out moved);
        if (!moved) return end;
        var rb = big?.At(end.x, end.y);
        string held = inView != null && inView.Contains(end) ? AIObjects.BlockWhat(player, end, inView) : rb.HasValue ? $"a remembered object {rb.Value.name} (out of view)" : "a tile not known walkable";
        AIPlayerSpikeMod.Log(AIFarDest.SegmentEndLine(who, end.x, end.y, held, at.x, at.y));
        owner?.Facts.Add($"segment end ({end.x},{end.y}) held by {held}: walked to ({at.x},{at.y}) in range");
        return new int2(at.x, at.y);
    }

    // Starts a direct walk on known-walkable geometry (or skips target walkability check when allowBlockedTarget is true).
    public bool Start(World server, Entity player, int2 target, string what, float tolerance, bool allowBlockedTarget, float now, out string startFact, out string failReason, bool boatMode = false)
    {
        failReason = "";
        AITravel.ObserveView(server, player, true);
        var tr = new AITileReader(server);
        bool visible = AIVision.CanSee(AIBody.Pos(server, player), target);
        startFact = $"target={what} ({target.x},{target.y}) basis={(visible ? "현재 관측" : "마지막 통행 기억(현재 상태 미확인)")}";
        boatMode |= RidingBoat(server, player);
        if (boatMode)
        {
            if (!KnownWater(target))
            {
                _active = false;
                failReason = "수면 경로의 끝 칸이 항해 가능한 물이 아님";
                return false;
            }
        }
        else if (!allowBlockedTarget && !AITravel.KnownWalkable(target))
        {
            _active = false;
            failReason = visible
                ? (AITravel.OverGroundAt(tr, target) ? "목표 칸이 바닥 위 물(지나갈 수 없음)" : $"목표 칸이 현재 걸을 수 없는 곳({tr.Top(target).tileType})")
                : "목표 칸의 통행 가능성을 직접 관측한 정확한 기억이 없음. 이동 목적은 유지하고 탐색·다른 수단을 판단해야 함";
            return false;
        }
        _target = target;
        _boatMode = boatMode;
        _what = what ?? "";
        _lastLog = 0f;
        _active = true;
        _walk.Start(server, player, _target, tolerance, now);
        return true;
    }

    // Advances the walk one tick and returns Moving input or terminal arrival/failure data for the owning skill.
    public FastWalkStepResult Step(World server, Entity player, float now, bool arriveNow = false, int holdSlot = -1, bool withNavTail = true, string logHead = "SKILL 걷기")
    {
        var st = _walk.Step(server, player, now, out var input, arriveNow: arriveNow, holdSlot: holdSlot);
        if (now - _lastLog >= 1f)
        {
            _lastLog = now;
            var p = AIBody.Pos(server, player);
            AIPlayerSpikeMod.Log($"{logHead}: pos=({p.x:F2},{p.z:F2}) target=({_target.x},{_target.y}) dist={math.distance(p.xz, (float2)_target):F2} mode={_walk.Mode} stuck={_walk.StuckCount}");
        }
        if (st == WalkStatus.Arrived)
        {
            _walk.Stop();
            _active = false;
            var p = AIBody.Pos(server, player);
            string fact = $"arrived dist={math.distance(p.xz, (float2)_target):F2} nav={_walk.Mode} stuck={_walk.StuckCount} replans={_walk.Replans}";
            return new FastWalkStepResult(WalkStatus.Arrived, BodyInput.Idle,
                arrivedReason: $"도착 ({_target.x},{_target.y}), 길찾기 {_walk.Mode}",
                arrivedFact: fact);
        }
        if (st == WalkStatus.Failed)
        {
            _active = false;
            string fact = $"nav={_walk.Mode} stuck={_walk.StuckCount} replans={_walk.Replans}";
            string tail = withNavTail ? $" (길찾기 {_walk.Mode})" : "";
            return new FastWalkStepResult(WalkStatus.Failed, BodyInput.Idle,
                failFact: fact,
                failWords: _walk.Words("", tail),
                failEnd: _walk.FailCode);
        }
        return new FastWalkStepResult(WalkStatus.Moving, input);
    }

    // Updates the walk target in place while keeping door state and timers.
    public bool Retarget(World server, int2 target, float now)
    {
        if (!(_boatMode ? KnownWater(target) : AITravel.KnownWalkable(target))) return false;
        if (math.all(target == _target)) return true;
        _walk.Retarget(server, target, now);
        _target = target;
        return true;
    }

    // A change of travel mode starts a new segment after boarding or landing.
    public bool Retarget(World server, int2 target, float now, bool boatMode)
        => boatMode == _boatMode && Retarget(server, target, now);

    public void Stop()
    {
        _walk.Stop();
        _active = false;
    }

    public string Progress(World server, Entity player)
    {
        float d = math.distance(AIBody.Pos(server, player).xz, (float2)_target);
        return $"{_what} 목적지 ({_target.x},{_target.y})까지 {d:F1}칸 남음, 약 {d / AIBody.WalkSpeed:F1}초";
    }
}
