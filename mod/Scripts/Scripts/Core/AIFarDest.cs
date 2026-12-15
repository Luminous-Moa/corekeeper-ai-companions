// AIFarDest — a far destination and a walk segment's end as a range, not one tile (fardest, 2026-11-26; 사용자 "목적지를 멀리 설정하게
// 되잖아. 그러면 특정 포인트로 선택하는게 아니라 좀 범위를 넓게 지정해서 그 내에 도달하면 완료로 하게 하면? 파괴불가 벽 같은게 종종 있어서
// 잡고 가야 해", "코드 재사용 가능한게 있으면 하자는 거야. 중복구현하지 말고."). Unity-free (core-tests FDS).
//
// Live run B4 Grok t=204.9 (work/2026-11/2026-11-26-범위도착-조사.md): the dig's first walk segment ended at the 30th route tile (2,6), a tile of
// TheCore (5x5 at (-2,2), out of view when the route was planned); the core came into view, the walk found no way to (2,6) and the whole dig
// ended FAILED. Nothing new is built here; the existing pieces are bound together, one radius for all of them:
//  1. a goto tile goal whose tile and sides have no way (an unbreakable wall, an object): the walk into the area within Radius of it
//     (AIPlaceGoal.AreaGo / AIPlaces.AreaGoStands, on the tiles this AI knows only), arrived anywhere within Radius (AIPlaces.ArrivedAt);
//  2. a walk segment's end cut at 30 tiles (TunnelSkill, RetreatSkill) on a tile an object holds (in view or a remembered big one): the
//     nearest standable tile within Radius instead (AIFollowFar.AimTile), and the walk of an intermediate segment arrives by the
//     navigator's tolerance (AIPlaces.TunnelArrive) instead of FastWalk's fixed 0.5;
//  3. a dig's walk that found no way because an object (no critter) holds a route tile: planned again at once, at most MaxRetries a dig
//     (the critter retry's AICritterWalk.Retry with no wait), then it ends as before.
using System;

public static class AIFarDest
{
    /// <summary>The one radius of a range (tiles): AIFollowFar.AimRadius — the goto range, the segment end's range.</summary>
    public const int Radius = AIFollowFar.AimRadius;

    /// <summary>The arrive tolerance of an intermediate walk segment (its end is a point on the way, not the target): the dig's own
    /// arrive distance (AIPlaces.TunnelArrive); the target itself: FastWalk's 0.5.</summary>
    public static float SegmentTolerance(bool segment) => segment ? AIPlaces.TunnelArrive : OldTolerance;
    public const float OldTolerance = 0.5f;   // FastWalk's fixed value (its default argument)

    /// <summary>A walk segment's end. standable: a tile this AI knows walkable that no object holds (in view or remembered). The end
    /// itself when standable; else AIFollowFar.AimTile's tile — the standable tile within Radius nearest the end (ties: nearer
    /// the AI), else the first standable tile on the line back to the AI — unless that is within a tile of the AI (no progress: the end
    /// as before, the walk finds out). moved: the end changed.</summary>
    public static (int x, int y) SegmentEnd((int x, int y) end, (int x, int y) me, Func<int, int, bool> standable, out bool moved)
    {
        moved = false;
        if (standable(end.x, end.y)) return end;
        var a = AIFollowFar.AimTile(end, me, standable);
        if (a == null || Math.Max(Math.Abs(a.Value.x - me.x), Math.Abs(a.Value.y - me.y)) <= 1) return end;
        moved = true;
        return a.Value;
    }

    /// <summary>The line when a segment's end moved (who: "SKILL 파들어가기: step N" / "SKILL 물러나기").</summary>
    public static string SegmentEndLine(string who, int ex, int ey, string held, int x, int y) =>
        $"{who}: segment end ({ex},{ey}) held by {held} — the walk ends at ({x},{y}) instead (range {Radius})";

    /// <summary>A goto tile goal's range (1): the goal a tile goal, its tile and sides gave no walk.</summary>
    public static bool RangeGoto(bool gotoTile, bool pointNoWay) => gotoTile && pointNoWay;
    /// <summary>실기 반영 (live-result.md, 사용자 "가로 하자"): the range is taken only when it has a stand (a tile this AI knows in it) — a far goto in
    /// land not seen yet took a range with nothing to walk to and let it go 2-3 s later, again and again; none: the point's no-way as before.</summary>
    public static bool TakeRange(bool gotoTile, bool pointNoWay, int rangeStands) => RangeGoto(gotoTile, pointNoWay) && rangeStands > 0;
    /// <summary>The range's radius for the arrive rule (AIPlaces.ArrivedAt rangeR): Radius when the range is taken for this goal, else 0.</summary>
    public static float RangeR(bool taken) => taken ? Radius : 0f;
    /// <summary>검수 중요 1: a goto goal with the range taken is there within RangeR of the centre, or on one of the range's stands by the stand
    /// rule (AIPlaces.ArrivedAt's StandArrive — the walk to an edge stand ends up to that far short of it, outside Radius). pointStandDist: the
    /// point's own stands as before.</summary>
    public static bool RangeArrivedAt(float centreDist, float arriveR, float pointStandDist, float meX, float meY, System.Collections.Generic.IList<(int x, int y)> rangeStands)
    {
        float sd = pointStandDist;
        if (rangeStands != null)
            foreach (var p in rangeStands) sd = Math.Min(sd, (float)Math.Sqrt((p.x - meX) * (p.x - meX) + (p.y - meY) * (p.y - meY)));
        return AIPlaces.ArrivedAt(centreDist, arriveR, sd, RangeR(true));
    }
    /// <summary>검수 중요 2: the reason when the range gives no walk either — the point's reason of this build and the range's, written anew
    /// on every build (never appended to the last one).</summary>
    public static string NoWayWhy(string pointWhy, string rangeWhy) => string.IsNullOrEmpty(pointWhy) ? rangeWhy : pointWhy + "; " + rangeWhy;
    public static string RangeReleasedLine(string label) =>
        $"PLACEGOAL: range released for {label}: a walk to the tile or its sides is there again — the point as before";
    public static string RangeLine(string label, string pointWhy) =>
        $"PLACEGOAL: range for {label}: no walk to the tile or its sides ({pointWhy}) — the walk goes to a tile this AI knows within {Radius} tiles of it; there is arrived";
    public static string RangeArrivedLine(string label, int x, int y, float dist) =>
        $"PLACEGOAL: range arrived for {label} at ({x},{y}), {dist:F1} tiles from it (range {Radius})";
    public static string RangeDoneText(string label, float dist) => $"{label} 범위 도착({dist:F1}칸, 반경 {Radius}칸 안 — 그 칸과 옆 칸으로는 길 없음)";

    // ------------------------------------------------------------------------------------- 3: an object on the walk: plan again
    public const int MaxRetries = AICritterWalk.MaxRetries;   // the critter retry's cap: one rule for both
    public const float RetryWait = 0f;                        // an object does not move on: no wait

    /// <summary>The retry's line (where: "the walk found no way").</summary>
    public static string RetryLine(int step, string where, int x, int y, string what, int n) =>
        $"SKILL 파들어가기: step {step}: object retry {n}/{MaxRetries} — {where} at ({x},{y}), held in view by {what}; the plan and the next leg dropped, planned again now";
    /// <summary>The line when the retries are spent (the dig then ends as before).</summary>
    public static string SpentLine(int step, string where, int x, int y, string what) =>
        $"SKILL 파들어가기: step {step}: object retries spent ({MaxRetries}/{MaxRetries}) — {where} at ({x},{y}), held in view by {what}; the dig ends as before";
}
