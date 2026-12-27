// AIMemoryChanges — what one member's observation changed (기억 SQLite B4, 2026-11-23; design
// work/2026-11/2026-11-16-기억조회이전/design-v3.md 2.1 W4-W6, D5; the seam of efbadd22 put back with its hook). AIMemory.Observe
// makes one only while memsql is on (AIMemSql.On) and hands it to AIMemSql.Changes at the tick's end; with memsql off it is
// null and every producer's `changes?.X` does nothing (no list, no allocation). The producers fill it where they already
// change their own memory: AIMemory's ore loop and stations, AIFarm's plots and water, AICook's known pots.
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

internal sealed class AIMemoryChanges
{
    // A missing side means the tile was newly seen or forgotten. ObjectID.None can itself be an observed value.
    internal readonly List<(int2 tile, ObjectID? before, ObjectID? after)> Ores = new List<(int2, ObjectID?, ObjectID?)>();
    // every ore wall in view this tick, changed or not (the database's last_seen, its kind and tileset)
    internal readonly List<(int2 tile, ObjectID ore, int tileset)> OresSeen = new List<(int2, ObjectID, int)>();
    // Ore walls in view that cannot be damaged. known: the memory held the ore until this tick; else its present row in the database, if
    // there is one, is cleared once per session. The ore is still there: it is not one that went.
    internal readonly List<(int2 tile, ObjectID ore, bool known)> ImmuneOres = new List<(int2, ObjectID, bool)>();
    // Remembered ores forgotten because a teammate saw them go: this member did not see it itself.
    internal readonly List<(int2 tile, ObjectID ore)> SharedGoneOres = new List<(int2, ObjectID)>();
    // Absence follows two visible misses; an entity is available only on a sighting.
    internal readonly List<(int2 tile, ObjectID kind, Entity entity)> StationsSeen = new List<(int2, ObjectID, Entity)>();
    internal readonly List<(int2 tile, ObjectID kind)> StationsGone = new List<(int2, ObjectID)>();
    internal readonly List<(int2 tile, ObjectID kind)> StationsPurged = new List<(int2, ObjectID)>();
    internal readonly List<(int2 tile, bool present)> Water = new List<(int2, bool)>();
    internal readonly List<int2> WaterSeen = new List<int2>();   // every water tile in view at a water scan (every 5 s)
    // 희귀 자연 채집물 (Core/AIRareFinds.cs): every rare find in view at a scan (base tile, kind, size), and the ones forgotten
    // (two scans with the footprint in view without it)
    internal readonly List<(int2 tile, ObjectID kind, int2 size)> FindsSeen = new List<(int2, ObjectID, int2)>();
    internal readonly List<(int2 tile, ObjectID kind)> FindsGone = new List<(int2, ObjectID)>();

    // A remembered ore seen no longer there, or seen in a wall that cannot be damaged.
    internal void LostOre(int2 tile, ObjectID ore, bool immune)
    {
        if (immune) ImmuneOres.Add((tile, ore, true)); else Ores.Add((tile, ore, null));
    }

    // An owned pot may also be a crafting station. The two memories still update independently.
    internal void SawStation(int2 tile, ObjectID kind, Entity entity)
    {
        var sighting = (tile, kind, entity);
        if (!StationsSeen.Contains(sighting)) StationsSeen.Add(sighting);
    }

    internal void LostStation(int2 tile, ObjectID kind)
    {
        var missing = (tile, kind);
        if (!StationsGone.Contains(missing)) StationsGone.Add(missing);
    }

    internal void PurgedStation(int2 tile, ObjectID kind)
    {
        var purged = (tile, kind);
        if (!StationsPurged.Contains(purged)) StationsPurged.Add(purged);
    }
}
