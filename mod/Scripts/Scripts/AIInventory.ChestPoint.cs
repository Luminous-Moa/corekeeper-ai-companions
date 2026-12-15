// The look / sort_chest goals' chest: the known chests as their pick reads them (Core/AIChestPoint.cs), whether a where names
// a known chest, and the goal's one errand row to the picked chest.
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIInventory
{
    // Every known chest with what is known of its used slots: a chest in view is read now, a base table row read fresh is the
    // table's count, anything else is the memory's count (not confirmed).
    internal static List<ChestPointRow> ChestPointRows(World world, Entity player)
    {
        var at = AIBody.Pos(world, player).xz;
        var views = AIBase.ChestsInView(world, player);
        var rows = new List<ChestPointRow>();
        foreach (var m in AIBase.KnownChests())
        {
            var view = views.Find(v => v.id == m.id && math.all(AIBody.TileOf(v.pos) == m.tile));
            bool table = AIBaseStockTake.ConfirmedTable(m.fromTable, m.tableFresh, m.openedUnix);
            rows.Add(new ChestPointRow
            {
                X = m.tile.x, Y = m.tile.y, InMainBase = AIBase.InMainBase(m.tile), OpenedUnix = m.openedUnix,
                Dist = math.distance(at, (float2)m.tile),
                Used = view != null ? view.slots - view.free : math.max(0, m.slots - m.free),
                Confirmed = view != null || table,
            });
        }
        return rows;
    }

    // null when the where names at least one known chest, else why not
    internal static string ChestPointKnownWhy(World world, Entity player, string where)
    {
        string w = AIChestPointRules.GoalWhere(where);
        return AIChestPointRules.Scope(w, ChestPointRows(world, player)).Count > 0 ? null : AIChestPointRules.NoChestWhy(w);
    }

    // the chest a look / sort_chest goal with that where goes to now (AIChestPointRules.PickLook / PickSort)
    internal static ChestPointPick PickChestPoint(World world, Entity player, GoalKind kind, string where)
        => AIChestPointRules.Pick(kind, where, ChestPointRows(world, player));

    // The goal's one row: the errand to the chest at tile (errand_look opens and reads it, errand_sort opens it and asks the
    // sort). null with why: the chest's memory is gone, the bag cannot be used now, or no way to it is known.
    internal static AICandidate ScriptChestPointRow(World world, Entity player, AIGoal g, int2 tile, out string why)
    {
        why = null;
        if (g == null || !AIChestPointRules.IsVerb(g.kind)) return null;
        string where = $"chest:{tile.x},{tile.y}";
        var memory = AIBase.KnownChests().Find(c => math.all(c.tile == tile));
        if (memory == null) { why = $"고른 상자 {where}의 기억이 사라짐(부서졌거나 다른 것으로 바뀜)"; return null; }
        why = Gate(world, player); if (why != null) return null;
        string route = ErrandRoute(world, player, memory, out int steps);
        if (steps < 0) { why = ErrandNoWayText(where, route); return null; }
        bool sort = g.kind == GoalKind.SortChest;
        var move = ErrandMove(sort ? "errand_sort" : "errand_look", memory, ObjectID.None, -1, 1, -1, default,
            sort ? $"상자 {where} 정렬 — 그 상자로 걸어가 열고 게임 정렬을 요청함(같은 물품을 합친 뒤 종류순). {route}"
                 : $"상자 {where} 열어 보기 — 그 상자로 걸어가 열어 지금 내용을 기억함(물품은 옮기지 않음). {route}");
        move.goal = g;
        var stale = Stale(world, player, move);
        if (stale != null) { why = stale; return null; }
        return MenuCandidate(move);
    }
}
