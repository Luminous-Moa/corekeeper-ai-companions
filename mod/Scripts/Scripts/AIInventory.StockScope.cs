// Active chest scope helpers shared by AIInventory, AIInventoryMenu, and AIChestStock.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIInventory
{
    internal static Func<long, int2, bool> JustLookedAt;

    internal static HashSet<int2> VisibleChestTiles(World world, Entity player)
    {
        var tiles = new HashSet<int2>();
        if (world == null || !world.IsCreated || player == Entity.Null) return tiles;
        foreach (var v in AIBase.ChestsInView(world, player)) tiles.Add(AIBody.TileOf(v.pos));
        return tiles;
    }

    internal static string TakeChestBaseId(int2 tile)
    {
        var bases = AIShare.SharedBases();
        int idx = AIShareBases.IndexAt(bases, tile.x, tile.y);
        return idx >= 0 ? (bases[idx].Id ?? "base") : "";
    }

    internal static bool IsActiveTakeChest(World world, Entity player, AIBase.ChestMem chest, HashSet<int2> visibleTiles = null, long nowUnix = 0)
    {
        if (chest == null) return false;
        string baseId = TakeChestBaseId(chest.tile);
        bool inView = visibleTiles != null
            ? visibleTiles.Contains(chest.tile)
            : MenuVisibleChest(world, player, chest) != Entity.Null;
        long unix = nowUnix > 0 ? nowUnix : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool justLooked = JustLookedAt != null && JustLookedAt(unix, chest.tile);
        return AIStockScope.IsActiveChest(baseId, inView, justLooked);
    }
}
