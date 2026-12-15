// AIPathBreak — breakable natural objects on a planned route (2026-11-08 user decision "그것도 고치고": a big root blocking a
// corridor made "길 없음"; the user broke it and the AI came through at once). Unity-free (core-tests PB).
//
// The tunnel planner (AITunnel PlanBatch) prices a tile it can break like a wall: 1 + 2 x hits, hits = ceil(hp / (damage -
// reduction)); not breakable with the planned damage -> -1. Breakable here means a NATURAL obstacle: a big-root tile, or
// an object with a root / destructible component and health. Never anything a player placed or uses: a PlaceablePrefab
// (chests, stations, torches, fences, statues, anything built), a door or gate, a crafting station, a critter. Those
// stay impassable (doors keep their own door rule). Execution breaks it when the route reaches it (TunnelSkill:
// RootSkill for a root tile, BreakSkill for an object), the same pattern as mining a wall.
using System;
using System.Collections.Generic;

// crossfill X2 (2026-11-24 물건너기 설계 3-1): Fill — a water / pit / lava tile filled with a block on the way (AIFillCross; never in
// TunnelPlan.walls: TunnelPlan.fills). Only when the plan batch has fill caps; without them no tile is Fill.
public enum PathBreak : byte { None = 0, RootTile = 1, Object = 2, Fill = 3 }

public static class AIPathBreak
{
    // Whether an object blocking a tile may be planned through (broken on the way).
    // 검수 작은 것 9 (2026-11-08): a plant (PlantCD / GrowingCD) is never broken on the way — a planted crop of the host or of
    // this AI can carry DestructibleObjectCD and health (the break options leave a field crop that is still growing:
    // AIBrain.Candidates, AIFarmPlotBook.FieldUnripe), and the route had no such check; a wild plant stays an obstacle as well.
    public static bool NaturalBreakable(bool placeablePrefab, bool door, bool gate, bool station, bool critter, bool rootOrDestructible, int health, bool plant = false)
        => !placeablePrefab && !door && !gate && !station && !critter && !plant && rootOrDestructible && health > 0;

    // Hits with the planned damage (0 when it cannot be broken with it).
    public static int Hits(bool known, int hp, int red, int damage) => known && damage > red ? (int)Math.Ceiling(hp / (float)(damage - red)) : 0;

    // 사실 수정 2026-11-09 (재실기 #127): the game gives objects no hit may damage a damage reduction no weapon or pick
    // reaches (ore boulders: DamageReductionCD.reduction 99999999, health 12960480); a break choice there has no effect.
    public const int UnbreakableReduction = 1000000;
    public static bool Unbreakable(int reduction) => reduction >= UnbreakableReduction;

    // The planner's cost of a breakable tile (a wall or a breakable obstacle): 1 + 2 x hits, -1 when not breakable now.
    public static int Cost(bool known, int hp, int red, int damage) => known && damage > red ? 1 + 2 * Hits(known, hp, red, damage) : -1;

    public static string Label(PathBreak b) => b == PathBreak.RootTile ? "큰 뿌리" : b == PathBreak.Object ? "부술 물체" : b == PathBreak.Fill ? AIFillCross.Label : "벽";

    // 2026-11-08 검수 작은 것 6: one tile of a natural object `span` tiles across (its smaller side; 1 for a one-tile object).
    // Breaking it once opens every tile of it, but the route search prices tiles one by one: a way straight through a
    // 2x2 object crosses 2 of its tiles and paid the whole break twice. Each tile carries its share of the hits
    // (1 + 2 x hits / span, rounded up), so crossing it costs about one break. -1 when it cannot be broken.
    public static int ObjectTileCost(bool known, int hp, int red, int damage, int span)
    {
        if (!(known && damage > red)) return -1;
        int s = Math.Max(1, span);
        return 1 + (2 * Hits(known, hp, red, damage) + s - 1) / s;
    }

    // 2026-11-08 검수 작은 것 7: the damage a natural object on the route is broken with. BreakSkill swings the attack
    // weapon (AIBody.WeaponSlotForAttack), not the pick: a working melee weapon's damage when known, else the mining
    // damage (bare hands / the pick the planner priced walls with).
    public static int ObjectDamage(int miningDamage, int weaponDamage, bool weaponWorks) => weaponWorks && weaponDamage > 0 ? weaponDamage : miningDamage;
    // 가방상자 실기결함 1 / 검수 1 (test gap "이동 계획 뿌리 피해"): the damage a tile of the route is priced with — a natural
    // object the object hand's (breakDamage), a big root the pick's (rootDamage: a beam weapon passes over it), a wall the
    // mining damage (a beam weapon's too). damage is the plan's damage (planDamage) or a TEST ONLY override kept as given.
    public static int TileDamage(PathBreak kind, int damage, int planDamage, int rootDamage, int breakDamage)
        => kind == PathBreak.Object ? breakDamage : kind == PathBreak.RootTile ? (damage == planDamage ? rootDamage : damage) : damage;

    // Records one tile of a blocking object's footprint into breakable or unbreakable sets; critters never enter unbreakable.
    public static void RecordFootprint<TTile, TBreak>(
        TTile tile, bool critter, bool naturalBreakable, TBreak entry,
        IDictionary<TTile, TBreak> breakable, HashSet<TTile> unbreakable)
    {
        if (breakable == null) return;
        if (naturalBreakable) breakable[tile] = entry;
        else if (!critter && unbreakable != null) unbreakable.Add(tile);
    }

    // Removes any tile covered by a non-critter unbreakable object from the breakable map.
    public static void RemoveUnbreakable<TTile, TBreak>(
        IDictionary<TTile, TBreak> breakable, HashSet<TTile> unbreakable)
    {
        if (breakable == null || unbreakable == null) return;
        foreach (var u in unbreakable) breakable.Remove(u);
    }
}
