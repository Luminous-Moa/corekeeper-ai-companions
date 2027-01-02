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
        caps.HasBagBoat = AIBoat.HasBagBoat(server, player);
        caps.RidingBoat = AIBoat.IsRiding(server, player);
        caps.HasUnrecoveredInWindow = AIBoat.HasBoardableInWindow(server, pos);
        caps.HasOwnBoatAt = AIBoat.HasBoardableBoatAt;
        caps.RemainingSeaFillBudget = AIBoat.RemainingSeaFillBudget;
        if (AIBoat.S.FilledWater != null)
        {
            var filled = new HashSet<int2>(AIBoat.S.FilledWater);
            caps.AlreadyBridged = (x, y) => filled.Contains(new int2(x, y));
        }
        AITileReader reader = null;
        bool? Water(int x, int y)
        {
            var t = new int2(x, y);
            if (!AIVision.CanSee(pos, t)) return AITravel.TryGetObservedTile(t, out var v)
                ? (bool?)(!v.WaterOverGround && AIMapWhy.IsWater(v.Why)) : null;
            if (reader == null) reader = new AITileReader(server);
            return AIBoat.IsNavigableWaterTile(reader, t);
        }
        caps.IsSeaWater = (x, y) =>
        {
            var t = new int2(x, y);
            if (!AIVision.CanSee(pos, t)) return AITravel.KnownSeaWater(t);
            if (reader == null) reader = new AITileReader(server);
            return AIBoat.IsSeaWaterTile(server, reader, t);
        };
        caps.IsSeaWideWater = (x, y) => caps.IsSeaWater(x, y) && AIBoatRules.IsWideWaterSpan(x, y, Water, true);
        caps.IsNonSeaWideWater = (x, y) => !caps.IsSeaWater(x, y) && AIBoatRules.IsWideWaterSpan(x, y, Water, false);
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
}
