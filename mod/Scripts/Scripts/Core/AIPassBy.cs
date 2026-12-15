// AIPassBy — the walk past a slower enemy (② 이동 중 지나치기). Unity-free (Tools/core-tests ApproachTests).
// While the move rules walk a goto / home / grave step to its destination and one enemy starts to target this character, the
// walk goes on without a fight when the enemy is slower and the rest of the way opens enough of a gap: arrive_gap = gap +
// (my walk − its chase) × remain / my walk ≥ PassClearTiles. Anything else is a fight (the combat script takes it as before).
using System;
using System.Collections.Generic;

// The numbers of the approach rules (AIPassBy, AIPreStrike, AIApproachEnd, AILowHpTell).
public sealed class ApproachParams
{
    public static readonly ApproachParams Default = new ApproachParams();
    public float JudgeSeconds = 0.2f;        // one enemy is judged at most this often
    public float FreshSeconds = 0.5f;        // a pass / pre-strike state counts only this long after its last update
    // the walk past
    public float PassClearTiles = 10f;       // = CombatScriptParams.FleeClearTiles: the gap at the arrival that counts as shaken off
    public float PassKeepTiles = 8f;         // … a walk past already under way goes on down to this arrival gap (no start → break flicker at the line)
    public int PassAheadTiles = 12;          // the route tiles ahead looked at for the enemy on the way
    public float PassAheadNear = 2f;         // … an enemy this near one of them is on the way
    public float PassReachPad = 0.5f;        // the gap must be over its reach + this
    public float PassProgressShare = 0.8f;   // the remaining tiles must shrink at least this × my walk per second
    public float PassProgressWindow = 1f;    // … over this long (the first window passes)
    public float PassAggroOffSeconds = 3f;   // = CombatScriptParams.FleeAggroOffSeconds: not targeted this long — shaken off
    public float ArriveGraceSeconds = 1f;    // not walking this long counts as arrived (a step's skill changing hands is no arrival)
    public float HurtSeconds = 1.5f;         // = AIBaseGuard.HurtSeconds
    // the pre-strike while gathering
    public float PreStrikeTiles = 4f;
    public float PreStrikeHpLine = 0.35f;    // = StepScriptParams.FleeHpStart: at or below it no fight is started
    public float PreStrikeKeepTiles = 10f;   // = FleeClearTiles: a taken pre-strike enemy farther than this is let go
    public float PreStrikeHoldSeconds = 2f;  // the mode on with it but the combat script not holding the fight this long: let go (the decision model offers no first strike)
    public float LoopFightTiles = 12f;      // = StepScriptParams.DangerEndTiles: a retreat-loop fight enemy farther than this before the take is let go
    public float PreStrikeBanSeconds = 45f;  // an enemy let go because the script did not take it is not pre-struck again this long (or until out of sight)
    public float PassedKeepSeconds = 30f;    // an enemy that was walked past opens no fight record this long after the pass ended
    public int MemoryCap = 64;               // the passed-enemy memory (the fight record's filter)
}

public struct PassByIn
{
    public bool HasDest;          // a destination walk of the move rules (not the exploration, not a gather walk)
    public int TargetingMe;       // enemies in the sense that target me
    public bool Ranged, Boss;
    public float Chase;           // its chase speed, tiles/s (< 0 unknown)
    public bool Charge, Jump;
    public float LungeMax;        // the longest lunge seen of its kind (tiles; 0 none yet): added to its reach
    public float MyWalk;          // P.Walk × my slow conditions
    public float Gap, Reach;      // its distance and its reach (tiles)
    public bool HurtRecent;
    public bool OnWayAhead;       // within PassAheadNear of one of the route's next PassAheadTiles tiles
    public float Progress;        // the remaining tiles shrunk over the last window (< 0: the first window)
    public float Remain;          // the route's remaining tiles (< 0 unknown)
    public bool Passing;          // a walk past of it is under way (its arrival gap line is PassKeepTiles)
}

public static class AIPassBy
{
    public static float ArriveGap(float gap, float myWalk, float chase, float remain)
        => myWalk <= 0f ? gap : gap + (myWalk - chase) * remain / myWalk;

    // true: walk on past it. why: the reason in words (the log's PASS fight why= / PASS start).
    public static bool Decide(in PassByIn i, ApproachParams A, CombatScriptParams P, out string why)
    {
        if (!i.HasDest) { why = "목적지 있는 걸음 아님"; return false; }
        if (i.TargetingMe != 1) { why = $"나를 노리는 적 {i.TargetingMe}마리"; return false; }
        if (i.Ranged) { why = "원거리 적"; return false; }
        if (i.Boss) { why = "보스"; return false; }
        if (i.Chase < 0f) { why = "쫓는 속도 모름"; return false; }
        if (i.Charge || i.Jump) { why = i.Charge ? "돌진 종" : "도약 종"; return false; }
        if (!AICombatFlee.Slower(i.Chase, i.MyWalk, false, P)) { why = $"빠른 적(쫓기 {i.Chase:0.0} > {P.FleeSlowerShare:0.0} × 내 걸음 {i.MyWalk:0.0})"; return false; }
        if (i.OnWayAhead) { why = "가는 길 앞에 있음"; return false; }
        if (i.HurtRecent) { why = "방금 맞음"; return false; }
        if (i.Gap <= i.Reach + i.LungeMax + A.PassReachPad) { why = $"공격이 닿을 거리({i.Gap:0.0}칸 ≤ 닿기 {i.Reach:0.0} + 달려듦 {i.LungeMax:0.0} + {A.PassReachPad:0.0})"; return false; }
        if (i.Progress >= 0f && i.Progress < A.PassProgressShare * i.MyWalk * A.PassProgressWindow) { why = $"걸음이 막힘({i.Progress:0.0}칸/{A.PassProgressWindow:0}초)"; return false; }
        if (i.Remain < 0f) { why = "남은 거리 모름"; return false; }
        float a = ArriveGap(i.Gap, i.MyWalk, i.Chase, i.Remain);
        float line = i.Passing ? A.PassKeepTiles : A.PassClearTiles;
        if (a < line) { why = $"남은 거리 짧음(remain={i.Remain:0} arrive_gap={a:0.0} < {line:0})"; return false; }
        why = $"느린 적, 도착 때 {a:0.0}칸 벌어짐";
        return true;
    }

    // The route's remaining tiles from the tile nearest to me (the tiles after it), and whether the enemy is within near of
    // one of the next `ahead` tiles. path: the tiles after the start, ending at the destination. -1 when there is no path.
    public static float Remain(IList<(int x, int y)> path, float meX, float meY, int extra, float foeX, float foeY, int ahead, float near, out bool onWay)
    {
        onWay = false;
        if (path == null || path.Count == 0) return -1f;
        int best = 0; float bd = float.MaxValue;
        for (int k = 0; k < path.Count; k++)
        {
            float dx = path[k].x - meX, dy = path[k].y - meY, d = dx * dx + dy * dy;
            if (d < bd) { bd = d; best = k; }
        }
        for (int k = best; k < path.Count && k <= best + ahead; k++)
        {
            float dx = path[k].x - foeX, dy = path[k].y - foeY;
            if (dx * dx + dy * dy <= near * near) { onWay = true; break; }
        }
        return path.Count - 1 - best + Math.Max(0, extra);
    }

    // The straight walk's version: the segment me → destination, the enemy within near of its first `ahead` tiles.
    public static bool OnSegment(float meX, float meY, float toX, float toY, float foeX, float foeY, int ahead, float near)
    {
        float vx = toX - meX, vy = toY - meY, len = (float)Math.Sqrt(vx * vx + vy * vy);
        if (len < 1e-4f) return (foeX - meX) * (foeX - meX) + (foeY - meY) * (foeY - meY) <= near * near;
        float t = ((foeX - meX) * vx + (foeY - meY) * vy) / len;
        t = Math.Max(0f, Math.Min(Math.Min(len, ahead), t));
        float px = meX + vx / len * t, py = meY + vy / len * t;
        return (foeX - px) * (foeX - px) + (foeY - py) * (foeY - py) <= near * near;
    }
}
