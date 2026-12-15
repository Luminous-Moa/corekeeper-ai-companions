// AIFillCrossGame — the game reads of crossfill (물·구덩이·용암 건너기, work/2026-11/2026-11-24-물건너기-설계/design.md 2절 · 3-1): which
// bag items fill which tiles (the game's placement flags, as AIPlaceSpot.CanGoOnWater reads them), and the plan batch's capture
// (AITunnel.PlanBatch.FillCapsFor): the bag's fill items and the bases' range, read once a batch on the main thread (M9).
using System;
using System.Collections.Generic;
using Pug.Properties;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;

public static class AIFillCrossGame
{
    // the game's placement-settings flag and its tile flags (decomp PlacementHandler.cs:577-579, 870-872): pit, lava (water: AIPlaceSpot)
    const int SettingsFlag = -975748197, PitFlag = -1827158511, LavaFlag = -1535225238;
    static readonly Dictionary<ObjectID, bool> _onPit = new Dictionary<ObjectID, bool>(), _onLava = new Dictionary<ObjectID, bool>(), _ground = new Dictionary<ObjectID, bool>();

    static bool Flag(Dictionary<ObjectID, bool> cache, ObjectID item, int flag)
    {
        if (cache.TryGetValue(item, out bool v)) return v;
        v = false;
        try { var pr = PugDatabase.GetComponent<ObjectPropertiesCD>(item, 0); v = pr.IsValid && pr.Has(SettingsFlag) && pr.Has(flag); }
        catch (Exception e) { AIPlayerSpikeMod.Log($"CROSSFILL: placement flag {flag} of {item} unreadable ({e.GetType().Name}); no"); }
        cache[item] = v;
        return v;
    }
    /// <summary>The game's canPlaceOnPit of this item.</summary>
    public static bool CanGoOnPit(ObjectID item) => Flag(_onPit, item, PitFlag);
    /// <summary>The game's canBePlacedOnLava of this item.</summary>
    public static bool CanGoOnLava(ObjectID item) => Flag(_onLava, item, LavaFlag);
    /// <summary>A wall block that puts ground on a tile with no ground / bridge (decomp PlaceObjectSlot.GetTileTypeToPlace: the ground tile item
    /// of its tileset exists).</summary>
    public static bool MakesGround(ObjectID item)
    {
        if (_ground.TryGetValue(item, out bool v)) return v;
        v = false;
        try { var info = PugDatabase.GetObjectInfo(item, 0); v = info != null && info.tileType == TileType.wall && PugDatabase.TryGetTileItemInfo(TileType.ground, info.tileset) != null; }
        catch (Exception e) { AIPlayerSpikeMod.Log($"CROSSFILL: ground of {item} unreadable ({e.GetType().Name}); no"); }
        _ground[item] = v;
        return v;
    }
    /// <summary>The ground fix's fill item: a wall block that makes ground (MakesGround), or a ground tile item (TileType.ground); tileset: the
    /// ground it makes (the Tileset name). The placing flags (pit · water) are FillFault's.</summary>
    public static bool GroundFillOf(ObjectID item, out string tileset)
    {
        tileset = "";
        try
        {
            var info = PugDatabase.GetObjectInfo(item, 0);
            if (info == null) return false;
            if (info.tileType == TileType.ground || info.tileType == TileType.wall && MakesGround(item)) { tileset = ((Tileset)info.tileset).ToString(); return true; }
        }
        catch (Exception e) { AIPlayerSpikeMod.Log($"GROUNDFIX: ground of {item} unreadable ({e.GetType().Name}); no"); }
        return false;
    }
    /// <summary>A fill block of the 200 carried (design 4-1): a wall block that goes on water and makes ground (bridges not counted).</summary>
    public static bool IsFillBlock(ObjectID item) => item != ObjectID.None && !IsBridge(item) && MakesGround(item) && AIPlaceSpot.CanGoOnWater(item);
    public static bool IsBridge(ObjectID item) { try { var info = PugDatabase.GetObjectInfo(item, 0); return info != null && AIPlaceGoal.TileGoesOnWater(info.tileType); } catch { return false; } }

    /// <summary>One bag item as a fill item, or null (no wall block that makes ground and no bridge). The water flag is the game's
    /// (AIPlaceSpot.CanGoOnWater, a bridge by its tile type).</summary>
    public static FillItem? ItemOf(ObjectID id, int n)
    {
        if (id == ObjectID.None || n <= 0) return null;
        if (IsBridge(id)) return new FillItem((int)id, n, true, true, false, false);
        if (!MakesGround(id)) return null;
        bool w = AIPlaceSpot.CanGoOnWater(id), p = CanGoOnPit(id), l = CanGoOnLava(id);
        if (!w && !p && !l) return null;
        return new FillItem((int)id, n, false, w, p, l);
    }
    /// <summary>The bag's fill items (design 3-3: the bag count, read with the batch).</summary>
    public static List<FillItem> Bag(World server, Entity player)
    {
        var l = new List<FillItem>();
        foreach (var kv in AIBody.InventoryCounts(server, player)) { var it = ItemOf(kv.Key, kv.Value); if (it.HasValue) l.Add(it.Value); }
        l.Sort((a, b) => a.Id.CompareTo(b.Id));   // one order (the dictionary's is not)
        return l;
    }
    /// <summary>The fill blocks in the bag (bridges not counted: design 4-1, the blocks carried).</summary>
    public static int BlocksInBag(World server, Entity player) { int n = 0; foreach (var it in Bag(server, player)) if (!it.Bridge) n += it.N; return n; }

    /// <summary>Design 3-1 (M9): a tile in a base — the shared base judgement (AIShareBases.IndexAt: the main base's range with its moat,
    /// a base with none by the share radius); the bases read once here, the planner asks the returned test per tile (the range hook reads
    /// one snapshot: no path string or lock per call). 기지범위-판정-통일 (2026-11-26): AIBaseArea.CoverTest — the range read a second way —
    /// is gone; the shared judgement already answers by the same range.</summary>
    public static Func<int, int, bool> BaseTest()
    {
        List<ShareBase> bases;
        try { bases = new List<ShareBase>(AIShare.SharedBases()); } catch { bases = new List<ShareBase>(); }
        return (x, y) => AIShareBases.IndexAt(bases, x, y, AIShareRules.TidyRadius) >= 0;
    }

    /// <summary>The plan batch's capture (AITunnel.PlanBatch.FillCapsFor; an empty bag: caps with no item).</summary>
    public static FillCaps Capture(World server, Entity player, float3 pos)
    {
        var caps = new FillCaps();
        try { caps.Items.AddRange(Bag(server, player)); } catch (Exception e) { AIPlayerSpikeMod.LogError("crossfill: the bag read failed (no fill)", e); return null; }
        // (an empty bag too: the tiles' kinds are read for the facts — "블록 없음" — and nothing is a fill tile)
        caps.InBase = BaseTest();
        // 검수 I3 (다): the cells this member failed to fill and the kinds it turned off, as its failure memory holds them (10 min, a cell
        // sooner when its layers change) — no fill tile (every plan of it: options and walks alike)
        var bans = AIWayLayer.Memory.FillBans();
        if (bans.Cells.Count > 0) caps.Banned = (x, y) => bans.Cells.Contains((x, y));
        if (bans.Kinds.Count > 0) caps.KindOff = k => bans.Kinds.Contains(k);   // 재검수 R1
        caps.BanHash = AIFillCross.ComputeBanHash(bans.Cells, bans.Kinds);
        return caps;
    }

    /// <summary>Design S11: once a session, every wall-tile item and bridge of the game with its water / pit / lava flags and whether it
    /// makes ground (CROSSFILL-ITEMS lines) — the live run closes the block list with them.</summary>
    static bool _logged;
    public static void LogItemsOnce()
    {
        if (_logged) return;
        _logged = true;
        try
        {
            var lines = new List<string>(); int n = 0;
            foreach (ObjectID id in Enum.GetValues(typeof(ObjectID)))
            {
                ObjectInfo info;
                try { info = PugDatabase.GetObjectInfo(id, 0); } catch { continue; }
                if (info == null || info.tileType != TileType.wall && !AIPlaceGoal.TileGoesOnWater(info.tileType)) continue;
                n++;
                lines.Add($"{id}:{(IsBridge(id) ? "bridge" : "wall")} ts={info.tileset} water={(AIPlaceSpot.CanGoOnWater(id) ? 1 : 0)} pit={(CanGoOnPit(id) ? 1 : 0)} lava={(CanGoOnLava(id) ? 1 : 0)} ground={(MakesGround(id) ? 1 : 0)}");
                if (lines.Count == 20) { AIPlayerSpikeMod.Log("CROSSFILL-ITEMS " + string.Join(" | ", lines)); lines.Clear(); }
            }
            if (lines.Count > 0) AIPlayerSpikeMod.Log("CROSSFILL-ITEMS " + string.Join(" | ", lines));
            AIPlayerSpikeMod.Log($"CROSSFILL-ITEMS total {n} (wall-tile items and bridges)");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("crossfill: the item list log failed", e); }
    }

    // ---- crossfill X7 (2026-11-24 물건너기 설계 4-3 · 4-4, S6): the base chests' fill blocks and the walls round a destination
    /// <summary>The fill blocks this member may take now from the chests of the base at (bx, by) — main base or outpost (S6: BlockRows takes the
    /// main base's and every wall item; here the leaving base's and fill blocks only), the widen take's filters (BlocksTakeable: the chest
    /// stands, not the host's open one, the share lets it take); nearest to (fromX, fromY) first.</summary>
    public static List<(int x, int y, string item, int may)> ChestRows(World server, Entity player, float bx, float by, float fromX, float fromY)
    {
        var mem = new List<(int x, int y, string item, int n)>();
        foreach (var c in AIBase.OwnChests())
        {
            if (!AIShareBases.InBaseAt(bx, by, c.tile.x, c.tile.y, AIShareRules.TidyRadius)) continue;
            foreach (var kv in c.items) if (kv.Value > 0 && IsFillBlock(kv.Key)) mem.Add((c.tile.x, c.tile.y, kv.Key.ToString(), kv.Value));
        }
        if (mem.Count == 0) return new List<(int x, int y, string item, int may)>();
        mem.Sort((a, b) => ((a.x - fromX) * (a.x - fromX) + (a.y - fromY) * (a.y - fromY)).CompareTo((b.x - fromX) * (b.x - fromX) + (b.y - fromY) * (b.y - fromY)));
        var there = new HashSet<(int x, int y)>();
        foreach (var c in AIBase.ChestsWhere(server, player, t => AIShareBases.InBaseAt(bx, by, t.x, t.y, AIShareRules.TidyRadius))) { var t = AIBody.TileOf(c.pos); there.Add((t.x, t.y)); }
        var use = AIBaseTidyRun.HostUse();
        return AIBaseWiden.BlocksTakeable(mem, t => there.Contains(t), t => AIHostUse.Using(use, t.x, t.y, 1, 1), (item, x, y, n) => AIShare.ChestTakeAllowed(item, x, y, n, n, out _));
    }
    /// <summary>Counts remembered fill-block wall tiles within AroundR of (x, y) using observed travel memory.</summary>
    public static Dictionary<string, int> NearWalls(int x, int y)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        var names = new Dictionary<int, string>();
        int r = AIBlockCarry.AroundR;
        for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            {
                var t = new int2(x + dx, y + dy);
                if (!AITravel.TryGetObservedTile(t, out var obs)) continue;
                if (obs.Why != AIMapWhy.Wall || obs.Tileset == AIMapWhy.UnknownTileset) continue;
                if (!names.TryGetValue(obs.Tileset, out string n))
                {
                    n = "";
                    try { var info = PugDatabase.TryGetTileItemInfo(TileType.wall, obs.Tileset); if (info != null && IsFillBlock(info.objectID)) n = info.objectID.ToString(); } catch { }
                    names[obs.Tileset] = n;
                }
                if (n == "") continue;
                d.TryGetValue(n, out int k); d[n] = k + 1;
            }
        return d;
    }
}
