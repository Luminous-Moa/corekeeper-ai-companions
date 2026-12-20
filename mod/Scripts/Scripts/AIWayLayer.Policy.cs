using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

internal static partial class AIWayLayer
{
    internal readonly struct WalkPolicyResult
    {
        public readonly Func<int2, ObjectID, bool> ClosePlaced;
        public readonly bool FillOn;
        public readonly bool OpenOwnEdge;
        public readonly bool StartTrapped;

        public WalkPolicyResult(
            Func<int2, ObjectID, bool> closePlaced,
            bool fillOn,
            bool openOwnEdge,
            bool startTrapped)
        {
            ClosePlaced = closePlaced;
            FillOn = fillOn;
            OpenOwnEdge = openOwnEdge;
            StartTrapped = startTrapped;
        }
    }

    // Returns the unified in-base placed-wall closer, dig-fill flag, and trapped-start state for a walk.
    internal static WalkPolicyResult WalkPolicy(
        World server,
        Entity player,
        TunnelSkill walk,
        Func<int2, ObjectID, bool> preClose,
        bool allowEdge)
    {
        bool openOwnEdge = !allowEdge && AIBrain.MoveTrappedEdge(server, player, walk);
        bool skipDigFill = walk == null || walk.UserCommand || walk.WalkOnly
            || AITestControl.Held || ReferenceEquals(preClose, TunnelSkill.WallsClosed);
        if (skipDigFill) return new WalkPolicyResult(null, false, openOwnEdge, false);
        bool startTrapped = AIBrain.MoveTrappedOpen(walk);
        var closer = PlacedWallCloser(server, player);
        return new WalkPolicyResult(closer, true, openOwnEdge, startTrapped);
    }

    private static HashSet<(int x, int y)> ReadWidenSeals()
    {
        try { return AIBasePlan.SealWallsHook(); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("way-policy: the widen seal walls failed (none read)", e); return null; }
    }

    // Returns a reusable per-walk wall classifier using in-base scope and the 4 placed-wall sources.
    internal static Func<int2, ObjectID, PlacedWallInfo> ClassifyWall(World server, Entity player)
    {
        string world = AIPlayerSpikeMod.WorldId ?? "";
        int sealFrame = Time.frameCount;
        HashSet<(int x, int y)> widenSeals = ReadWidenSeals();
        HashSet<ObjectID> craftable = null;
        return (p, obj) =>
        {
            var bases = AIShare.SharedBases();
            int f = Time.frameCount;
            if (f != sealFrame) { sealFrame = f; widenSeals = ReadWidenSeals(); }
            bool seal = widenSeals != null && widenSeals.Contains((p.x, p.y));
            bool mine = !seal && AIEdge.AnyRememberedWall(p);
            bool inBase = !seal && (mine || AIShareBases.InAny(bases, p.x, p.y));
            bool ledger = inBase && !mine && AIPlacedWallBook.ContainsWall(world, p.x, p.y);
            return DigFillRules.ClassifyPlacedWall(
                inBase, seal, mine, ledger,
                obj == ObjectID.None ? (Func<bool>)null : () => AIWallData.IsCraftableWall(server, player, obj, ref craftable),
                () => obj.ToString());
        };
    }

    internal static Func<int2, ObjectID, bool> PlacedWallCloser(World server, Entity player)
    {
        var classify = ClassifyWall(server, player);
        return (p, obj) => classify(p, obj).IsPlaced;
    }

    // Evaluates whether the player is enclosed within the decision window using the unified trapped rule.
    internal static TrappedVerdict Trapped(
        World server,
        Entity player,
        AIExploreJudge.Look look = null,
        Func<int2, ObjectID, bool> placedWall = null,
        bool protectOwnEdge = false,
        AITileReader tr = null,
        int miningDamage = -1,
        int radius = AIWayRules.TrappedRadius)
    {
        try
        {
            using (AIFrameProf.S("way.trapped"))
            {
                var pos = AIWallData.BodyPos(server, player);
                var lk = look;
                if (lk == null)
                {
                    var stand = AIEdge.StandTile(server, pos);
                    lk = AITravel.Judge(AITravel.Cell(stand));
                }
                if (lk == null) return TrappedVerdict.Unavailable;
                var reader = tr ?? new AITileReader(server);
                int dmg = miningDamage >= 0 ? miningDamage : AITunnel.PlannedDamage(server, player, out _, out _);
                var halfView = AIVision.HalfExtents();
                var objBlocked = AIObjects.BlockedInView(server, player, out _);
                var breakables = objBlocked != null && objBlocked.Count > 0 ? AIObjects.BreakableInView(server, player) : null;
                var placed = placedWall ?? PlacedWallCloser(server, player);
                bool edgeActive = protectOwnEdge && AIEdge.AnyPlanActive;
                var byTileset = new Dictionary<int, (int hits, ObjectID obj)>();
                var byRoot = new Dictionary<int, int>();
                int rootDmg = -1;
                int breakDmg = -1;
                int GetRootDmg()
                {
                    if (rootDmg < 0)
                    {
                        bool canRoot = AIBody.CanHold(server, player, true, out _, out _, wall: false);
                        rootDmg = canRoot ? AITunnel.PlannedDamage(server, player, out _, out _, wall: false) : 0;
                    }
                    return rootDmg;
                }
                int GetBreakDmg()
                {
                    if (breakDmg < 0)
                    {
                        bool canBreak = AIBody.CanHitObject(server, player, out _, out _);
                        breakDmg = canBreak ? AITunnel.PlannedBreakDamage(server, player, GetRootDmg(), out _) : 0;
                    }
                    return breakDmg;
                }
                return AIWayRules.Trapped(
                    lk,
                    c => CanPassTrappedCell(server, player, pos, halfView, reader, dmg, GetRootDmg, GetBreakDmg,
                        objBlocked, breakables, byTileset, byRoot, placed, edgeActive, new int2(c.x, c.y)),
                    radius,
                    blockedWalk: c => !AITravel.KnownWalkable(new int2(c.x, c.y))
                        || !CanPassBlockedWalkCell(player, pos, halfView, GetBreakDmg, objBlocked, breakables, new int2(c.x, c.y)));
            }
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("way-policy: trapped check failed (treated as unknown)", e);
            return TrappedVerdict.Unavailable;
        }
    }

    private static bool CanPassBlockedWalkCell(
        Entity player,
        float3 pos,
        float2 halfView,
        Func<int> getBreakDmg,
        HashSet<int2> objBlocked,
        Dictionary<int2, AIObjects.Breakable> breakables,
        int2 t)
    {
        if (objBlocked == null || objBlocked.Count == 0 || !objBlocked.Contains(t)) return true;
        bool door = AIEdge.PassDoorTile(t);
        bool seen = AIVision.CanSee(pos, (float2)t, halfView);
        bool obj = seen;
        bool crit = obj && AIObjects.CritterOnly(player, t);
        AIObjects.Breakable b = default;
        bool brk = obj && !crit && breakables != null && breakables.TryGetValue(t, out b);
        int hits = brk ? AIPathBreak.Hits(true, b.hp, b.red, getBreakDmg()) : 0;
        var cell = new EscapeCellInput(door, walkableNow: true, root: false, hits: hits, seen: seen,
            objectBlocked: obj, critterOnly: crit, breakableObject: brk);
        return AIWayRules.CanPassNonWallOnEscape(in cell);
    }

    private static bool CanPassWallOnEscape(
        World server,
        int dmg,
        Dictionary<int, (int hits, ObjectID obj)> byTileset,
        Func<int2, ObjectID, bool> placed,
        bool edgeActive,
        int2 t,
        int tileset)
    {
        if (edgeActive && AIEdge.OpensEdge(t)) return AIWayRules.CanPassOnEscape(false, true, false, false, 0, true);
        if (tileset == AIMapWhy.UnknownTileset) return true;
        if (!byTileset.TryGetValue(tileset, out var w))
        {
            bool known = AIWallData.TryGet(server, tileset, out int hp, out int red, out ObjectID obj);
            w = (AIPathBreak.Hits(known, hp, red, dmg), obj);
            byTileset[tileset] = w;
        }
        bool isProtected = placed != null && placed(t, w.obj);
        return AIWayRules.CanPassOnEscape(false, true, false, false, w.hits, isProtected);
    }

    private static bool CanPassRootOnEscape(
        World server,
        Func<int> getRootDmg,
        Dictionary<int, int> byRoot,
        bool walkableNow,
        bool seen,
        int tileset)
    {
        if (!seen && tileset == AIMapWhy.UnknownTileset) return true;
        int rh = 0;
        if (tileset != AIMapWhy.UnknownTileset && !byRoot.TryGetValue(tileset, out rh))
        {
            bool ok = AIWallData.TryGetTile(server, TileType.bigRoot, tileset, out int rhp, out int rred, out _);
            rh = AIPathBreak.Hits(ok, rhp, rred, getRootDmg());
            byRoot[tileset] = rh;
        }
        var rootIn = new EscapeCellInput(false, walkableNow, true, rh, seen, false, false, false);
        return AIWayRules.CanPassNonWallOnEscape(in rootIn);
    }

    private static bool CanPassTrappedCell(
        World server,
        Entity player,
        float3 pos,
        float2 halfView,
        AITileReader tr,
        int dmg,
        Func<int> getRootDmg,
        Func<int> getBreakDmg,
        HashSet<int2> objBlocked,
        Dictionary<int2, AIObjects.Breakable> breakables,
        Dictionary<int, (int hits, ObjectID obj)> byTileset,
        Dictionary<int, int> byRoot,
        Func<int2, ObjectID, bool> placed,
        bool edgeActive,
        int2 t)
    {
        if (AIEdge.PassDoorTile(t)) return AIWayRules.CanPassOnEscape(true, false, false, false, 0, false);
        bool seen = AIVision.CanSee(pos, (float2)t, halfView);
        if (seen)
        {
            tr.Read(t, out var cell);
            if (cell.HasWall) return !cell.HasImmune && CanPassWallOnEscape(server, dmg, byTileset, placed, edgeActive, t, cell.Wall.tileset);
            bool walkableNow = cell.Walkable && !(cell.HasWater && !cell.HasBridge);
            if (cell.HasRoot) return CanPassRootOnEscape(server, getRootDmg, byRoot, walkableNow, true, cell.Root.tileset);
            bool obj = objBlocked != null && objBlocked.Contains(t);
            bool crit = obj && AIObjects.CritterOnly(player, t);
            AIObjects.Breakable b = default;
            bool brk = obj && !crit && breakables != null && breakables.TryGetValue(t, out b);
            int hits = brk ? AIPathBreak.Hits(true, b.hp, b.red, getBreakDmg()) : 0;
            var nonWall = new EscapeCellInput(false, walkableNow, false, hits, true, obj, crit, brk);
            return AIWayRules.CanPassNonWallOnEscape(in nonWall);
        }
        if (!AITravel.TryGetObservedTile(t, out var obs)) return false;
        if (obs.Why == AIMapWhy.ImmuneWall) return false;
        if (obs.Why == AIMapWhy.Wall) return CanPassWallOnEscape(server, dmg, byTileset, placed, edgeActive, t, obs.Tileset);
        if (obs.Why == AIMapWhy.Root) return CanPassRootOnEscape(server, getRootDmg, byRoot, false, false, obs.Tileset);
        if (obs.Why == AIMapWhy.Unknown) return true;
        bool oovWalkable = obs.State == AITravel.MapWalk && !obs.WaterOverGround;
        var oovNonWall = new EscapeCellInput(false, oovWalkable, false, 0, false, false, false, false);
        return AIWayRules.CanPassNonWallOnEscape(in oovNonWall);
    }
}
