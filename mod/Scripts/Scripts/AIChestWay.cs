// AIChestWay — the one place a chest's way is recorded and asked. The record is this member's failure memory (Core/AIWayMemory.Targets.cs
// through AIWayLayer.Memory): a plan that found no way to a chest writes NotFound (a way not found, PlanNone: 3 minutes, or until a way
// is found to it — a plan here, a recheck after the member's map or best tool moved on); a plan that reaches the chest (AIInventory.
// ErrandRoute, in reach or a whole way) and opening the chest (AIBase.NoteOpened) write Found. A walk to a chest that failed is the
// failure memory's walk failure at the chest's cell (the way layer and StoredTakeNoRoute note it: 45 s); Found lets both go. Of reads the record only (wherever the member stands) and
// never searches; the report's chest sums, team.shared's walking share and the base chests' room judgements read it. Check may search:
// the plan check and the take block words ask it, and a search with no plan writes NotFound there.
using System.Runtime.CompilerServices;
using Unity.Entities;
using Unity.Mathematics;

public static class AIChestWay
{
    // What is known now of the way to the chest at tile: the record only, never a path search (outside a member's scope: none, said
    // once a calling place)
    public static ChestWay Of(int2 tile, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) => AIWayLayer.Memory.ChestWayAt(tile, file, line);

    // The record. The only writers of the chest's way.
    internal static void Found(int2 tile) => AIWayLayer.Memory.ChestFound(tile);
    internal static void PlanFound(int2 tile) => AIWayLayer.Memory.Planned(tile, WayPlanSays.Found, "", $"chest:{tile.x},{tile.y}");
    internal static void NotFound(int2 tile, int2? from, string why) => AIWayLayer.Memory.NoteChestNoWay(tile, from, why);

    // A plan that reaches the chest itself (not a first leg to the decision window's edge).
    public static bool Reaches(TunnelPlan p) => p != null && !p.partial;

    // A check that may search: a NoWay record answers; else AIInventory.ErrandRoute (a plan that reaches the chest writes Found there);
    // no usable route (no plan, ShutLeg pocket, or noCloser partial) → NotFound here, from where the member stands, with the walk's words;
    // a progressing first leg (partial, not ShutLeg/noCloser) writes no record either way.
    internal static ChestWay Check(World world, Entity player, AIBase.ChestMem chest, AITunnel.MaterialPlans materialPlans = null)
    {
        if (chest == null) return default(ChestWay);
        var known = Of(chest.tile);
        if (known.NoWay) return known;
        AIInventory.ErrandRoute(world, player, chest, out int steps, out string why, materialPlans: materialPlans);
        if (steps >= 0) return Of(chest.tile);
        NotFound(chest.tile, AIBody.TileOf(AIBody.Pos(world, player)), why);
        return Of(chest.tile);
    }

    // The records' stamp and the first time one lets go by its time (the chest snapshot's cache key).
    internal static int Ver => AIWayLayer.Memory.ChestVer;
    internal static float EarliestExpiry => AIWayLayer.Memory.ChestExpiry();
}
