using System;
using System.Collections.Generic;
using Unity.Mathematics;

public enum WarpStateKind { Active, UnlockReady, CoreLocked, Charging }

public struct WarpPoint
{
    public int2 Tile;
    public float2 Pos;
    public bool WayPoint;
    public WarpStateKind State;
}

public struct WarpRoute
{
    public WarpPoint Src, Dst;
    public float DirectDist, WalkDist, Saved;
    public bool Blocked;
}

public enum WarpLandingCheck { None, BeforeMove, AfterMove }

public sealed class WarpApproachBlocks
{
    private struct Entry
    {
        public float2 FailPos;
        public float FailDistToSrc;
        public int WalkOpenRev, DigPower;
        public bool StandUnavailable, LeftView;
    }

    private readonly Dictionary<int2, Entry> _bySource = new Dictionary<int2, Entry>();
    private int _revision;

    public void Clear() => _bySource.Clear();

    private void UseRevision(int revision)
    {
        if (revision == _revision) return;
        Clear();
        _revision = revision;
    }

    public void Record(int revision, int2 srcTile, float2 failPos, float2 srcPos, int walkOpenRev, int digPower, bool standUnavailable)
    {
        UseRevision(revision);
        _bySource[srcTile] = new Entry
        {
            FailPos = failPos, FailDistToSrc = math.distance(failPos, srcPos),
            WalkOpenRev = walkOpenRev, DigPower = digPower, StandUnavailable = standUnavailable
        };
    }

    public bool IsBlocked(int revision, WarpPoint src, float2 me, int walkOpenRev, int digPower)
    {
        UseRevision(revision);
        if (!_bySource.TryGetValue(src.Tile, out var entry)) return false;
        float dist = math.distance(me, src.Pos);
        if (entry.StandUnavailable && !entry.LeftView && dist > 20f)
        {
            entry.LeftView = true;
            _bySource[src.Tile] = entry;
        }
        bool retry = entry.StandUnavailable
            ? (entry.FailDistToSrc > 20f || entry.LeftView) && dist <= 20f
            : digPower > entry.DigPower || dist <= entry.FailDistToSrc - 12f
                || math.distance(me, entry.FailPos) >= Math.Max(12f, entry.FailDistToSrc * 0.25f);
        if (!retry && walkOpenRev == entry.WalkOpenRev && !AIWarpRules.InInteractRange(src, me)) return true;
        _bySource.Remove(src.Tile);
        return false;
    }
}

public static class AIWarpRules
{
    public const float WayPointInteractRadius = 1.8f, PortalInteractRadius = 1.4f;
    public const float UnlockRadius = 2.5f, UnlockStandRadius = 2f;
    public const int ChargeFull = 360, UnlockReadyMin = 358;
    public const float TeleportSeconds = 6.1f, DirectSaveTiles = 60f, BlockedSaveTiles = 20f;
    public const float AutoUnlockMaxDetourTiles = 12f, WarpPairDeferSeconds = 120f, WarpUnlockDeferSeconds = 60f;

    public static WarpLandingCheck LandingCheck(bool teleporting, bool moved, float elapsed, bool preChecked, bool postAdjusted, bool aborted)
    {
        if (!teleporting || aborted) return WarpLandingCheck.None;
        if (moved) return postAdjusted ? WarpLandingCheck.None : WarpLandingCheck.AfterMove;
        return !preChecked && elapsed >= 3.5f ? WarpLandingCheck.BeforeMove : WarpLandingCheck.None;
    }

    public static bool PortalOccupied(WarpPoint point, int2 tile)
        => !point.WayPoint && tile.y == point.Tile.y && tile.x >= point.Tile.x && tile.x <= point.Tile.x + 2;

    public static bool DeferOnEnd(bool failed, bool cancelled, bool unlock) => failed || cancelled && unlock;

    public static WarpStateKind ClassifyState(bool hasWayPoint, bool isCore, int amount)
        => amount >= ChargeFull ? WarpStateKind.Active
         : hasWayPoint && isCore ? WarpStateKind.CoreLocked
         : hasWayPoint && amount >= UnlockReadyMin ? WarpStateKind.UnlockReady : WarpStateKind.Charging;

    public static float2 InteractCenter(WarpPoint p) => p.Pos + new float2(1, p.WayPoint ? 1 : 0);
    public static float InteractRadius(WarpPoint p) => p.WayPoint ? WayPointInteractRadius : PortalInteractRadius;
    public static bool InInteractRange(WarpPoint p, float2 me) => math.distance(me, InteractCenter(p)) <= InteractRadius(p);
    public static float2 LandingOffset(bool wayPoint) => new float2(1, wayPoint ? 1f : -0.25f);

    public static bool PickInteractStand(float2 center, float radius, Func<int2, bool> walkable, out int2 stand, out float arrive)
    {
        int2 origin = (int2)math.round(center);
        foreach (var t in AIPlaces.DropStands(origin.x, origin.y, center.x, center.y, radius))
        {
            stand = new int2(t.x, t.y);
            if (!walkable(stand)) continue;
            arrive = AIPlaces.DropArrive(math.distance(center, (float2)stand), radius);
            return true;
        }
        stand = default; arrive = 0; return false;
    }

    public static bool PickSafeLandingTile(int2 tile, int radius, Func<int2, bool> isClear, out int2 landing)
    {
        landing = default;
        int best = radius * radius + 1;
        for (int x = -radius; x <= radius; x++)
        for (int y = -radius; y <= radius; y++)
        {
            int d = x * x + y * y;
            int2 candidate = tile + new int2(x, y);
            if (d >= best || !isClear(candidate)) continue;
            best = d;
            landing = candidate;
        }
        return best <= radius * radius;
    }

    static int Compare(int2 a, int2 b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y);

    // The first and last cached path tiles anchor the detour. Only the straight leg follows the player.
    public static void EstimateDirectFromPlan(float2 me, float2 dest, int pathCount, int2 startTile, int2 endTile,
        bool partial, int fillCount, int totalHits, out float directDist, out float directSeconds)
    {
        float straight = math.distance(me, dest);
        float windowDetour = 0f, gateDetour = 0f;
        if (pathCount > 1)
        {
            float gridLeg = Math.Abs(endTile.x - startTile.x) + Math.Abs(endTile.y - startTile.y);
            windowDetour = Math.Max(0f, (pathCount - 1) - gridLeg);
            if (partial)
                gateDetour = Math.Max(0f, math.distance((float2)startTile, (float2)endTile)
                    + math.distance((float2)endTile, dest) - math.distance((float2)startTile, dest));
        }
        directDist = straight + windowDetour + gateDetour;
        float extraFill = fillCount * (AIFillCross.FillCost - 1);
        directSeconds = AIMoveEstimate.Seconds(directDist + extraFill, totalHits);
    }

    public static void EstimateDirectFromGlobalSteps(float2 me, float2 dest, int remainingSteps,
        out float directDist, out float directSeconds)
    {
        float straight = math.distance(me, dest);
        float manhattan = Math.Abs(dest.x - me.x) + Math.Abs(dest.y - me.y);
        float detour = Math.Max(0f, remainingSteps - manhattan);
        directDist = straight + detour;
        directSeconds = AIMoveEstimate.Seconds(directDist, 0);
    }

    public static bool EvaluateBestPair(IList<WarpPoint> points, float2 me, float2 dest,
        float planTotalEst, float planEstimatedSeconds, bool blockedOrDetour,
        Func<int2, bool> unsafeTile, Func<WarpPoint, bool> approachBlocked, Func<int2, int2, bool> deferred, out WarpRoute route)
    {
        route = default;
        const float speed = AIMoveEstimate.WalkSpeed;
        float straight = math.distance(me, dest);
        float direct = Math.Max(straight, planTotalEst);
        float time = Math.Max(straight / speed, planEstimatedSeconds);
        bool blocked = blockedOrDetour || direct >= straight + BlockedSaveTiles;
        float minSave = blocked ? BlockedSaveTiles : DirectSaveTiles;
        if (direct < minSave || points.Count < 2) return false;
        float best = float.MaxValue, nearest = float.MaxValue;
        for (int i = 0; i < points.Count; i++)
        {
            var src = points[i];
            if (src.State != WarpStateKind.Active || approachBlocked(src) || unsafeTile(src.Tile)) continue;
            float first = math.distance(me, InteractCenter(src));
            for (int j = 0; j < points.Count; j++)
            {
                var dst = points[j];
                if (dst.State != WarpStateKind.Active || src.Tile.Equals(dst.Tile)) continue;
                var landing = dst.Pos + LandingOffset(dst.WayPoint);
                float after = math.distance(landing, dest);
                if (straight - after < BlockedSaveTiles) continue;
                float walk = first + after;
                if (direct - walk < minSave || walk / speed + TeleportSeconds >= time || walk > best) continue;
                if (walk == best && (first > nearest || first == nearest &&
                    (Compare(src.Tile, route.Src.Tile) > 0 || src.Tile.Equals(route.Src.Tile) && Compare(dst.Tile, route.Dst.Tile) >= 0))) continue;
                if (deferred(src.Tile, dst.Tile) || unsafeTile(dst.Tile) || unsafeTile((int2)math.round(landing))) continue;
                best = walk; nearest = first;
                route = new WarpRoute { Src = src, Dst = dst, DirectDist = direct, WalkDist = walk, Saved = direct - walk, Blocked = blocked };
            }
        }
        return best < float.MaxValue;
    }

    public static bool CanTriggerWarp(int count, WarpPoint src, WarpPoint dst, float2 me,
        bool alive, bool asleep, bool boat, bool mounted, bool teleporting, bool nextLocked, bool detonating, bool combat, bool stateBlocked)
        => count >= 2 && !src.Tile.Equals(dst.Tile) && src.State == WarpStateKind.Active && dst.State == WarpStateKind.Active
        && InInteractRange(src, me)
        && alive && !asleep && !boat && !mounted && !teleporting && !nextLocked && !detonating && !combat && !stateBlocked;

    public static bool PickAutoUnlock(IList<WarpPoint> points, float2 me, bool interrupted, Func<WarpPoint, bool> safe, out WarpPoint pick)
    {
        pick = default;
        if (interrupted) return false;
        bool found = false;
        float best = AutoUnlockMaxDetourTiles;
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (p.State != WarpStateKind.UnlockReady) continue;
            float d = math.distance(me, p.Pos);
            if (d > best || found && d == best && Compare(p.Tile, pick.Tile) >= 0 || !safe(p)) continue;
            best = d; pick = p; found = true;
        }
        return found;
    }

    public static string LocationTag(bool main, bool core, string biome)
    {
        if (core) return main ? "본 기지(코어)" : "코어";
        if (main) return "본 기지";
        foreach (var kv in AIMemRules.BiomeKo) if (kv.Key == biome) return kv.Value;
        return "";
    }
}
