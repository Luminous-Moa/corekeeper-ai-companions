// AIBasePlanFacts — 기지 설계 ①단계 B8b (설계 2026-11-15-기지설계-1단계 design.md 3.2 · 6A.2 · 6A.3, 9장 B8 줄 (고침 6 B8b);
// plan-b8.md 1.4 '읽기 끝 콜백', 7장 4번): what the game's read gives the base_plan input besides the area-input — the rules here,
// the game reads in AIBasePlan.cs (ReadDone, the game thread, the one frame the read ends). Unity-free: core-tests BASEPLANFACTS.
//   ReadBoxes    the tiles the overlay is read for: the map's window (AIBasePlanMap.WindowBoxes: the range's box + 6 at most
//                64×64, the widen band) and 2 tiles more (the dig rules look at a dug tile's neighbours)
//   TilesToRead  of those, the codes the overlay changes: '.' (tilled, not hoeable, the ground's tileset), '#' and 'B' (an immune
//                layer: Check 5; a tile not read is not dug — review-b8b 좋음 5), and a crop object's tiles ('O' of a plant on tilled ground, not a planter). No '=': the rails are
//                the area-input's (S4 C2 AreaInput.rails, read in the same pass — BasePlanInput.Rail reads both: 검수 G4 one rule)
//   TileOf       one read cell → its PlanTile (null: nothing to add — the map draws the area code as it is)
//   Overlay      every tile read → input.Tiles, the immune tiles back (BaseDigFacts.Immune)
//   DigFacts     the dig facts from the game's tables taken on the game thread (the worker thread builds the map: no game call in
//                a Func) — the ledger (null: none read, or its file broken: nothing dug), the walls a member remembers placing, the
//                wall tilesets' data · explosive · made-by-a-recipe rows, the members' best pickaxe, the immune tiles, the map before
//   PlacedBy     the team board's stations an AI member placed → the object's tile → the member
//   Water and lava (해자, S4 96e8c65e: AIBaseArea.Covers is true on the moat's water too): nothing here reads Covers; a water or
//   lava tile is '~' / '^' in the area-input and is read for no overlay, so it stays out of the farm, the slots and the walk
//   (AIBasePlanRules: farm '.,gdp', slot '.,=g', walk '.,dpg=rNT').
using System;
using System.Collections.Generic;

/// <summary>One tile as the game read it for the overlay (AITileReader: one pass over its layers).</summary>
public struct PlanCellRead
{
    public bool Loaded;          // its sub map is loaded (an unloaded tile reads as the default wall: nothing is taken from it)
    public bool Dug;             // a dugUpGround or wateredGround layer (AIFarm.IsDug's rule)
    public bool Immune;          // an immune layer
    public bool TopGround;       // the top layer is ground (the hoe's rule: AIFarm NewPlotOk)
    public bool TopDug;          // the top layer is dug-up or watered ground
    public string TopTileset;    // the top layer's tileset name (ground or dug ground: the ground line's tileset)
    public bool? Hoeable;        // the top ground's tileset is in the game's hoeable list (null: the list is not known — let the hoe try)
}

public static class AIBasePlanFacts
{
    public const int ReadMargin = 2;

    /// <summary>The boxes the overlay is read in: the map's window (main, band) and ReadMargin more, clipped to the area.</summary>
    public static List<(int x0, int y0, int x1, int y1)> ReadBoxes(BasePlanInput input)
    {
        var l = new List<(int x0, int y0, int x1, int y1)>();
        var a = input?.Area;
        if (a == null || a.n <= 0) return l;
        foreach (var b in AIBasePlanMap.WindowBoxes(input))
        {
            int x0 = Math.Max(a.loX, b.x0 - ReadMargin), y0 = Math.Max(a.loY, b.y0 - ReadMargin);
            int x1 = Math.Min(a.loX + a.n - 1, b.x1 + ReadMargin), y1 = Math.Min(a.loY + a.n - 1, b.y1 + ReadMargin);
            if (x0 <= x1 && y0 <= y1) l.Add((x0, y0, x1, y1));
        }
        return l;
    }

    /// <summary>A crop's tiles: a 'plant' object that is not a planter (a crop on tilled ground, AIBaseAreaScan.Kind).</summary>
    public static HashSet<(int x, int y)> CropTiles(AreaInput a)
    {
        var s = new HashSet<(int x, int y)>();
        if (a == null) return s;
        foreach (var o in a.objects)
            if (o.kind == "plant" && !AIBaseAreaScan.IsPlanterName(o.id))
                foreach (var t in o.tiles) if (a.In(t.x, t.y) && a.At(t.x, t.y) == 'O') s.Add(t);
        return s;
    }

    /// <summary>
    /// The tiles to read in the boxes (each once, in row order): '.', '#', 'B' (a made wall user_walls may dig: its immune layer —
    /// review-b8b 좋음 5, a tile not read is not dug), and the crop tiles.
    /// </summary>
    public static List<(int x, int y)> TilesToRead(AreaInput a, List<(int x0, int y0, int x1, int y1)> boxes, HashSet<(int x, int y)> crops)
    {
        var l = new List<(int x, int y)>();
        if (a == null || boxes == null) return l;
        var seen = new HashSet<(int x, int y)>();
        foreach (var b in boxes)
            for (int y = b.y0; y <= b.y1; y++)
                for (int x = b.x0; x <= b.x1; x++)
                {
                    char c = a.At(x, y);
                    if (!(c == '.' || c == '#' || c == 'B' || c == 'O' && crops != null && crops.Contains((x, y)))) continue;
                    if (seen.Add((x, y))) l.Add((x, y));
                }
        return l;
    }

    /// <summary>
    /// One read cell → its overlay (null: nothing to add). '.': tilled (dug layer), not hoeable (not tilled and the top is not
    /// ground, or its tileset is not in the hoe's list), the ground's tileset (a crop is an object, 'O', not '.'). 'O' of a crop:
    /// crop and tilled, the ground's tileset. '#' and the rest: nothing (an immune layer goes to BaseDigFacts.Immune).
    /// </summary>
    public static PlanTile TileOf(char code, PlanCellRead c, bool crop)
    {
        if (!c.Loaded) return null;
        string ground = c.TopGround || c.TopDug ? c.TopTileset ?? "" : "";
        switch (code)
        {
            case '.':
            {
                var t = new PlanTile { Tilled = c.Dug, Ground = ground };
                t.NoHoe = !c.Dug && (!c.TopGround || c.Hoeable == false);
                return t.Tilled || t.NoHoe || t.Ground != "" ? t : null;
            }
            case 'O':
                return crop ? new PlanTile { Crop = true, Tilled = true, Ground = ground } : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Every tile of TilesToRead read (read: the game's cell read) → input.Tiles; the immune tiles back. readOk (review-b8b 좋음 5):
    /// the tiles whose layers were read (loaded) — BaseDigFacts.ImmuneRead.
    /// </summary>
    public static HashSet<(int x, int y)> Overlay(BasePlanInput input, List<(int x, int y)> tiles, HashSet<(int x, int y)> crops, Func<int, int, PlanCellRead> read,
                                                  HashSet<(int x, int y)> readOk = null)
    {
        var immune = new HashSet<(int x, int y)>();
        var a = input?.Area;
        if (a == null || tiles == null || read == null) return immune;
        foreach (var p in tiles)
        {
            var c = read(p.x, p.y);
            if (!c.Loaded) continue;
            readOk?.Add(p);
            char code = a.At(p.x, p.y);
            if (c.Immune) immune.Add(p);
            var t = TileOf(code, c, crops != null && crops.Contains(p));
            if (t != null) input.Tiles[p] = t;
        }
        return immune;
    }

    /// <summary>The distinct tilesets of the area's walls ('#'), the game looks each up once (wall data, explosive, made by a recipe).</summary>
    public static SortedSet<string> WallTilesets(AreaInput a, List<(int x0, int y0, int x1, int y1)> boxes)
    {
        var s = new SortedSet<string>(StringComparer.Ordinal);
        if (a == null || boxes == null) return s;
        foreach (var b in boxes)
            for (int y = b.y0; y <= b.y1; y++)
                for (int x = b.x0; x <= b.x1; x++)
                    if (a.At(x, y) == '#') { string ts = a.Tileset(x, y); if (ts != "") s.Add(ts); }
        return s;
    }

    /// <summary>One wall tileset's game rows (looked up on the game thread).</summary>
    public struct WallRow { public bool Known; public int Health, Reduction; public bool Explosive, Made; }

    /// <summary>
    /// The dig facts (BaseDigFacts) from the tables taken on the game thread: every Func a lookup of what was taken (no game call on
    /// the worker thread). ledger null → not ready: nothing dug (the file not read yet, or broken and kept as .bad: 재검수 G10).
    /// A tileset not in rows: no wall data (not breakable), not explosive, not made — Check skips it (5: 체력 자료 없음).
    /// </summary>
    public static BaseDigFacts DigFacts(AIPlacedWalls ledger, HashSet<(int x, int y)> remembered, Dictionary<string, WallRow> rows,
                                        int bestDamage, HashSet<(int x, int y)> immune, AreaInput before,
                                        HashSet<(int x, int y)> immuneRead = null)
    {
        var copy = ledger == null ? null : new AIPlacedWalls();
        copy?.Merge(ledger);   // a copy: the game thread notes walls while the worker thread reads
        var r = rows == null ? new Dictionary<string, WallRow>(StringComparer.Ordinal) : new Dictionary<string, WallRow>(rows, StringComparer.Ordinal);
        return new BaseDigFacts
        {
            Ledger = copy,
            Remembered = remembered != null && remembered.Count > 0 ? new HashSet<(int x, int y)>(remembered) : null,
            MadeTileset = ts => ts != null && r.TryGetValue(ts, out var w) && w.Made,
            WallData = ts => ts != null && r.TryGetValue(ts, out var w) && w.Known ? (w.Health, w.Reduction) : ((int, int)?)null,
            Explosive = ts => ts != null && r.TryGetValue(ts, out var w) && w.Explosive,
            BestDamage = bestDamage,
            Immune = immune != null && immune.Count > 0 ? new HashSet<(int x, int y)>(immune) : null,
            ImmuneRead = immuneRead == null ? null : new HashSet<(int x, int y)>(immuneRead),   // review-b8b 좋음 5: a tile not read is not dug
            PrevCode = before == null ? null : (Func<int, int, char>)((x, y) => before.At(x, y)),
        };
    }

    /// <summary>
    /// A wall item made by a recipe and no natural wall's (AIBaseWalls.WhyPlaced's rule: the snow block and the two natural explosive
    /// walls are craftable yet natural) — the game asks with the item a tileset's wall drops.
    /// </summary>
    public static bool MadeWall(string itemName, bool craftable) => craftable && !string.IsNullOrEmpty(itemName) && !AIBaseWalls.NaturalMadeWalls.Contains(itemName);

    /// <summary>The team board's stations an AI member placed: each station's tile → the member (the first one a tile is given).</summary>
    public static void PlacedBy(BasePlanInput input, IEnumerable<(int x, int y, string by)> stations)
    {
        if (input == null || stations == null) return;
        foreach (var s in stations)
            if (!string.IsNullOrEmpty(s.by) && !input.PlacedBy.ContainsKey((s.x, s.y))) input.PlacedBy[(s.x, s.y)] = s.by;
    }
}
