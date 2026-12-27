// AIFollowFar — the follow goal's way to a host who is off this AI's screen (N2, 재실기 2026-11-09: in 185 of 302 follow
// decisions the host was off screen and no option went toward them; only waiting, list loops, exploring and short moves
// were left). Unity-free (Tools/core-tests ReliveFixTests N2).
// - the host's position is the one the mod reads from the game (its LocalTransform); when it cannot be read, the last
//   position this AI saw it at, and the option says so;
// - the walk is the existing follow (FollowSkill, re-aimed as the host moves); off screen it does not stop for being out
//   of view, and it aims at the host's tile when this AI knows that tile is walkable, else at the known walkable tile
//   nearest the host (AimTile), so the walk can start; a failure for want of a way is a way failure (D16 then names the
//   cells blocking the dig route to the host).
using System;

public static class AIFollowFar
{
    public const int AimRadius = 6;   // tiles around the host searched for a known walkable tile
    public const int NearRadius = 2;  // tiles around a blocked host tile searched for a nearby standable tile
    public const float NoWayGraceSeconds = 4f;
    public const float NoWayRecheckSeconds = 1.0f;
    public const float ProgressUnlockTiles = 0.5f;

    // Nearest standable tile to target within NearRadius (target itself if standable and allowed; ties favor nearer me).
    public static (int x, int y)? NearStandable((int x, int y) target, (int x, int y) me, Func<int, int, bool> standable, bool excludeMe = false)
    {
        if (standable == null) return null;
        if (standable(target.x, target.y) && (!excludeMe || target != me)) return target;
        (int x, int y)? best = null;
        long bt = long.MaxValue, bm = long.MaxValue;
        for (int r = 1; r <= NearRadius && best == null; r++)
            for (int dx = -r; dx <= r; dx++)
                for (int dy = -r; dy <= r; dy++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    int x = target.x + dx, y = target.y + dy;
                    if (excludeMe && x == me.x && y == me.y) continue;
                    if (!standable(x, y)) continue;
                    long dt = (long)dx * dx + (long)dy * dy;
                    long dm = Sq(x - me.x) + Sq(y - me.y);
                    if (dt < bt || dt == bt && dm < bm) { best = (x, y); bt = dt; bm = dm; }
                }
        return best;
    }

    // The tile the walk aims at: the host's tile when known walkable; else the known walkable tile within AimRadius of it
    // nearest the host (ties: nearer this AI); else the first known walkable tile on the line from the host to this AI;
    // null when none is known.
    public static (int x, int y)? AimTile((int x, int y) host, (int x, int y) me, Func<int, int, bool> known)
    {
        if (known(host.x, host.y)) return host;
        (int x, int y)? best = null; long bh = long.MaxValue, bm = long.MaxValue;
        for (int r = 1; r <= AimRadius && best == null; r++)
            for (int dx = -r; dx <= r; dx++)
                for (int dy = -r; dy <= r; dy++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    int x = host.x + dx, y = host.y + dy;
                    if (!known(x, y)) continue;
                    long h = (long)dx * dx + (long)dy * dy, m = Sq(x - me.x) + Sq(y - me.y);
                    if (h < bh || h == bh && m < bm) { best = (x, y); bh = h; bm = m; }
                }
        if (best != null) return best;
        int n = Math.Max(Math.Abs(me.x - host.x), Math.Abs(me.y - host.y));
        for (int i = 1; i < n; i++)
        {
            int x = host.x + (int)Math.Round((me.x - host.x) * (double)i / n), y = host.y + (int)Math.Round((me.y - host.y) * (double)i / n);
            if (known(x, y)) return (x, y);
        }
        return null;
    }
    static long Sq(int v) => (long)v * v;

    // S5 (독립 검수 2026-11-09): the walk reached the known tile nearest the host and no nearer one is known. When the body
    // was already there (moved less than StoodTiles since the follow started) nothing was done: the follow ends as a
    // failure for want of a known way (D5 remembers it: after the same failure twice the option is left out; D16 names the
    // cells blocking the dig route), never as a 0-second "done" chosen again and again.
    public const float StoodTiles = 0.5f;
    public static bool Stood(float movedTiles) => movedTiles < StoodTiles;
    public static string ArrivedText(string name, int x, int y, float dist) => $"{name} 쪽 아는 칸 ({x},{y})까지 옴, {name}와 {dist:F1}칸";
    public static string StoodText(string name, int x, int y, float dist)
        => $"{name} 쪽 아는 칸 ({x},{y})에 이미 서 있음 — 더 가까운 아는 칸이 없어 움직이지 못함(진척 없음), {name}와 {dist:F1}칸";
    public static string StoodShape(string name)
        => $"{name} 쪽 아는 칸 (#,#)에 이미 서 있음 — 더 가까운 아는 칸이 없어 움직이지 못함(진척 없음), {name}와 #칸";

    // The option's words. live: the position read now from the game; else the last seen one, `agoSeconds` ago.
    public static string Desc(string name, int x, int y, float dist, string dir, bool live, float agoSeconds)
        => $"호스트 쪽으로 가기 — {name}, 화면 밖. {(live ? "지금 위치" : $"마지막으로 본 위치(약 {agoSeconds:F0}초 전, 지금 위치는 모름)")} ({x},{y}) {dir}쪽 {dist:F0}칸. "
         + (live ? "기존 따라가기로 걸어감: 호스트가 움직이면 방향을 바꾸고, 화면 밖이어도 멈추지 않음. 2.5칸 안에 들면 끝(최대 30초)."
                 : "그 위치까지 걸어감(호스트가 다시 보이면 거기서 따라가기를 고를 수 있음). 2.5칸 안에 들면 끝(최대 30초).")
         + " 호스트 칸을 걸어 본 적이 없으면 그 근처의 아는 칸으로 먼저 감. 열린 길로 먼저 가고, 막히면 평소 규칙대로 벽 파기·좁은 물 메우기를 시도한 뒤 4초간 다가가지 못하면 길 막힘으로 보고.";

    // 사실 수정 2026-11-09 (재실기 #486 P078: under a follow goal the model took the way back; the exits said nothing about
    // the host): with a follow goal and a known host position each exploration exit says where the host is from this AI
    // and how far the exit's gate is from the host against this AI now (straight-line tiles; a fact, no advice).
    public static string ExitHostNote(int gateX, int gateY, int meX, int meY, int hostX, int hostY, string hostDir, bool live)
    {
        double now = Math.Sqrt(Sq(hostX - meX) + Sq(hostY - meY)), gate = Math.Sqrt(Sq(hostX - gateX) + Sq(hostY - gateY));
        int diff = (int)Math.Round(now - gate);
        string change = diff > 0 ? $"{diff}칸 가까워짐" : diff < 0 ? $"{-diff}칸 멀어짐" : "거의 같음";
        // 검수 작은 것 12: the host on this AI's tile has no direction ("동쪽 0칸")
        string where = now < 0.5 ? "내 위치 바로 곁" : $"내 위치에서 {hostDir}쪽 {now:F0}칸";
        return $" 호스트{(live ? "" : "(마지막으로 본 자리)")}는 {where}, 이 출구에서는 {gate:F0}칸({change}).";
    }
}

public enum FollowMode { Fast, TryTunnel, WaitingNoWay }

public enum Limit30Result { Continue, Done, FailNoPath }

// Pure transition state machine for 3-stage follow: Fast -> TryTunnel -> WaitingNoWay with cumulative 4s no-progress grace.
public sealed class FollowStateMachine
{
    public const float NoWayGraceSeconds = AIFollowFar.NoWayGraceSeconds;
    public const float NoWayRecheckSeconds = AIFollowFar.NoWayRecheckSeconds;
    public const float ProgressUnlockTiles = AIFollowFar.ProgressUnlockTiles;

    public FollowMode Mode = FollowMode.Fast;
    private float _noWaySince = -1f;
    private float _lastApproachAt;
    private (float x, float z) _prevMePos;
    private double _approachAccum;
    private float _nextRecheck;
    private (int x, int y)? _tunnelTriedTarget;
    private bool _triedFast;
    private bool _triedTunnel;
    private string _savedReason = "";
    private WalkFailWords _savedWalk;
    private WalkStop _savedStop;
    private WalkStopFacts _savedStopFacts;

    public bool InNoWay => _noWaySince >= 0f;
    public float NoWaySince => _noWaySince;
    public float LastApproachAt => _lastApproachAt;
    public bool TriedFast => _triedFast;
    public bool TriedTunnel => _triedTunnel;
    public string SavedReason => _savedReason;
    public WalkFailWords SavedWalk => _savedWalk;
    public WalkStop SavedStop => _savedStop;
    public WalkStopFacts SavedStopFacts => _savedStopFacts;

    public void Reset(float startTime, (float x, float z) startPos)
    {
        Mode = FollowMode.Fast;
        _noWaySince = -1f;
        _lastApproachAt = startTime;
        _prevMePos = startPos;
        _approachAccum = 0.0;
        _nextRecheck = 0f;
        _tunnelTriedTarget = null;
        _triedFast = false;
        _triedTunnel = false;
        ClearSavedFailure();
    }

    // `dt` seconds the body stood while its way was searched: neither the no-way grace nor the last approach counts them.
    public void Paused(float dt)
    {
        if (_noWaySince >= 0f) _noWaySince += dt;
        _lastApproachAt += dt;
    }

    public void ClearSavedFailure()
    {
        _savedReason = "";
        _savedWalk = null;
        _savedStop = WalkStop.None;
        _savedStopFacts = null;
    }

    public void MarkTriedFast() => _triedFast = true;

    public void MarkTriedTunnel() => _triedTunnel = true;

    public bool CanTryTunnel((int x, int y) target)
        => !_tunnelTriedTarget.HasValue || _tunnelTriedTarget.Value != target;

    public void MarkTunnelTried((int x, int y) target) => _tunnelTriedTarget = target;

    // Enters or continues the cumulative no-way grace window and stores failure details without touching AISkill fields.
    public void EnterNoWay(float now, (float x, float z) mePos, string reason, WalkFailWords walk, WalkStop stop = WalkStop.None, WalkStopFacts stopFacts = null)
    {
        if (_noWaySince < 0f)
        {
            _noWaySince = now;
            _prevMePos = mePos;
            _approachAccum = 0.0;
        }
        _nextRecheck = now + NoWayRecheckSeconds;
        string r = (walk != null && !string.IsNullOrEmpty(walk.Reason)) ? walk.Reason : (reason ?? "");
        _savedReason = r;
        _savedWalk = walk ?? WalkFailWords.Of("", r, null, null);
        _savedStop = stop;
        _savedStopFacts = stopFacts;
        Mode = FollowMode.WaitingNoWay;
    }

    // Returns to WaitingNoWay after a periodic recheck finds no new target, keeping the stored failure and timer intact.
    public void ResumeWaitingNoWay(float now)
    {
        _nextRecheck = now + NoWayRecheckSeconds;
        Mode = FollowMode.WaitingNoWay;
    }

    // Accumulates each tick's self-displacement projected onto that tick's host direction; stationary ticks change nothing.
    public bool NoteProgress(float now, (float x, float z) mePos, (float x, float z) hostPos)
    {
        double dx = mePos.x - _prevMePos.x;
        double dz = mePos.z - _prevMePos.z;
        if (dx * dx + dz * dz < 1e-8) return false;

        double hx = hostPos.x - _prevMePos.x;
        double hz = hostPos.z - _prevMePos.z;
        double hLen = Math.Sqrt(hx * hx + hz * hz);
        _prevMePos = mePos;
        if (hLen < 1e-4) return false;

        double stepProj = (dx * hx + dz * hz) / hLen;
        _approachAccum = Math.Max(0.0, _approachAccum + stepProj);
        if (_approachAccum < ProgressUnlockTiles) return false;

        _approachAccum = 0.0;
        _lastApproachAt = now;
        _tunnelTriedTarget = null;
        if (_noWaySince >= 0f)
        {
            _noWaySince = -1f;
            ClearSavedFailure();
            Mode = FollowMode.Fast;
        }
        return true;
    }

    // Counts active tunnel work (wall mined or gap filled) as progress, clearing the grace timer and stored failure without switching Mode.
    public void NoteWorkProgress(float now, (float x, float z) mePos)
    {
        _lastApproachAt = now;
        _prevMePos = mePos;
        _approachAccum = 0.0;
        _noWaySince = -1f;
        ClearSavedFailure();
    }

    // Checks expiration across all modes once no-way grace has started.
    public bool IsNoWayExpired(float now) => _noWaySince >= 0f && now - _noWaySince >= NoWayGraceSeconds;

    // Triggers lightweight periodic rechecks while waiting in WaitingNoWay.
    public bool ShouldRecheck(float now)
    {
        if (Mode != FollowMode.WaitingNoWay || now < _nextRecheck) return false;
        _nextRecheck = now + NoWayRecheckSeconds;
        return true;
    }

    // Evaluates the 30-second cap using the same self-approach progress reference as the 4-second grace timer.
    public Limit30Result Check30s(float now, float startTime, bool holding)
    {
        if (now - startTime <= 30f || holding) return Limit30Result.Continue;
        if (_noWaySince >= 0f || now - _lastApproachAt >= NoWayGraceSeconds) return Limit30Result.FailNoPath;
        return Limit30Result.Done;
    }

    public string AttemptedNote()
    {
        if (_triedFast && _triedTunnel) return "열린 길·벽 파기·물 메우기 시도 후";
        if (_triedTunnel) return "벽 파기·물 메우기 시도 후";
        if (_triedFast) return "열린 길 시도 후";
        return "";
    }

    // Preserves the base reason prefix so WalkFailWords.Owns(reason) stays true, distinguishing 4s grace from the 30s cap.
    public string FormatNoWayReason(string fallbackReason, bool is30sLimit = false)
    {
        string baseReason = !string.IsNullOrEmpty(_savedReason) ? _savedReason : (fallbackReason ?? "");
        return baseReason + FormatNoWaySuffix(is30sLimit);
    }
    public string FormatNoWaySuffix(bool is30sLimit = false)
    {
        string note = AttemptedNote();
        string limitText = is30sLimit ? "30초 동안 다가가지 못함" : $"{NoWayGraceSeconds:0}초간 다가가지 못함";
        return string.IsNullOrEmpty(note) ? $" ({limitText})" : $" ({note} {limitText})";
    }
    public string FormatNoWaySuffixShape(bool is30sLimit = false)
    {
        string note = AttemptedNote();
        string limitShape = is30sLimit ? "#초 동안 다가가지 못함" : "#초간 다가가지 못함";
        return string.IsNullOrEmpty(note) ? $" ({limitShape})" : $" ({note} {limitShape})";
    }
}

// World-level tracker for how long the human host has remained stationary without moving, swinging, or chatting.
public sealed class HostStillTracker
{
    public const float SampleIntervalSeconds = 1f;
    public const float MoveResetTiles = 1.5f;
    public const float ReportMinSeconds = 30f;
    public const float FollowNotifySeconds = 180f;

    private bool _has;
    private int _hostKey;
    private float _anchorX;
    private float _anchorY;
    private float _stillSince = -1f;
    private float _lastSampleAt = -1f;

    public bool HasSample => _has;
    public int HostKey => _hostKey;
    public float AnchorX => _anchorX;
    public float AnchorY => _anchorY;
    public float StillSince => _stillSince;
    public float LastSampleAt => _lastSampleAt;

    public bool SampleDue(float now) => !_has || now < _lastSampleAt || now - _lastSampleAt >= SampleIntervalSeconds;

    public void Sample(int hostKey, float x, float y, float now)
    {
        if (!_has || _hostKey != hostKey || now < _lastSampleAt)
        {
            _has = true;
            _hostKey = hostKey;
            _anchorX = x;
            _anchorY = y;
            _stillSince = now;
            _lastSampleAt = now;
            return;
        }
        if (now - _lastSampleAt < SampleIntervalSeconds) return;
        _lastSampleAt = now;
        float dx = x - _anchorX;
        float dy = y - _anchorY;
        if (dx * dx + dy * dy >= MoveResetTiles * MoveResetTiles)
        {
            _anchorX = x;
            _anchorY = y;
            _stillSince = now;
        }
    }

    public void Reset(float now)
    {
        if (!_has) return;
        _stillSince = now;
        _lastSampleAt = now;
    }

    public void Clear()
    {
        _has = false;
        _hostKey = 0;
        _anchorX = 0f;
        _anchorY = 0f;
        _stillSince = -1f;
        _lastSampleAt = -1f;
    }

    public float StillSeconds(float now)
    {
        if (!_has || _stillSince < 0f) return 0f;
        return Math.Max(0f, now - _stillSince);
    }

    public int ReportStillSeconds(float now)
    {
        float s = StillSeconds(now);
        return s >= ReportMinSeconds ? (int)Math.Floor(s) : 0;
    }
}
