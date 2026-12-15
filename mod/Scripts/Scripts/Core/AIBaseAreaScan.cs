// AIBaseAreaScan — 기지범위LLM S2 (설계 2026-11-14-기지범위LLM design.md 3.1 · 6장 · 7장, 8장 S2 줄): the rules of the game read
// that makes an area-input v1 (AIBaseAreaRead.cs reads the cells and the objects and hands them here). Unity-free: core-tests
// BASEAREAREAD. Nothing but the test command '/ai basearea dump' reaches it (no behaviour changes).
//   AreaCell        what the game read of one tile, as plain facts (loaded, bare, wall + its tileset, fence, water, lava, pit,
//                   laid floor, immune, spawn pad)
//   Code(cell)      the tile's area-input code ('?' not loaded, '#' 'B' 'S' walls by tileset, 'f', '^', '~', 'N', '=', '.')
//   WallCode(name)  a wall tileset's code: 'B' made (BaseBuilding* · Glass*), 'S' structure-only, '#' every other (a placed
//                   dirt / stone block is the same as the natural wall: the reason the LLM judges)
//   Kind(…)         an object's area-input kind (impl-s1.md 9장 '물체 종류'): AIEdge.KindOf's kind as it is, and its 'object'
//                   sorted further into bed · plant · placeable · object
//   AreaReadJob     the read split over frames (rows top first, a time budget and a row cap a frame, each frame's ms kept),
//                   the unloaded / bare counts, the objects laid over the codes at the end, the area-input
//   Dump(…)         the dump file: area-input v1 (AreaInput.Write) with one more field "dump" (the load verdict of 설계 7장,
//                   the zones, the frame costs, the scene diagnosis of 설계 6장 4, the kinds read); AreaInput.TryRead skips it
//   Summary(…)      the chat line (tiles, zones, unloaded share, the verdict, the file)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public struct AreaCell
{
    public bool loaded;          // its sub map is in the registry (SubMapRegistry); false: '?'
    public bool bare;            // loaded, but no layer set on the tile: the game reads its default tile (an Obsidian wall)
    public bool wall;            // a wall layer (the last one's tileset: wallTileset)
    public string wallTileset;   // Tileset name of that wall ("Dirt", "BaseBuildingWood", …)
    public bool greatWall;       // TileType.greatWall (the ancient barrier: a structure wall)
    public bool fence;           // a fence or thin wall layer
    public bool water, lava, pit;   // the top tile: water (not lava), lava (water of tileset Lava), pit
    public bool floor;           // a laid floor layer: floor, rug, bridge, litFloor, looseFlooring, rail, circuitPlate (검수 낮음 5)
    public bool rail;            // S4 C4 (설계 5장, 검수 L3): a rail layer (still floor, '='); its tiles go into area-input rails
    public bool solid;           // a blocking natural layer that is no wall layer: ancientCrystal, bigRoot (검수 낮음 1) — '#'
    public bool immune;          // an immune layer (the core's protected zone)
    public bool spawnPad;        // the spawn pad's tiles (AIPlaceGrid.SpawnPad)
}

public sealed class AreaSceneDiag
{
    // 설계 6장 4: CustomSceneCD entities in the server world (all, those with LocalTransform, those of them near the window)
    public int scenes, scenesWithTransform, scenesNear;
    // CustomSceneObjectCD entities in the server world (any, with or without ObjectDataCD), and objects in the window that have it
    public int sceneObjects, sceneObjectsInWindow;
    public int beds, bedsWithClaim, bedsClaimed;   // BedCD objects in the window; with ClaimedByPlayerGuidCD; claimed (S0 5)
    public string Line(int r) =>
        $"scenes: CustomSceneCD {scenes} (LocalTransform {scenesWithTransform}, within r+{AIBaseAreaMap.SceneNear} {scenesNear}); CustomSceneObjectCD {sceneObjects} in the world, {sceneObjectsInWindow} objects in the window r={r}; beds {beds} (ClaimedByPlayerGuidCD {bedsWithClaim}, claimed {bedsClaimed})";
}

public static class AIBaseAreaScan
{
    public static (int x, int y)? CoreAnchor(List<AreaObject> objects)
    {
        var core = objects.Find(o => o.kind == "core" && o.tiles.Count > 0);
        if (core == null) return null;
        var b = AIBasePlanMap.Box(core.tiles);
        return (b.x0 + (b.x1 - b.x0) / 2, b.y0 + (b.y1 - b.y0) / 2);
    }
    public const double BudgetMs = 4.0;      // a frame reads rows until this much time went (at least one row)
    public const int MaxRowsPerFrame = 48;   // … and not more rows than this
    // structure-only wall tilesets (설계 3.1 'S'): generated structures, never a player's block
    public static readonly HashSet<string> StructureSets = new HashSet<string>(StringComparer.Ordinal)
    {
        "DesertTemple", "DesertTemple2", "City", "LarvaHive", "Alien",
        "Excavation", "ExcavationDungeon", "ExcavationRock", "ExcavationBorder", "ExcavationVoid",
    };

    // a wall tileset's code: 'B' made walls (BaseBuilding*, also "BasebuildingGleamWood", and Glass*), 'S' structure-only, '#' the rest
    public static char WallCode(string tileset)
    {
        string s = tileset ?? "";
        if (s.StartsWith("BaseBuilding", StringComparison.OrdinalIgnoreCase) || s.StartsWith("Glass", StringComparison.Ordinal)) return 'B';
        if (StructureSets.Contains(s)) return 'S';
        return '#';
    }

    // one tile's code; a wall is stronger than everything on its tile, the unloaded than all
    public static char Code(in AreaCell c)
    {
        if (!c.loaded) return '?';
        if (c.greatWall) return 'S';
        if (c.wall) return WallCode(c.wallTileset);
        if (c.solid) return '#';
        if (c.fence) return 'f';
        if (c.lava || c.pit) return '^';
        if (c.water) return '~';
        if (c.spawnPad || c.immune) return 'N';
        if (c.floor) return '=';
        return '.';
    }

    // impl-s1.md 9장 '물체 종류' (HEAD 결정): mapKind is AIEdge.KindOf's (core, door, owndoor, chest, pot, statue, light, station,
    // object); its 'object' is sorted further:
    //   bed        a BedCD object
    //   plant      a planter (PlanterBox …) or a growing plant (PlantCD / GrowingCD) on tilled ground (dug up / watered)
    //   object     a growing plant on untilled ground (a wild one: S1's 표 '식물' is 기타), and anything not a PlaceablePrefab
    //              (a boss statue, a rock with a collider)
    //   placeable  every other PlaceablePrefab (decorations, signs, furniture …)
    // 검수 반영 높음 1 (HEAD 결정): a person's kind (chest, station, light, pot, bed, plant by a planter, placeable — KindOf's name
    // rules too: RuinsTable 'station', StoneLantern 'light') only for an object someone can make (craftable: the recipe catalogue,
    // AIObjects.Craftable); one nobody can make is 'object' (기타 물체: WoodenDestructible, *OreBoulder, Stalagmite, RuinsPiece*,
    // RuinsTable). A crop on tilled ground stays 'plant' (the tilling is the person's act; a crop is grown, not crafted). The
    // scene mark (CustomSceneObjectCD) is the other condition: S1 never counts a scene object as a person's (AreaZone.Placed).
    public static string Kind(string mapKind, bool placeable, bool bed, bool growing, bool onTilled, bool planter, bool craftable)
    {
        if (string.IsNullOrEmpty(mapKind)) mapKind = "object";
        if (mapKind != "object") return NeedsCraft(mapKind) && !craftable ? "object" : mapKind;
        if (growing && onTilled) return "plant";
        if (growing || !craftable) return "object";
        if (bed) return "bed";
        if (planter) return "plant";
        return placeable ? "placeable" : "object";
    }
    // KindOf's kinds that are a person's trace (S1 HumanKinds) and so need a maker
    public static bool NeedsCraft(string kind) => kind == "chest" || kind == "station" || kind == "light" || kind == "pot" || kind == "bed" || kind == "plant" || kind == "placeable";

    // TileType values (PugTilemap.TileType; AIBaseAreaRead checks them against the game's enum before a read) and what a layer
    // of each type adds to a tile's facts (Layer)
    public const int TilePit = 33, TileWall = 35, TileThinWall = 40, TileCircuitPlate = 62, TileFloor = 64, TileBridge = 65, TileFence = 66, TileRug = 67,
                     TileRail = 73, TileGreatWall = 74, TileLitFloor = 75, TileLooseFlooring = 77, TileImmune = 78, TileBigRoot = 131, TileAncientCrystal = 133;
    public static void Layer(ref AreaCell c, int tileType)
    {
        switch (tileType)
        {
            case TileFence: case TileThinWall: c.fence = true; break;
            case TileGreatWall: c.greatWall = true; break;
            case TileFloor: case TileRug: case TileBridge: case TileLitFloor: case TileLooseFlooring: case TileCircuitPlate: c.floor = true; break;
            case TileRail: c.floor = true; c.rail = true; break;
            case TileAncientCrystal: case TileBigRoot: c.solid = true; break;
        }
    }
    public static bool IsPlanterName(string id) => (id ?? "").Contains("Planter");

    // the code an object lays on its tiles (applied in this order: spawn pad, then objects, then doors): doors 'D' on any loaded
    // tile, other objects 'O' on an open tile only (a wall keeps its code), the spawn pad / the respawn point 'N' on ground
    public static void Lay(char[] codes, int n, int loX, int loY, AreaObject o, char what)
    {
        foreach (var t in o.tiles)
        {
            int col = t.x - loX, row = n - 1 - (t.y - loY);
            if (col < 0 || row < 0 || col >= n || row >= n) continue;
            int i = row * n + col;
            char c = codes[i];
            if (c == '?') continue;
            if (what == 'D') codes[i] = 'D';
            else if (what == 'O') { if (AIBaseAreaMap.IsOpen(c)) codes[i] = 'O'; }
            else if (what == 'N') { if (c == '.' || c == '=') codes[i] = 'N'; }
        }
    }
    public static char LayCode(string kind) => kind == "door" || kind == "owndoor" ? 'D' : kind == "spawnpad" || kind == "respawn" ? 'N' : 'O';

    // ------------------------------------------------------------------ the dump file and the chat line

    public sealed class DumpInfo
    {
        public string member = "", file = "";
        public bool canJudge; public string canJudgeWhy = "";
        public bool needsWider; public string needsWiderWhy = "";
        public bool autoWider; public int wideRadius;   // the read asked for r=wideRadius next (only from the default r)
        public int zones, named, unnamed;
        public AreaReadJob job;
        public double objectsMs, scenesMs, buildMs;
        public double finishMs;        // S4 C4: job.Finish on the game thread (basearea.finish); buildMs is the worker thread's now
        public AreaSceneDiag diag = new AreaSceneDiag();
        public int craftableCatalog;   // ids in the recipe catalogue (0: it failed — every person's kind became 'object')
    }

    static string B(bool b) => b ? "true" : "false";
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string D(double v) => AIFmt.F(v, 2);

    // area-input v1 (AreaInput.Write, byte for byte up to its last '}') with the field "dump" before it
    public static string Dump(AreaInput a, DumpInfo d)
    {
        string body = AreaInput.Write(a).TrimEnd();
        if (!body.EndsWith("}", StringComparison.Ordinal)) throw new InvalidOperationException("area-input text does not end with }");
        var sb = new StringBuilder(body, 0, body.Length - 1, body.Length + 2048);
        var j = d.job;
        int all = a.n * a.n;
        sb.Append(",\n\"dump\":{\"member\":").Append(ExpJson.S(d.member)).Append(",\"file\":").Append(ExpJson.S(d.file))
          .Append(",\"r\":").Append(I(a.Radius)).Append(",\"cells\":").Append(I(all))
          .Append(",\"can_judge\":").Append(B(d.canJudge)).Append(",\"can_judge_why\":").Append(ExpJson.S(d.canJudgeWhy))
          .Append(",\"unloaded\":").Append(I(a.unloaded)).Append(",\"unloaded_share\":").Append(AIFmt.F(all == 0 ? 0.0 : (double)a.unloaded / all, 4))
          .Append(",\"unloaded_max\":").Append(AIFmt.F((double)AIBaseAreaMap.UnloadedMax, 2))
          .Append(",\"base_tile\":").Append(ExpJson.S(a.At(a.baseX, a.baseY).ToString()))
          .Append(",\"bare\":").Append(I(j?.Bare ?? 0))
          .Append(",\"needs_wider\":").Append(B(d.needsWider)).Append(",\"needs_wider_why\":").Append(ExpJson.S(d.needsWiderWhy))
          .Append(",\"wider_next\":").Append(d.autoWider ? I(d.wideRadius) : "null")
          .Append(",\"zones\":").Append(I(d.zones)).Append(",\"zones_named\":").Append(I(d.named)).Append(",\"zones_unnamed\":").Append(I(d.unnamed))
          .Append(",\"map_hash\":").Append(ExpJson.S(AIBaseAreaMap.MapHash(a))).Append(",\"prompt_rev\":").Append(I(AIBaseAreaMap.PromptRev));
        sb.Append(",\n\"cost\":{\"frames\":").Append(I(j?.Frames ?? 0)).Append(",\"tile_ms\":").Append(D(j?.TileMs ?? 0)).Append(",\"max_frame_ms\":").Append(D(j?.MaxFrameMs ?? 0))
          .Append(",\"budget_ms\":").Append(D(BudgetMs)).Append(",\"max_rows\":").Append(I(MaxRowsPerFrame))
          .Append(",\"objects_ms\":").Append(D(d.objectsMs)).Append(",\"scenes_ms\":").Append(D(d.scenesMs)).Append(",\"build_ms\":").Append(D(d.buildMs))
          .Append(",\"finish_ms\":").Append(D(d.finishMs))
          .Append(",\"per_frame\":[");
        if (j != null) for (int i = 0; i < j.FrameLog.Count; i++) sb.Append(i > 0 ? "," : "").Append('[').Append(I(j.FrameLog[i].rows)).Append(',').Append(D(j.FrameLog[i].ms)).Append(']');
        sb.Append("]}");
        var g = d.diag;
        sb.Append(",\n\"scene_diag\":{\"custom_scene\":").Append(I(g.scenes)).Append(",\"custom_scene_transform\":").Append(I(g.scenesWithTransform))
          .Append(",\"custom_scene_near\":").Append(I(g.scenesNear)).Append(",\"scene_objects_world\":").Append(I(g.sceneObjects))
          .Append(",\"scene_objects_window\":").Append(I(g.sceneObjectsInWindow)).Append(",\"beds\":").Append(I(g.beds))
          .Append(",\"beds_claim_cd\":").Append(I(g.bedsWithClaim)).Append(",\"beds_claimed\":").Append(I(g.bedsClaimed)).Append(",\"craftable_catalog\":").Append(I(d.craftableCatalog)).Append('}');
        sb.Append(",\n\"kinds\":").Append(KindsJson(a.objects)).Append("}}\n");
        return sb.ToString();
    }

    // kind → {id: count} ("id*" for the scene ones), every kind and id sorted (what the read sorted where: S0 · S3.5 look here)
    public static string KindsJson(List<AreaObject> objects)
    {
        var by = new SortedDictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);
        foreach (var o in objects)
        {
            if (!by.TryGetValue(o.kind, out var ids)) by[o.kind] = ids = new SortedDictionary<string, int>(StringComparer.Ordinal);
            string k = o.id + (o.scene ? "*" : "");
            ids[k] = ids.TryGetValue(k, out int c) ? c + 1 : 1;
        }
        var sb = new StringBuilder("{");
        bool first = true;
        foreach (var kv in by)
        {
            sb.Append(first ? "" : ",").Append(ExpJson.S(kv.Key)).Append(":{");
            bool f2 = true;
            foreach (var iv in kv.Value) { sb.Append(f2 ? "" : ",").Append(ExpJson.S(iv.Key)).Append(':').Append(I(iv.Value)); f2 = false; }
            sb.Append('}'); first = false;
        }
        return sb.Append('}').ToString();
    }

    // the chat line: tiles, zones, unloaded share, the verdict (설계 7장), the file
    public static string Summary(AreaInput a, DumpInfo d)
    {
        int all = a.n * a.n;
        string share = AIFmt.F(all == 0 ? 0.0 : 100.0 * a.unloaded / all, 1);
        string verdict = d.canJudge ? "판단할 수 있음" : $"판단 안 함({d.canJudgeWhy})";
        string wider = d.needsWider ? (d.autoWider ? $" · 창 끝 단서 → r={d.wideRadius}로 한 번 더" : $" · 창 끝 단서({d.needsWiderWhy})") : "";
        return $"기지 범위 덤프 r={I(a.Radius)} 기지 ({I(a.baseX)},{I(a.baseY)}): 칸 {I(all)} · 구역 {I(d.zones)}개(이름 {I(d.named)}) · 로드 안 됨 {share}%({I(a.unloaded)}칸) · {verdict}{wider} · {d.file}";
    }

    /// <summary>
    /// 기지범위 v2 (design-v2.md 2-2 1, 검수 v2 B2): a tile outside every circle of ring (the Start circles: their chunks' entities — the
    /// objects — are there for sure; past them a tile may keep its terrain with its objects gone) is written '?' (not seen), its tileset
    /// dropped, and an object with no tile left inside a circle is taken out of the list — so a far room never reads as 'no objects'.
    /// The rails on masked tiles go too. Returns the tiles masked (a.unloaded counts them as well). No circles: nothing masked (0).
    /// </summary>
    public static int MaskUnloaded(AreaInput a, IList<LoadCircle> circles, LoadRing ring = LoadRing.Start)
    {
        if (a == null || circles == null || circles.Count == 0) return 0;
        int n = a.n, masked = 0;
        for (int r = 0; r < n; r++)
        {
            int y = a.loY + n - 1 - r;
            char[] row = null;
            for (int c = 0; c < n; c++)
            {
                if (a.rows[r][c] == '?') continue;
                int x = a.loX + c;
                if (AILoadArea.TileIn(circles, x, y, ring)) continue;
                if (row == null) row = a.rows[r].ToCharArray();
                row[c] = '?'; masked++;
                a.tilesets.Remove(AreaInput.TileKey(x, y));
                a.rails.Remove((x, y));
            }
            if (row != null) a.rows[r] = new string(row);
        }
        if (masked == 0) return 0;
        a.objects.RemoveAll(o => { foreach (var t in o.tiles) if (a.In(t.x, t.y) && a.At(t.x, t.y) != '?') return false; return o.tiles.Count > 0; });
        a.unloaded += masked;
        return masked;
    }
}

// The read of one window split over frames: rows top first (the highest y), each Step reads rows until the time budget is used
// or the row cap reached (at least one row); every frame's rows and ms are kept (Player.log, the dump's cost). Cells go into a
// char buffer (no string copy per tile, impl-s1 검수 메모), the objects are laid over it at the end (Finish).
public sealed class AreaReadJob
{
    public readonly string World;
    public readonly int BaseX, BaseY, R, N, LoX, LoY;
    readonly char[] _codes;
    readonly Dictionary<string, string> _sets = new Dictionary<string, string>(StringComparer.Ordinal);
    readonly HashSet<(int x, int y)> _rails = new HashSet<(int x, int y)>();   // S4 C4: the loaded rail tiles read as '='
    public int Rails => _rails.Count;
    public readonly List<AreaObject> Objects = new List<AreaObject>();
    public readonly List<AreaScene> Scenes = new List<AreaScene>();
    public int NextRow;               // 0 = the top row (y = LoY + N - 1)
    public int Unloaded, Bare, Walls;
    public int Frames; public double TileMs, MaxFrameMs;
    public readonly List<(int rows, double ms)> FrameLog = new List<(int, double)>();

    public AreaReadJob(string world, int baseX, int baseY, int r)
    {
        if (r < 1) throw new ArgumentOutOfRangeException(nameof(r));
        World = world ?? ""; BaseX = baseX; BaseY = baseY; R = r; N = 2 * r + 1; LoX = baseX - r; LoY = baseY - r;
        _codes = new char[N * N];
        for (int i = 0; i < _codes.Length; i++) _codes[i] = '?';
    }

    public bool TilesDone => NextRow >= N;
    public int RowY(int row) => LoY + N - 1 - row;
    public int RowsLeft => N - NextRow;
    public char CodeAt(int x, int y)
    {
        int col = x - LoX, row = N - 1 - (y - LoY);
        return col < 0 || row < 0 || col >= N || row >= N ? '\0' : _codes[row * N + col];
    }

    // one tile read (outside the window: nothing)
    public void Put(int x, int y, in AreaCell c)
    {
        int col = x - LoX, row = N - 1 - (y - LoY);
        if (col < 0 || row < 0 || col >= N || row >= N) return;
        char code = AIBaseAreaScan.Code(c);
        _codes[row * N + col] = code;
        if (!c.loaded) { Unloaded++; return; }
        if (c.bare) Bare++;
        if (c.rail && code == '=') _rails.Add((x, y));
        if ((code == '#' || code == 'B' || code == 'S') && c.wall && !string.IsNullOrEmpty(c.wallTileset)) { _sets[AreaInput.TileKey(x, y)] = c.wallTileset; Walls++; }
    }

    // one frame: readRow(y) for the next rows while the budget lasts; returns the rows read (0 when done)
    public int Step(Func<double> nowMs, Action<int> readRow, double budgetMs = AIBaseAreaScan.BudgetMs, int maxRows = AIBaseAreaScan.MaxRowsPerFrame)
    {
        if (TilesDone) return 0;
        double t0 = nowMs();
        int rows = 0;
        do { readRow(RowY(NextRow)); NextRow++; rows++; }
        while (!TilesDone && rows < Math.Max(1, maxRows) && nowMs() - t0 < budgetMs);
        double ms = nowMs() - t0;
        Frames++; TileMs += ms; if (ms > MaxFrameMs) MaxFrameMs = ms;
        FrameLog.Add((rows, ms));
        return rows;
    }

    // 검수 낮음 3: the frame's work outside Step (the reader made, its registry sync) added to that frame's entry
    public void AddToLastFrame(double ms)
    {
        if (FrameLog.Count == 0 || ms <= 0) return;
        var f = FrameLog[FrameLog.Count - 1];
        FrameLog[FrameLog.Count - 1] = (f.rows, f.ms + ms);
        TileMs += ms; if (f.ms + ms > MaxFrameMs) MaxFrameMs = f.ms + ms;
    }

    // the area-input: the codes with the objects laid over them (spawn pad, objects, doors), the wall tilesets, the counts
    public AreaInput Finish(string baseId, bool hasCore, int coreX, int coreY, bool hasHost, int hostX, int hostY, long unix, string source = "game")
    {
        var codes = (char[])_codes.Clone();
        foreach (char what in new[] { 'N', 'O', 'D' })
            foreach (var o in Objects) if (AIBaseAreaScan.LayCode(o.kind) == what) AIBaseAreaScan.Lay(codes, N, LoX, LoY, o, what);
        var a = new AreaInput { world = World, baseId = string.IsNullOrEmpty(baseId) ? "base" : baseId, baseX = BaseX, baseY = BaseY, loX = LoX, loY = LoY, n = N,
                                hasCore = hasCore, coreX = coreX, coreY = coreY, hasHost = hasHost, hostX = hostX, hostY = hostY, unix = unix, source = source ?? "game" };
        for (int row = 0; row < N; row++) a.rows.Add(new string(codes, row * N, N));
        foreach (var kv in _sets)
        {
            // a wall tile an object or door now covers keeps no tileset (only the walls' tilesets are in the input)
            int comma = kv.Key.IndexOf(',');
            int x = int.Parse(kv.Key.Substring(0, comma), CultureInfo.InvariantCulture), y = int.Parse(kv.Key.Substring(comma + 1), CultureInfo.InvariantCulture);
            char c = a.At(x, y);
            if (c == '#' || c == 'B' || c == 'S') a.tilesets[kv.Key] = kv.Value;
        }
        a.objects.AddRange(Objects);
        a.scenes.AddRange(Scenes);
        // S4 C4: the rail tiles still '=' once the objects are laid (an object standing on a rail keeps 'O': no rail floor there)
        foreach (var t in _rails) if (a.At(t.x, t.y) == '=') a.rails.Add(t);
        a.unloaded = Unloaded;
        return a;
    }
}
