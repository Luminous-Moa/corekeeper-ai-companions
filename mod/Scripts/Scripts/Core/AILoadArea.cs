// AILoadArea — which tiles the server keeps loaded (기지 자원 동기화 share-review-k2.md 고칠 것 1, 2026-11-14; shared with 채집
// 기지범위 dev-18). Unity-free (core-tests LOADAREA); the game side only reads the circles (AIBaseStockReader.Circles) and, for the
// enable circle (EnableRadius, K5 결함 2), the players' camera positions (AIBaseStockReader.EnablePoints).
//
// The game's rule (decompiled Pug.Other/UnloadToSerializeWorldSystem.cs, Pug.UnityExtensions PugGeometry, probed 2026-11-14):
// - every KeepAreaLoadedCD + LocalTransform entity (a player, an AI member) gives three circles round its tile
//   (LocalTransform.Position.RoundToInt2() = round-to-even x, z = AIBody.TileOf): KeepLoadedRadius, StartLoadRadius,
//   ImmediateLoadRadius (:174-179).
// - a stored chunk whose box overlaps any StartLoadRadius circle is loaded (no more than 10 a tick, then only those overlapping an
//   ImmediateLoadRadius circle: FindUnloadedChunksToLoad :575-583); a loaded chunk whose box overlaps no KeepLoadedRadius circle is
//   unloaded — its entities (the chests) are destroyed (UnloadChunksTooFarAway :391-424). So loading goes by the union of the
//   circles, chunk by chunk.
// - PugGeometry.Circle.Contains(p): distance² ≤ radius² (the edge is in; probed: (10, 0) and (6, 8) in a circle of 10 round 0).
// - the server's sub maps (the tiles) are never removed (UpdateSubMapSystemServerEditor :527, :984): a sub map in the registry
//   says nothing of the chests' entities — so it is not the test (the reason this file exists).
// What a tile test can say for sure: a tile inside some StartLoadRadius circle is loaded once the loading has caught up (its chunk
// overlaps that circle); a tile inside a KeepLoadedRadius circle but outside every start circle (the band) is loaded only if it
// was before — not known from here, so the readers count it as not loaded.
using System;
using System.Collections.Generic;

// one KeepAreaLoadedCD entity's circles (its tile, the three radii, tiles)
public struct LoadCircle
{
    public int X, Y;
    public float Keep, Start, Immediate;
    public LoadCircle(int x, int y, float keep, float start, float immediate) { X = x; Y = y; Keep = keep; Start = start; Immediate = immediate; }
}
public enum LoadRing { Start, Keep, Immediate }

/// <summary>
/// '몇 초 이어진 뒤' (2026-11-14, share-review-k2 N1 · the loading delay; shared with 기지범위 dev-18): whether a thing (a tile, a base disk, a
/// window — any key) has been inside its circles without a break for holdMs. Note it at every look (inside or not); a look further
/// than GapMs after the one before starts it again (continuity not known in between). The loading catches up chunk by chunk (no more
/// than 10 a tick past the start circles; the immediate circles have no cap, UnloadToSerializeWorldSystem :575-583), so a tile that
/// has been inside an immediate circle for HoldMs is loaded [추정: a few ticks; 3 s is the conservative pick].
/// </summary>
public sealed class LoadHold
{
    public const long HoldMs = 3000;   // 추정 (conservative): inside an immediate circle this long → its chunk is loaded
    public const long GapMs = 3000;    // looks further apart than this: start again
    private readonly Dictionary<string, (long since, long last)> _at = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
    /// <summary>A look at key: inside its circles or not; returns Held after it.</summary>
    public bool Note(string key, bool inside, long nowMs, long holdMs = HoldMs)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (!inside) { _at.Remove(key); return false; }
        if (!_at.TryGetValue(key, out var v) || nowMs - v.last > GapMs || nowMs < v.last) v.since = nowMs;
        v.last = nowMs; _at[key] = v;
        if (_at.Count > 4096) { var keep = _at[key]; _at.Clear(); _at[key] = keep; }
        return nowMs - v.since >= holdMs;
    }
    /// <summary>key has been inside, without a break, for holdMs, and was looked at within GapMs.</summary>
    public bool Held(string key, long nowMs, long holdMs = HoldMs)
        => key != null && _at.TryGetValue(key, out var v) && nowMs - v.last <= GapMs && nowMs >= v.last && nowMs - v.since >= holdMs;
    public long Since(string key) => key != null && _at.TryGetValue(key, out var v) ? v.since : -1;
    public void Clear() => _at.Clear();
}

public static class AILoadArea
{
    /// <summary>
    /// The enable circle (K5 결함 2, live-k5/cause.md 2-2, 2026-11-15): decompiled Pug.Other/DisableEntitiesSystem.cs (ServerSimulation) —
    /// _distToEnable = math.max(50, 100) = 100 (OnCreate :2277), PADDING_DISTANCE = 9 (:2244). Every enabled PlayerGhost's cameraPosition
    /// (an AI member's too: its own place) gives a circle of 100 and a padded one of 109 (AddEnablePositionsNearPlayersJob :1278-1282); a
    /// fixed object (LocalTransform + ObjectDataCD, no PhysicsVelocity / DontDisableCD / EntityDestroyedCD: a chest) outside every padded
    /// circle gets Disabled — the entity stays (DisabledInfoRef), only a default EntityQuery leaves it out — and is enabled again inside
    /// one (EnableEntitiesJob :2075-2091), every 0.5~1 s (:2324). 100 (the padding left out) is the conservative pick: inside it a chest
    /// is enabled once the system has run.
    /// </summary>
    public const float EnableRadius = 100f;
    /// <summary>(x, y) is inside the enable circle of some camera position (x, z of PlayerGhost.cameraPosition), the edge in.</summary>
    public static bool EnableIn(IList<(float X, float Y)> cams, float x, float y, float r = EnableRadius)
    {
        if (cams == null) return false;
        for (int i = 0; i < cams.Count; i++) { float dx = x - cams[i].X, dy = y - cams[i].Y; if (dx * dx + dy * dy <= r * r) return true; }
        return false;
    }
    /// <summary>A base of radius baseR round (bx, by) is wholly inside one enable circle (as DiskIn for the load circles).</summary>
    public static bool EnableDiskIn(IList<(float X, float Y)> cams, float bx, float by, float baseR, float r = EnableRadius)
        => EnableIn(cams, bx, by, r - baseR > 0f ? r - baseR : r);

    /// <summary>기지범위 C8 + basestock (design-s4.md 12장 알릴 것 3, 2026-11-16; 검수 c8bstk 확인 1): every tile of the rect
    /// (x0, y0)…(x1, y1) (both ends in) is inside some enable circle — the union, as the game enables each entity by any camera's
    /// circle (DisableEntitiesSystem). First the cheap look: the four corners in one circle (a circle is convex); then tile by tile,
    /// stopping at the first tile out.</summary>
    public static bool EnableRectIn(IList<(float X, float Y)> cams, int x0, int y0, int x1, int y1, float r = EnableRadius)
    {
        if (cams == null || cams.Count == 0) return false;
        if (x1 < x0) { int t = x0; x0 = x1; x1 = t; }
        if (y1 < y0) { int t = y0; y0 = y1; y1 = t; }
        float rr = r * r;
        foreach (var c in cams)
        {
            float ax = x0 - c.X, bx = x1 - c.X, ay = y0 - c.Y, by = y1 - c.Y;
            if (ax * ax + ay * ay <= rr && bx * bx + ay * ay <= rr && ax * ax + by * by <= rr && bx * bx + by * by <= rr) return true;
        }
        for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
                if (!EnableIn(cams, x, y, r)) return false;
        return true;
    }
    /// <summary>12장 알릴 것 3: a base is loaded — with a range (box: the range's bounding box) every tile of the box inside the circles
    /// (RectInOne first: the cheap look), else the base disk as before (DiskIn).</summary>
    public static bool BaseIn(IList<LoadCircle> circles, (int x0, int y0, int x1, int y1)? box, int bx, int by, float baseR, LoadRing ring = LoadRing.Start)
        => box.HasValue ? RectInOne(circles, box.Value.x0, box.Value.y0, box.Value.x1, box.Value.y1, ring) || RectIn(circles, box.Value.x0, box.Value.y0, box.Value.x1, box.Value.y1, ring) : DiskIn(circles, bx, by, baseR, ring);
    /// <summary>12장 알릴 것 3: the base enabled — the box in the enable circles' union (EnableRectIn) with a range, else the disk in
    /// one enable circle (EnableDiskIn, as before).</summary>
    public static bool EnableBaseIn(IList<(float X, float Y)> cams, (int x0, int y0, int x1, int y1)? box, int bx, int by, float baseR)
        => box.HasValue ? EnableRectIn(cams, box.Value.x0, box.Value.y0, box.Value.x1, box.Value.y1) : EnableDiskIn(cams, bx, by, baseR);

    public static float Radius(LoadCircle c, LoadRing ring) => ring == LoadRing.Keep ? c.Keep : ring == LoadRing.Immediate ? c.Immediate : c.Start;
    // PugGeometry.Circle.Contains: (x − cx)² + (y − cy)² ≤ r² (the edge in)
    public static bool Contains(LoadCircle c, LoadRing ring, float x, float y)
    {
        float r = Radius(c, ring), dx = x - c.X, dy = y - c.Y;
        return r >= 0f && dx * dx + dy * dy <= r * r;
    }
    /// <summary>(a) tile (x, y) is inside some circle of ring (default Start: loaded once the loading caught up).</summary>
    public static bool TileIn(IList<LoadCircle> circles, int x, int y, LoadRing ring = LoadRing.Start)
    {
        if (circles == null) return false;
        for (int i = 0; i < circles.Count; i++) if (Contains(circles[i], ring, x, y)) return true;
        return false;
    }
    /// <summary>
    /// (b) the tiles of the rectangle [x0, x1] × [y0, y1] (both ends in) that no circle of ring holds — the union of the circles, as
    /// the game loads (each chunk by any circle). 0: all of it is in. A rectangle given upside down is turned round.
    /// </summary>
    public static int TilesOutside(IList<LoadCircle> circles, int x0, int y0, int x1, int y1, LoadRing ring = LoadRing.Start)
    {
        if (x1 < x0) { int t = x0; x0 = x1; x1 = t; }
        if (y1 < y0) { int t = y0; y0 = y1; y1 = t; }
        int n = 0;
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
                if (!TileIn(circles, x, y, ring)) n++;
        return n;
    }
    /// <summary>(b) every tile of the rectangle is inside the union of the circles of ring (TilesOutside = 0).</summary>
    public static bool RectIn(IList<LoadCircle> circles, int x0, int y0, int x1, int y1, LoadRing ring = LoadRing.Start)
    {
        // 검수 c8bstk 메모: as TilesOutside(…) == 0, stopping at the first tile out (a base far off is looked at every second)
        if (circles == null) return false;
        if (x1 < x0) { int t = x0; x0 = x1; x1 = t; }
        if (y1 < y0) { int t = y0; y0 = y1; y1 = t; }
        for (int x = x0; x <= x1; x++) for (int y = y0; y <= y1; y++) if (!TileIn(circles, x, y, ring)) return false;
        return true;
    }
    /// <summary>(b, stricter) one circle of ring holds the whole rectangle (a circle is convex: its four corners).</summary>
    public static bool RectInOne(IList<LoadCircle> circles, int x0, int y0, int x1, int y1, LoadRing ring = LoadRing.Start)
    {
        if (circles == null) return false;
        foreach (var c in circles)
            if (Contains(c, ring, x0, y0) && Contains(c, ring, x1, y0) && Contains(c, ring, x0, y1) && Contains(c, ring, x1, y1)) return true;
        return false;
    }
    /// <summary>
    /// A base of radius baseR round (bx, by) is loaded: one start circle holds its whole disk (the base tile within Start − baseR of it;
    /// a start circle smaller than the base: the base tile inside it).
    /// </summary>
    public static bool DiskIn(IList<LoadCircle> circles, int bx, int by, float baseR, LoadRing ring = LoadRing.Start)
    {
        if (circles == null) return false;
        foreach (var c in circles)
        {
            float r = Radius(c, ring), m = r - baseR > 0f ? r - baseR : r, dx = bx - c.X, dy = by - c.Y;
            if (r >= 0f && dx * dx + dy * dy <= m * m) return true;
        }
        return false;
    }
    /// <summary>
    /// 기지범위 v2 (design-v2.md 2-2 2, M8): every tile of the disk of radius r round (bx, by) — (x − bx)² + (y − by)² ≤ r², AIShareRules.InRadius
    /// — inside the union of the circles of ring. Unlike DiskIn a circle smaller than the disk never answers for it with the base tile alone.
    /// One circle holding the whole disk is looked at first (cheap), then tile by tile.
    /// </summary>
    public static bool DiskAllIn(IList<LoadCircle> circles, int bx, int by, int r, LoadRing ring = LoadRing.Start)
    {
        if (circles == null || circles.Count == 0) return false;
        foreach (var c in circles)
        {
            float cr = Radius(c, ring), dx = bx - c.X, dy = by - c.Y;
            if (cr >= r && Math.Sqrt(dx * dx + dy * dy) + r <= cr) return true;
        }
        for (int y = by - r; y <= by + r; y++)
            for (int x = bx - r; x <= bx + r; x++)
            {
                long ddx = x - bx, ddy = y - by;
                if (ddx * ddx + ddy * ddy > (long)r * r) continue;
                if (!TileIn(circles, x, y, ring)) return false;
            }
        return true;
    }
}
