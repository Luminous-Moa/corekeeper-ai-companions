// AIBaseAreaMap — 호스트 기지 범위 LLM 판단 S1 (설계 2026-11-14-기지범위LLM design.md 3.1 · 3.2 · 7장): the map the judge reads.
// Unity-free: core-tests BaseAreaTests. Nothing in the mod calls this yet (S4 wires it; S1 only judges and saves, no behaviour).
//   AreaInput  "area-input v1" — the one input shape of both sources (the game read AIBaseAreaRead of S2, an offline save
//              reader later): the tile codes around the base, the wall tilesets, the objects, the scenes. TryRead / Write.
//   AreaMap    the zones: open tiles flood-filled (4 ways) between walls, fences, doors, lava and the unloaded; doors kept apart
//              (which zones they join); zones of TinyTiles or fewer folded into a neighbour; ids A…Z a…z 0…9 (MaxIds = 62;
//              검수 반영 중간 1: the base's zone, then the zones a person was in, then those a door joins to the base's, then
//              the largest; the rest '*' — a person's zone left '*' is a map warning); per zone the clues (size, box, window edge, base / core / host, floor, placed objects,
//              scene objects apart, the walls round it, neighbours by door and through one wall, scenes near it);
//              the coarse grid (Cell×Cell tiles a letter); the map text and the whole judge prompt; the map hash.
// This map is the exception to 'only the tiles the character saw' (사용자 결정): the whole window round the base is read.
// Tile codes (rows: top row = the highest y, left = the lowest x; one character a tile):
//   '#' natural-material wall (Dirt, Stone, Clay, … — a placed dirt / stone block is the same)   'B' a made wall (BaseBuilding*, Glass*)
//   'S' a structure-only tileset wall (DesertTemple, City, Excavation*, LarvaHive, Alien, …)   'f' a fence / thin wall
//   '.' ground   '=' laid floor (floor, rug, bridge, litFloor, looseFlooring)   '~' water   '^' lava / pit   'D' a door / gate
//   'O' an object's tile   'N' a spawn pad / immune tile   '?' not loaded
// Object kinds (검수 반영 중간 3, HEAD 결정 — the source sorts every object into one of them; S2 AIBaseAreaRead must):
//   a person's trace (HumanKinds: counted as placed objects, they make a zone a person's):
//     chest · station (workbench, furnace, anvil, table, cooking station …) · light (torch, lamp, lantern) · bed · plant (a
//     planter, a sown field, a flower pot) · pot (a cooking pot) · placeable (any other PlaceablePrefab a player places:
//     decorations, signs, furniture …)
//   doors: door · owndoor — placed too, but a door stands between zones (a 'D' tile): told as the zones' doors; it makes no
//     zone a person's (else the natural cave behind the base's door would be one)
//   kept apart (no person's trace): core · spawnpad · respawn (told by name) · statue (a shrine or an altar may be natural) ·
//     object (unknown: a root, a rock, a plant with a collider — anything not sorted above; told as 기타 물체)
//   scene = true (CustomSceneObjectCD): never a person's trace, whatever the kind (told as 장면물체)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class AreaObject
{
    public string id = "";          // the ObjectID name
    public string kind = "object";  // 'Object kinds' above: chest station light bed plant pot placeable | door owndoor | core spawnpad respawn statue object
    public readonly List<(int x, int y)> tiles = new List<(int, int)>();
    public bool scene;              // CustomSceneObjectCD: put there by a generated structure (ruins), not by a player
    public bool claimed;            // an owner mark (a bed claimed by a player)
}

public sealed class AreaScene { public string name = ""; public int x, y; }

public sealed class AreaInput
{
    public const int Version = 1;
    public const string Codes = "#BSf.=~^DON?";
    public string world = "", baseId = "base", source = "game";
    public int baseX, baseY;
    public bool hasCore = true; public int coreX, coreY;
    public bool hasHost; public int hostX, hostY;
    public int loX, loY, n;
    public readonly List<string> rows = new List<string>();
    public readonly Dictionary<string, string> tilesets = new Dictionary<string, string>(StringComparer.Ordinal);   // "x,y" → tileset (walls only)
    public readonly List<AreaObject> objects = new List<AreaObject>();
    public readonly List<AreaScene> scenes = new List<AreaScene>();
    // S4 C2 (설계 5장, 검수 L3): the rail tiles (laid on floor, written "=" in rows) — not in the map text nor the hash (rev 4 as it is);
    // the mod's own rules (asking, the stand-in, the watch) do not count them as a person's floor. Written only when there are some.
    public readonly HashSet<(int x, int y)> rails = new HashSet<(int x, int y)>();
    // 가상 벽 검수 중요 1 (HEAD 결정): the '#' tiles a member placed (AIPlacedWalls, the placed-wall ledger) — a gap's end that is a
    // person's (GapHumanEnd). Not in the map text; in the hash and the file only when there are some (an input with none as before).
    public readonly HashSet<(int x, int y)> placedWalls = new HashSet<(int x, int y)>();
    // the dug tiles of the base's record in the window (its pins: grow · dig) — still in the range; a zone counts them out of its size
    // rules (AreaZone.pinned, OwnArea). In the hash and the file only when there are some (an input with none as before).
    public readonly HashSet<(int x, int y)> pinned = new HashSet<(int x, int y)>();
    // the objects (their anchor tile, AIBasePlanMap.Box's x0 · y0) the placed-object ledger says an AI member placed —
    // the zone line tells 'AI가 놓은 시설 n개'. Not in the file nor the hash (the judge's words only; a saved map reads without it)
    public readonly HashSet<(int x, int y)> aiPlaced = new HashSet<(int x, int y)>();
    public int unloaded;
    public long unix;

    public int Radius => (n - 1) / 2;
    public bool In(int x, int y) => x >= loX && y >= loY && x < loX + n && y < loY + n;
    // the code of a world tile ('\0' outside the window)
    public char At(int x, int y) => In(x, y) ? rows[n - 1 - (y - loY)][x - loX] : '\0';
    public string Tileset(int x, int y) => tilesets.TryGetValue(TileKey(x, y), out var s) ? s : "";
    public static string TileKey(int x, int y) => x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture);

    // An empty window of side 2r+1 round (bx, by), every tile c (tests, and a reader that fills it tile by tile)
    public static AreaInput Blank(string world, int bx, int by, int r, char c = '#')
    {
        var a = new AreaInput { world = world ?? "", baseX = bx, baseY = by, loX = bx - r, loY = by - r, n = 2 * r + 1 };
        string row = new string(c, a.n);
        for (int i = 0; i < a.n; i++) a.rows.Add(row);
        return a;
    }
    // set one tile (a reader or a test; outside the window: nothing)
    public void Set(int x, int y, char c)
    {
        if (!In(x, y)) return;
        int r = n - 1 - (y - loY);
        var ch = rows[r].ToCharArray(); ch[x - loX] = c; rows[r] = new string(ch);
    }

    public static string Write(AreaInput a)
    {
        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(Version).Append(",\"world\":").Append(ExpJson.S(a.world));
        sb.Append(",\"base\":{\"id\":").Append(ExpJson.S(a.baseId)).Append(",\"x\":").Append(I(a.baseX)).Append(",\"y\":").Append(I(a.baseY)).Append('}');
        sb.Append(",\"core\":").Append(a.hasCore ? $"{{\"x\":{I(a.coreX)},\"y\":{I(a.coreY)}}}" : "null");
        sb.Append(",\"host\":").Append(a.hasHost ? $"{{\"x\":{I(a.hostX)},\"y\":{I(a.hostY)}}}" : "null");
        sb.Append(",\"lo\":{\"x\":").Append(I(a.loX)).Append(",\"y\":").Append(I(a.loY)).Append("},\"n\":").Append(I(a.n));
        sb.Append(",\n\"rows\":[\n");
        for (int i = 0; i < a.rows.Count; i++) sb.Append(ExpJson.S(a.rows[i])).Append(i + 1 < a.rows.Count ? ",\n" : "\n");
        sb.Append("],\n\"tilesets\":{");
        var keys = new List<string>(a.tilesets.Keys); keys.Sort(StringComparer.Ordinal);
        for (int i = 0; i < keys.Count; i++) sb.Append(i > 0 ? "," : "").Append(ExpJson.S(keys[i])).Append(':').Append(ExpJson.S(a.tilesets[keys[i]]));
        sb.Append("},\n\"objects\":[");
        for (int i = 0; i < a.objects.Count; i++)
        {
            var o = a.objects[i];
            sb.Append(i > 0 ? ",\n" : "\n").Append("{\"id\":").Append(ExpJson.S(o.id)).Append(",\"kind\":").Append(ExpJson.S(o.kind)).Append(",\"tiles\":[");
            for (int j = 0; j < o.tiles.Count; j++) sb.Append(j > 0 ? "," : "").Append('[').Append(I(o.tiles[j].x)).Append(',').Append(I(o.tiles[j].y)).Append(']');
            sb.Append("],\"scene\":").Append(o.scene ? "true" : "false").Append(",\"claimed\":").Append(o.claimed ? "true" : "false").Append('}');
        }
        sb.Append("],\n\"scenes\":[");
        for (int i = 0; i < a.scenes.Count; i++)
            sb.Append(i > 0 ? "," : "").Append("{\"name\":").Append(ExpJson.S(a.scenes[i].name)).Append(",\"x\":").Append(I(a.scenes[i].x)).Append(",\"y\":").Append(I(a.scenes[i].y)).Append('}');
        sb.Append(']');
        if (a.rails.Count > 0)   // S4 C2: only when there are some (an input with none is written as before, byte for byte)
        {
            var rl = new List<(int x, int y)>(a.rails); rl.Sort((p, q) => p.y != q.y ? p.y.CompareTo(q.y) : p.x.CompareTo(q.x));
            sb.Append(",\n\"rails\":[");
            for (int i = 0; i < rl.Count; i++) sb.Append(i > 0 ? "," : "").Append('[').Append(I(rl[i].x)).Append(',').Append(I(rl[i].y)).Append(']');
            sb.Append(']');
        }
        if (a.placedWalls.Count > 0)   // 가상 벽 검수 중요 1: only when there are some
        {
            var pl = new List<(int x, int y)>(a.placedWalls); pl.Sort((p, q) => p.y != q.y ? p.y.CompareTo(q.y) : p.x.CompareTo(q.x));
            sb.Append(",\n\"placed_walls\":[");
            for (int i = 0; i < pl.Count; i++) sb.Append(i > 0 ? "," : "").Append('[').Append(I(pl[i].x)).Append(',').Append(I(pl[i].y)).Append(']');
            sb.Append(']');
        }
        if (a.pinned.Count > 0)   // only when there are some
        {
            var pn = new List<(int x, int y)>(a.pinned); pn.Sort((p, q) => p.y != q.y ? p.y.CompareTo(q.y) : p.x.CompareTo(q.x));
            sb.Append(",\n\"pinned\":[");
            for (int i = 0; i < pn.Count; i++) sb.Append(i > 0 ? "," : "").Append('[').Append(I(pn[i].x)).Append(',').Append(I(pn[i].y)).Append(']');
            sb.Append(']');
        }
        sb.Append(",\n\"unloaded\":").Append(I(a.unloaded)).Append(",\"source\":").Append(ExpJson.S(a.source)).Append(",\"unix\":").Append(a.unix.ToString(CultureInfo.InvariantCulture)).Append("}\n");
        return sb.ToString();
    }

    // false (why says which part): not v1, or a part missing or out of shape (rows not n×n, a code outside Codes, the base
    // outside the window). Unknown object kinds read as "object"; unknown fields are left alone.
    public static bool TryRead(string text, out AreaInput a, out string why)
    {
        a = null; why = "";
        var d = string.IsNullOrWhiteSpace(text) ? null : ExpJson.Parse(text) as Dictionary<string, object>;
        if (d == null) { why = "JSON 아님"; return false; }
        if (!(d.TryGetValue("v", out var vv) && vv is double v && v == Version)) { why = "v가 1이 아님"; return false; }
        var r = new AreaInput { world = ExpJson.GetS(d, "world"), source = ExpJson.GetS(d, "source"), unix = ExpJson.GetL(d, "unix"), unloaded = ExpJson.GetI(d, "unloaded") };
        var b = ExpJson.GetO(d, "base");
        if (b == null || !Int(b, "x", out r.baseX) || !Int(b, "y", out r.baseY)) { why = "base 없음"; return false; }
        r.baseId = ExpJson.GetS(b, "id"); if (r.baseId == "") r.baseId = "base";
        var c = ExpJson.GetO(d, "core"); r.hasCore = c != null && Int(c, "x", out r.coreX) && Int(c, "y", out r.coreY);
        var h = ExpJson.GetO(d, "host"); r.hasHost = h != null && Int(h, "x", out r.hostX) && Int(h, "y", out r.hostY);
        var lo = ExpJson.GetO(d, "lo");
        if (lo == null || !Int(lo, "x", out r.loX) || !Int(lo, "y", out r.loY) || !Int(d, "n", out r.n) || r.n <= 0) { why = "lo·n 없음"; return false; }
        if (!(d.TryGetValue("rows", out var rv) && rv is List<object> rl) || rl.Count != r.n) { why = "rows가 n줄이 아님"; return false; }
        foreach (var x in rl)
        {
            if (!(x is string s) || s.Length != r.n) { why = "rows 한 줄이 n자가 아님"; return false; }
            foreach (char ch in s) if (Codes.IndexOf(ch) < 0) { why = $"모르는 칸 부호 '{ch}'"; return false; }
            r.rows.Add(s);
        }
        if (!r.In(r.baseX, r.baseY)) { why = "기지 지점이 창 밖"; return false; }
        if (ExpJson.GetO(d, "tilesets") is Dictionary<string, object> ts) foreach (var kv in ts) if (kv.Value is string tn) r.tilesets[kv.Key] = tn;
        if (d.TryGetValue("objects", out var ov) && ov is List<object> ol)
            foreach (var x in ol)
            {
                if (!(x is Dictionary<string, object> od)) { why = "objects 한 칸이 객체가 아님"; return false; }
                var o = new AreaObject { id = ExpJson.GetS(od, "id"), kind = ExpJson.GetS(od, "kind"), scene = Bool(od, "scene"), claimed = Bool(od, "claimed") };
                if (o.kind == "") o.kind = "object";
                if (od.TryGetValue("tiles", out var tv) && tv is List<object> tl)
                    foreach (var t in tl) if (t is List<object> p && p.Count == 2 && p[0] is double px && p[1] is double py) o.tiles.Add(((int)px, (int)py));
                r.objects.Add(o);
            }
        if (d.TryGetValue("scenes", out var sv) && sv is List<object> sl)
            foreach (var x in sl)
                if (x is Dictionary<string, object> sd && Int(sd, "x", out int sx) && Int(sd, "y", out int sy)) r.scenes.Add(new AreaScene { name = ExpJson.GetS(sd, "name"), x = sx, y = sy });
        // S4 C2: rails [[x,y],…] (optional; a pair out of shape is passed over — the rows already say '=' there)
        if (d.TryGetValue("rails", out var lv) && lv is List<object> ll)
            foreach (var t in ll) if (t is List<object> p && p.Count == 2 && p[0] is double px && p[1] is double py && px == Math.Floor(px) && py == Math.Floor(py)) r.rails.Add(((int)px, (int)py));
        // 가상 벽 검수 중요 1: placed_walls [[x,y],…] (optional, as rails)
        if (d.TryGetValue("placed_walls", out var pv) && pv is List<object> pl)
            foreach (var t in pl) if (t is List<object> p && p.Count == 2 && p[0] is double px && p[1] is double py && px == Math.Floor(px) && py == Math.Floor(py)) r.placedWalls.Add(((int)px, (int)py));
        // pinned [[x,y],…] (optional, as rails)
        if (d.TryGetValue("pinned", out var nv) && nv is List<object> nl)
            foreach (var t in nl) if (t is List<object> p && p.Count == 2 && p[0] is double px && p[1] is double py && px == Math.Floor(px) && py == Math.Floor(py)) r.pinned.Add(((int)px, (int)py));
        a = r; return true;
    }

    static bool Int(Dictionary<string, object> d, string k, out int v)
    {
        v = 0;
        if (!(d.TryGetValue(k, out var o) && o is double x && x == Math.Floor(x))) return false;
        v = (int)x; return true;
    }
    static bool Bool(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var o) && o is bool b && b;
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}

public sealed class AreaZone
{
    public int index;                 // in AreaMap.Zones
    public string id = "";            // "A"…"9", "*" (unnamed: past MaxIds)
    public readonly List<(int x, int y)> tiles = new List<(int, int)>();
    public int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
    public bool edge;                 // touches the window's edge (goes on past it)
    public bool unloadedEdge;         // 기지범위 v2 (design-v2.md 2-2 5): a tile of it is next to a '?' (not seen yet: it may go on)
    public bool hasBase, hasCore, hasHost;   // hasBase: the scan's start tile (the base point) is in it — the scan's start, not 'the base' (v2)
    public int baseDist;              // tiles from the base point to the nearest tile (rounded)
    public int floor;                 // '=' tiles
    public int railFloor;             // S4 C2: of them, rail tiles (AreaInput.rails)
    public int folded;                // small zones folded in
    public readonly Dictionary<string, int> placed = new Dictionary<string, int>(StringComparer.Ordinal);   // kind → count (not scene)
    public readonly Dictionary<string, int> sceneObj = new Dictionary<string, int>(StringComparer.Ordinal); // kind → count (scene)
    public readonly Dictionary<string, int> other = new Dictionary<string, int>(StringComparer.Ordinal);    // kind → count (not scene, not a person's kind)
    public int claimed;
    public int wallHash, wallB, wallS, wallF, doors;
    public readonly List<string> hashSets = new List<string>();     // the '#' tilesets round it, most first
    public readonly SortedSet<int> byDoor = new SortedSet<int>(), byWall = new SortedSet<int>();   // neighbour zone indexes
    public int gapTiles;              // 가상 벽 (기지범위 v2, design-gapwall.md): the gap tiles next to this zone
    public int aiPlaced;              // the objects in it an AI member placed (AreaInput.aiPlaced)
    public readonly SortedSet<int> byGap = new SortedSet<int>();   // the zones across a gap
    public readonly List<(string name, int dist)> scenesNear = new List<(string, int)>();
    public bool ring;                 // map version 3: next to the enclosure wall (the open land outside E, AIBaseAreaEnclose)
    public int neckTiles;             // map version 3: the neck tiles next to this zone
    public readonly SortedSet<int> byNeck = new SortedSet<int>();  // the zones across a neck
    public int pinned;                // its tiles the record's dug tiles hold (AreaInput.pinned)
    public int Area => tiles.Count;
    // the size the wide rule and the host pins' majority count: the tiles but the dug ones (those are in the range already)
    public int OwnArea => Area - pinned;
    public int Placed { get { int s = 0; foreach (var kv in placed) s += kv.Value; return s; } }
    public int SceneObjects { get { int s = 0; foreach (var kv in sceneObj) s += kv.Value; return s; } }
    public int Other { get { int s = 0; foreach (var kv in other) s += kv.Value; return s; } }   // 기타 물체
    // a person was here: a placed object of a person's kind (not scene; HumanKinds) or laid floor (설계 7장 임시 범위 조건, 검수 반영 중간 3)
    public bool Human => Placed > 0 || floor > 0;
    // S4 C2 (설계 5장, 검수 L3): the same with rail tiles not counted as laid floor — the mod's own rules (ask, stand-in, watch) use it;
    // the judge's text (Human for ids and warnings, the floor count) stays as it was (rev 4)
    public bool HumanNoRail => Placed > 0 || floor - railFloor > 0;
    public int FloorNoRail => floor - railFloor;
    // '넓음' (설계 3.4; 검수 반영 중간 2, HEAD 결정): a big zone at the window's edge, or bigger than WideTiles wherever it ends
    // (a closed big cave at r=96, a base with no walls)
    // 검수 2 반영 (HEAD 결정): the size bar only for a zone with no strong trace (a lit cave is no built room)
    // (the dug tiles not counted: OwnArea)
    public bool Wide => EdgeWideOwn || OwnArea > AIBaseAreaMap.WideTiles && !Strong;
    // a strong person's trace: a placed object of a person's kind other than a light (torches are put up while exploring)
    public bool Strong { get { foreach (var kv in placed) if (kv.Value > 0 && AIBaseAreaMap.StrongKinds.Contains(kv.Key)) return true; return false; } }
    public bool EdgeWide => edge && Area > AIBaseAreaMap.EdgeWideTiles;   // the kind a wider window may close (every tile: AskWider)
    public bool EdgeWideOwn => edge && OwnArea > AIBaseAreaMap.EdgeWideTiles;   // Wide's edge part
}

public sealed class AreaDoor
{
    public readonly List<(int x, int y)> tiles = new List<(int, int)>();
    public readonly SortedSet<int> zones = new SortedSet<int>();
}

// 가상 벽 (기지범위 v2, 사용자 결정 2026-11-26 "코드가 해줘야", design-gapwall.md): a 1~2 tile gap the script closed — no zone's tile;
// a range takes it when it touches a chosen zone (AIBaseAreaRules.Make)
public sealed class AreaGap
{
    public readonly List<(int x, int y)> tiles = new List<(int, int)>();
    public readonly SortedSet<int> zones = new SortedSet<int>();
}

public sealed class AreaMap
{
    public AreaInput Input;
    public readonly List<AreaZone> Zones = new List<AreaZone>();     // every zone kept (labelled first, by id order; then '*')
    public readonly List<AreaDoor> Doors = new List<AreaDoor>();
    public int[] zoneOf;      // tile index → zone index (-1: none: wall, door, lava, unloaded, or a small zone with no neighbour)
    public int[] doorOf;      // tile index → door index (-1)
    public int BaseZone = -1; // the zone of the base point (-1: the base is in a wall, a door, the unloaded)
    public int Unnamed;       // zones past MaxIds ('*')
    public readonly List<string> Warnings = new List<string>();   // 검수 반영 중간 1: a person's zone left '*' (Check copies them)
    public int TinyLeft;      // small zones with no neighbour to fold into (in no zone)
    public readonly Dictionary<string, AreaZone> ById = new Dictionary<string, AreaZone>(StringComparer.Ordinal);
    public bool GapsOn;       // 가상 벽: built with gaps (the base area judgement's maps; the base design's maps without)
    public readonly List<AreaGap> Gaps = new List<AreaGap>();
    public HashSet<int> gapTile;   // tile indexes of the gaps (null: GapsOn false)
    public int Ver = 1;       // the map version it was built as (AIBaseAreaMap.MapVer: 1 plain, 2 gaps, 3 gaps and the enclosure)
    public AreaEnclose Encl;  // map version 3: the enclosure (null below)
    public readonly List<AreaGap> Necks = new List<AreaGap>();   // map version 3: the necks cut inside E, the zones each touches
    public bool IsNeck(int x, int y) => Encl != null && Input.In(x, y) && Encl.Necks.Contains(Idx(x, y));
    public bool IsRing(int x, int y) => Encl != null && Input.In(x, y) && Encl.Ring.Contains(Idx(x, y));
    public int Idx(int x, int y) => (y - Input.loY) * Input.n + (x - Input.loX);
    public AreaZone ZoneAt(int x, int y) { if (!Input.In(x, y)) return null; int z = zoneOf[Idx(x, y)]; return z < 0 ? null : Zones[z]; }
    public AreaZone Base => BaseZone >= 0 ? Zones[BaseZone] : null;
    /// <summary>가상 벽 검수 사소 3: a tile the gaps closed (false: built without gaps, or outside the window).</summary>
    public bool IsGap(int x, int y) => gapTile != null && Input.In(x, y) && gapTile.Contains(Idx(x, y)) || IsNeck(x, y);
}

public static class AIBaseAreaMap
{
    public const int Radius = 64;          // 설계 Q5: the window r (129×129) — the base design's and the farm's kinds still read at it
    public const int WideRadius = 96;      // … once more at this r when a base clue reaches the window's edge
    // 기지범위 v2 (사용자 결정 2026-11-26 "어차피 20칸 해놔도 20칸 이상으로 넓으면 추가스캔 하지?", design-v2.md 2-1): the base range
    // judgement alone reads from 20 and widens step by step while a base clue zone reaches the window's edge, up to AreaMaxR
    public static readonly int[] AreaSteps = { 20, 40, 64, 96, 128 };
    public const int AreaMaxR = 128;       // = AIBaseAreaRead.MaxRadius
    public const int DiskR = 20;           // v2 5장: no zone chosen (or no record) — the disk of 20 round the scan's start (AIShareRules.BaseChestRadius)
    public const int Cell = 4;             // the coarse grid: Cell×Cell tiles a letter
    public const int TinyTiles = 3;        // a zone this small gets no id (folded into a neighbour's clues)
    public const int EdgeWideTiles = 400;  // a zone at the window's edge bigger than this is 'wide'
    public const int WideTiles = 1024;     // 검수 반영 중간 2 (HEAD 결정): a zone bigger than this is 'wide' anyway (S3.5 tunes it)
    public const int SceneNear = 8;        // a scene this near a zone is told in its clues
    public const float UnloadedMax = 0.05f;   // 설계 7장: more not loaded than this — no judging (wait)
    public const int PromptRev = 7;        // 2: 검수 반영 (넓음, 기타 물체, 숫자 id, 'id:' lines); 3: 검수 2 (강한 흔적, 숫자 id도 따옴표로); 4: S3.5 갇힌 밭(H) — 일군 땅 작물 공간은 문 없어도 기지; 5: 기지범위 v2 — @는 스캔 시작 위치(사용자 결정 2026-11-26), 빈 base, 못 본 칸; 6: 가둠 벽·목의 범례(지도 판 3); 7: 기지점 구역(가둔 코어 방)은 늘 기지 — 지도 글 [기지점 구역] 줄
    public const string Ids = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";   // 검수 반영 중간 1 (HEAD 결정): + 0…9
    public static int MaxIds => Ids.Length;   // 62
    // the kinds that are a person's trace in a zone ('Object kinds' at the top)
    public static readonly HashSet<string> HumanKinds = new HashSet<string>(StringComparer.Ordinal) { "chest", "station", "light", "bed", "plant", "pot", "placeable" };
    // 검수 2 반영: the strong ones — every person's kind but a light
    public static readonly HashSet<string> StrongKinds = new HashSet<string>(StringComparer.Ordinal) { "chest", "station", "bed", "plant", "pot", "placeable" };

    public static bool IsOpen(char c) => c == '.' || c == '=' || c == '~' || c == 'O' || c == 'N';
    public static bool IsWall(char c) => c == '#' || c == 'B' || c == 'S' || c == 'f';
    // 가상 벽 (design-gapwall.md 2장): what closes a gap's two ends — a wall, a fence, a door, lava (already zone borders)
    public static bool GapEnd(char c) => IsWall(c) || c == 'D' || c == '^';
    // 가상 벽 검수 중요 1 (HEAD 결정): a gap is a person's — at least one of its two ends is made (B a made wall, f a fence, D a door) or a
    // '#' the placed-wall ledger holds (AreaInput.placedWalls). A gap between natural walls only (a cave's neck, a stone in a narrow
    // cave) is left open: the script does not cut a natural cave. The ledger has the members' walls only — a host's dirt-block wall
    // ('#', not in the ledger) is a person's end only when its other end is made (the limit, fix-gap.md)
    public static bool GapHumanEnd(char c, bool placed) => c == 'B' || c == 'f' || c == 'D' || c == '#' && placed;
    public const int GapMax = 2;        // a gap 1 or 2 tiles wide
    // 가상 벽 검수 중요 4 (HEAD 결정): the map version of a record — 1 no gaps (every record before the gap commit, rev 4 and the first
    // rev 5 ones), 2 with gaps. A record says which map it was judged on ("map_ver"); its saved map, the watch's map, the tools' maps
    // are built the same way (GapsFor), not by the prompt rev
    // 3: with the enclosure too (AIBaseAreaEnclose: the traces linked, the land outside E closed, the necks inside E cut). A record of
    // version 2 (a host's range, an old judgement) is built again and watched on its own version's map
    public const int MapVer = 3;
    public static bool GapsFor(int mapVer) => mapVer >= 2;
    public static bool EncloseFor(int mapVer) => mapVer >= 3;
    /// <summary>The map version a record is built again (and watched) on: its own (1 an old record).</summary>
    public static int VerOf(AreaRecord rec) => rec?.MapVer ?? 1;
    public const int GapDepthMax = 2;   // … and no more than 2 tiles deep (a fence or a wall's thickness): a longer narrow run is a corridor, kept open
    // 가상 벽 검수 중요 2 (HEAD 결정): a gap is kept only when it cuts — it touches 2 regions or more and each but the largest is more than a
    // tiny zone (TinyTiles + 1; a 9~15 tile store room's door is closed too); the filter runs until nothing changes (a gap opened again
    // joins its regions, the sizes are counted again)
    public const int GapSideMin = TinyTiles + 1;
    public const int GapPassMax = 256;  // the filter's rounds at most (one failing group opened a round)

    // fix-gap (검수 중요 2 시험에서 찾음): a gap is a hole in a wall LINE — past at least one of its ends the wall carries on the same way
    // (a 2 wide stretch of a room between two side openings is no hole: its ends are lone wall tiles across)
    /// <summary>가상 벽: the open tiles of the input that close a gap (tile indexes, row 0 = loY). A tile is narrow across x when its run
    /// of open tiles along x is 1..GapMax long and ends at a GapEnd on both sides inside the window (likewise across y); it is a gap
    /// tile when the run of tiles narrow the same way through it, along the other axis, is no longer than GapDepthMax. The gap that
    /// holds the base point is left open (the scan's start stays in a zone).</summary>
    public static HashSet<int> GapTiles(AreaInput a)
    {
        var res = new HashSet<int>();
        if (a == null) return res;
        int n = a.n;
        char C(int x, int y) => a.rows[n - 1 - y][x];   // window coords 0..n-1, y up
        bool Human(int x, int y) => GapHumanEnd(C(x, y), a.placedWalls.Count > 0 && a.placedWalls.Contains((a.loX + x, a.loY + y)));
        var nx = new bool[n * n]; var ny = new bool[n * n];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; )
            {
                if (!IsOpen(C(x, y))) { x++; continue; }
                int x1 = x; while (x1 + 1 < n && IsOpen(C(x1 + 1, y))) x1++;
                int len = x1 - x + 1;
                if (len <= GapMax && x > 0 && x1 < n - 1 && GapEnd(C(x - 1, y)) && GapEnd(C(x1 + 1, y)) && (Human(x - 1, y) || Human(x1 + 1, y))
                    && (x > 1 && GapEnd(C(x - 2, y)) || x1 < n - 2 && GapEnd(C(x1 + 2, y)))) for (int k = x; k <= x1; k++) nx[y * n + k] = true;
                x = x1 + 1;
            }
        for (int x = 0; x < n; x++)
            for (int y = 0; y < n; )
            {
                if (!IsOpen(C(x, y))) { y++; continue; }
                int y1 = y; while (y1 + 1 < n && IsOpen(C(x, y1 + 1))) y1++;
                int len = y1 - y + 1;
                if (len <= GapMax && y > 0 && y1 < n - 1 && GapEnd(C(x, y - 1)) && GapEnd(C(x, y1 + 1)) && (Human(x, y - 1) || Human(x, y1 + 1))
                    && (y > 1 && GapEnd(C(x, y - 2)) || y1 < n - 2 && GapEnd(C(x, y1 + 2)))) for (int k = y; k <= y1; k++) ny[k * n + x] = true;
                y = y1 + 1;
            }
        // depth: narrow-across-x tiles in a column run (along y) no longer than GapDepthMax; likewise across y along x
        for (int x = 0; x < n; x++)
            for (int y = 0; y < n; )
            {
                if (!nx[y * n + x]) { y++; continue; }
                int y1 = y; while (y1 + 1 < n && nx[(y1 + 1) * n + x]) y1++;
                if (y1 - y + 1 <= GapDepthMax) for (int k = y; k <= y1; k++) res.Add(k * n + x);
                y = y1 + 1;
            }
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; )
            {
                if (!ny[y * n + x]) { x++; continue; }
                int x1 = x; while (x1 + 1 < n && ny[y * n + x1 + 1]) x1++;
                if (x1 - x + 1 <= GapDepthMax) for (int k = x; k <= x1; k++) res.Add(y * n + k);
                x = x1 + 1;
            }
        // a real cut only (검수 중요 2, HEAD 결정: the filter runs until nothing changes): label the open regions with the gaps closed;
        // a gap group that touches fewer than 2 regions cuts nothing — all such are opened, then counted again; else, of the groups whose
        // smallest side (a region but the largest) is under GapSideMin, ONE is opened — the one with the smallest such side, and of those
        // the one whose largest side is smallest (a gap inside the base joins two of its rooms before the door to the cave is given up)
        // — and the regions are counted again. GapPassMax rounds at most (then every failing group is opened at once).
        var comp = new int[n * n];
        for (int pass = 0; res.Count > 0; pass++)
        {
            for (int i = 0; i < comp.Length; i++) comp[i] = -1;
            var size = new List<int>(); var qq = new Queue<int>();
            for (int s0 = 0; s0 < n * n; s0++)
            {
                if (comp[s0] >= 0 || res.Contains(s0) || !IsOpen(C(s0 % n, s0 / n))) continue;
                int id = size.Count, cnt = 0; comp[s0] = id; qq.Enqueue(s0);
                while (qq.Count > 0)
                {
                    int i = qq.Dequeue(); cnt++; int x = i % n, y = i / n;
                    for (int k = 0; k < 4; k++)
                    {
                        int xx = x + Dx[k], yy = y + Dy[k];
                        if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                        int j = yy * n + xx;
                        if (comp[j] >= 0 || res.Contains(j) || !IsOpen(C(xx, yy))) continue;
                        comp[j] = id; qq.Enqueue(j);
                    }
                }
                size.Add(cnt);
            }
            var seen = new HashSet<int>(); var noCut = new List<int>();
            var fail = new List<(List<int> group, int small, int big)>();
            foreach (int g0 in res)
            {
                if (seen.Contains(g0)) continue;
                var group = new List<int>(); var touch = new HashSet<int>(); seen.Add(g0); qq.Enqueue(g0);
                while (qq.Count > 0)
                {
                    int i = qq.Dequeue(); group.Add(i); int x = i % n, y = i / n;
                    for (int k = 0; k < 4; k++)
                    {
                        int xx = x + Dx[k], yy = y + Dy[k];
                        if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                        int j = yy * n + xx;
                        if (res.Contains(j)) { if (seen.Add(j)) qq.Enqueue(j); }
                        else if (comp[j] >= 0) touch.Add(comp[j]);
                    }
                }
                if (touch.Count < 2) { noCut.AddRange(group); continue; }
                int big = -1; foreach (int c in touch) if (big < 0 || size[c] > size[big]) big = c;
                int small = int.MaxValue; foreach (int c in touch) if (c != big) small = Math.Min(small, size[c]);
                if (small < GapSideMin) fail.Add((group, small, size[big]));
            }
            if (noCut.Count > 0) { foreach (int i in noCut) res.Remove(i); continue; }
            if (fail.Count == 0) break;
            if (pass >= GapPassMax) { foreach (var f in fail) foreach (int i in f.group) res.Remove(i); break; }
            var pick = fail[0];
            foreach (var f in fail) if (f.small < pick.small || f.small == pick.small && f.big < pick.big) pick = f;
            foreach (int i in pick.group) res.Remove(i);
        }
        // the base point's gap stays open (its 4-connected group of gap tiles)
        if (a.In(a.baseX, a.baseY))
        {
            int b = (a.baseY - a.loY) * n + (a.baseX - a.loX);
            if (res.Contains(b))
            {
                var q = new Queue<int>(); q.Enqueue(b); res.Remove(b);
                while (q.Count > 0)
                {
                    int i = q.Dequeue(), x = i % n, y = i / n;
                    for (int k = 0; k < 4; k++)
                    {
                        int xx = x + Dx[k], yy = y + Dy[k];
                        if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                        int j = yy * n + xx;
                        if (res.Remove(j)) q.Enqueue(j);
                    }
                }
            }
        }
        return res;
    }
    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };

    // 설계 7장 첫 줄: judge only a loaded base — the base tile loaded. 기지범위 v2 (design-v2.md 2-2 4): the 5 % gate (UnloadedMax) is gone —
    // the '?' tiles are made on purpose now (the tiles past the Start circles masked, AIBaseAreaScan.MaskUnloaded) and the zones they
    // touch say so (unloadedEdge, the record's partial); UnloadedMax stays for the dump's file only
    public static bool CanJudge(AreaInput a, out string why)
    {
        why = "";
        if (a == null) { why = "지도 없음"; return false; }
        if (a.At(a.baseX, a.baseY) == '?') { why = "기지 지점 칸이 로드 안 됨"; return false; }
        return true;
    }

    public static AreaMap Build(AreaInput a) => Build(a, 1);
    /// <summary>The map of a version (MapVer): 1 plain (the base design's), 2 with the gaps, 3 with the gaps and the enclosure (the base
    /// range judgement's maps: the judge, the watch, the dump; a record's saved map by its own version).</summary>
    public static AreaMap Build(AreaInput a, int mapVer)
    {
        if (a == null) return null;   // 검수 반영 낮음 6: as CanJudge / NeedsWider / Fallback
        bool gaps = GapsFor(mapVer);
        var m = new AreaMap { Input = a, GapsOn = gaps, Ver = mapVer >= 3 ? 3 : gaps ? 2 : 1 };
        var gapT = gaps ? GapTiles(a) : null; m.gapTile = gapT;
        var encl = EncloseFor(mapVer) ? AIBaseAreaEnclose.Of(a, gapT) : null; m.Encl = encl;
        bool Open(int i, char c) => IsOpen(c) && (gapT == null || !gapT.Contains(i)) && (encl == null || encl.InE[i] && !encl.Necks.Contains(i));
        int n = a.n, all = n * n;
        m.zoneOf = new int[all]; m.doorOf = new int[all];
        for (int i = 0; i < all; i++) { m.zoneOf[i] = -1; m.doorOf[i] = -1; }
        char C(int i) => a.rows[n - 1 - i / n][i % n];
        int X(int i) => a.loX + i % n; int Y(int i) => a.loY + i / n;

        // raw components of the open tiles, and the door groups
        var raw = new List<List<int>>();
        var q = new Queue<int>();
        for (int s = 0; s < all; s++)
        {
            char c = C(s);
            bool open = Open(s, c), door = c == 'D';
            if (!open && !door || (open ? m.zoneOf[s] : m.doorOf[s]) >= 0) continue;
            var list = new List<int>();
            int id = open ? raw.Count : m.Doors.Count;
            if (open) m.zoneOf[s] = id; else m.doorOf[s] = id;
            q.Enqueue(s);
            while (q.Count > 0)
            {
                int i = q.Dequeue(); list.Add(i);
                int x = X(i), y = Y(i);
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + Dx[k], ny = y + Dy[k];
                    if (!a.In(nx, ny)) continue;
                    int j = m.Idx(nx, ny); char cj = C(j);
                    if (open ? !Open(j, cj) || m.zoneOf[j] >= 0 : cj != 'D' || m.doorOf[j] >= 0) continue;
                    if (open) m.zoneOf[j] = id; else m.doorOf[j] = id;
                    q.Enqueue(j);
                }
            }
            if (open) raw.Add(list);
            else { var d = new AreaDoor(); foreach (int i in list) d.tiles.Add((X(i), Y(i))); m.Doors.Add(d); }
        }
        int baseRaw = a.In(a.baseX, a.baseY) ? m.zoneOf[m.Idx(a.baseX, a.baseY)] : -1;

        // fold the small components into a neighbour (through a door, else across one wall tile); the base's never folds
        var owner = new int[raw.Count];
        for (int z = 0; z < raw.Count; z++) owner[z] = z;
        for (int z = 0; z < raw.Count; z++)
        {
            if (raw[z].Count > TinyTiles || z == baseRaw) continue;
            var votes = new Dictionary<int, int>();
            foreach (int i in raw[z])
            {
                int x = X(i), y = Y(i);
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + Dx[k], ny = y + Dy[k];
                    if (!a.In(nx, ny)) continue;
                    char c1 = a.At(nx, ny);
                    if (c1 == 'D')
                    {
                        foreach (var t in m.Doors[m.doorOf[m.Idx(nx, ny)]].tiles)
                            for (int k2 = 0; k2 < 4; k2++) Vote(t.x + Dx[k2], t.y + Dy[k2]);
                    }
                    else if (IsWall(c1)) Vote(nx + Dx[k], ny + Dy[k]);
                }
            }
            int best = -1, bv = 0;
            foreach (var kv in votes) if (kv.Value > bv || kv.Value == bv && kv.Key < best) { best = kv.Key; bv = kv.Value; }
            owner[z] = best;   // -1: left out
            void Vote(int vx, int vy)
            {
                if (!a.In(vx, vy)) return;
                int o = m.zoneOf[m.Idx(vx, vy)];
                if (o < 0 || o == z || raw[o].Count <= TinyTiles && o != baseRaw) return;
                votes[o] = votes.TryGetValue(o, out int c0) ? c0 + 1 : 1;
            }
        }
        // the kept components, the largest first (the base's always kept) → ids by distance to the base
        var kept = new List<int>();
        for (int z = 0; z < raw.Count; z++) if (owner[z] == z) kept.Add(z);
        var zoneOfRaw = new Dictionary<int, AreaZone>();
        foreach (int z in kept)
        {
            var zone = new AreaZone();
            foreach (int i in raw[z]) zone.tiles.Add((X(i), Y(i)));
            zoneOfRaw[z] = zone;
        }
        for (int z = 0; z < raw.Count; z++)
        {
            if (owner[z] == z) continue;
            if (owner[z] < 0) { m.TinyLeft++; foreach (int i in raw[z]) m.zoneOf[i] = -1; continue; }
            var zone = zoneOfRaw[owner[z]]; zone.folded++;
            foreach (int i in raw[z]) zone.tiles.Add((X(i), Y(i)));
        }
        foreach (var zone in zoneOfRaw.Values)
            foreach (var t in zone.tiles)
            {
                zone.x0 = Math.Min(zone.x0, t.x); zone.x1 = Math.Max(zone.x1, t.x); zone.y0 = Math.Min(zone.y0, t.y); zone.y1 = Math.Max(zone.y1, t.y);
                if (t.x == a.loX || t.y == a.loY || t.x == a.loX + n - 1 || t.y == a.loY + n - 1) zone.edge = true;
                if (!zone.unloadedEdge) for (int k = 0; k < 4; k++) if (a.At(t.x + Dx[k], t.y + Dy[k]) == '?') { zone.unloadedEdge = true; break; }   // v2 2-2 5
                if (encl != null && !zone.ring) for (int k = 0; k < 4; k++) if (m.IsRing(t.x + Dx[k], t.y + Dy[k])) { zone.ring = true; break; }
                if (a.At(t.x, t.y) == '=') { zone.floor++; if (a.rails.Contains(t)) zone.railFloor++; }
            }
        foreach (var zone in zoneOfRaw.Values)
        {
            double bd = double.MaxValue;
            foreach (var t in zone.tiles) bd = Math.Min(bd, Math.Sqrt((double)(t.x - a.baseX) * (t.x - a.baseX) + (double)(t.y - a.baseY) * (t.y - a.baseY)));
            zone.baseDist = (int)Math.Round(bd);
        }
        var bySize = new List<int>(kept);
        bySize.Sort((p, r) => zoneOfRaw[p].Area == zoneOfRaw[r].Area ? p.CompareTo(r) : zoneOfRaw[r].Area.CompareTo(zoneOfRaw[p].Area));
        // 검수 반영 중간 1: the zones in the largest-first order (their index); the names are given after the clues (below)
        var baseZone = baseRaw >= 0 && zoneOfRaw.ContainsKey(baseRaw) ? zoneOfRaw[baseRaw] : null;
        foreach (int z in bySize) m.Zones.Add(zoneOfRaw[z]);
        for (int i = 0; i < m.Zones.Count; i++)
        {
            var z = m.Zones[i]; z.index = i;
            foreach (var t in z.tiles) m.zoneOf[m.Idx(t.x, t.y)] = i;
        }
        if (baseZone != null) { m.BaseZone = baseZone.index; baseZone.hasBase = true; }
        if (a.hasCore) { var cz = m.ZoneAt(a.coreX, a.coreY); if (cz != null) cz.hasCore = true; }
        if (a.hasHost) { var hz = m.ZoneAt(a.hostX, a.hostY); if (hz != null) hz.hasHost = true; }

        // doors: the zones each joins
        foreach (var d in m.Doors)
            foreach (var t in d.tiles)
                for (int k = 0; k < 4; k++) { var z = m.ZoneAt(t.x + Dx[k], t.y + Dy[k]); if (z != null) d.zones.Add(z.index); }
        foreach (var d in m.Doors)
            foreach (int zi in d.zones)
            {
                m.Zones[zi].doors++;
                foreach (int zj in d.zones) if (zj != zi) m.Zones[zi].byDoor.Add(zj);
            }
        // 가상 벽: the gaps (4-connected groups of gap tiles) and the zones each touches
        if (gapT != null && gapT.Count > 0)
        {
            var done = new HashSet<int>();
            foreach (int s0 in gapT)
            {
                if (!done.Add(s0)) continue;
                var g = new AreaGap(); var q2 = new Queue<int>(); q2.Enqueue(s0);
                while (q2.Count > 0)
                {
                    int i = q2.Dequeue(); int x = X(i), y = Y(i); g.tiles.Add((x, y));
                    for (int k = 0; k < 4; k++)
                    {
                        int xx = x + Dx[k], yy = y + Dy[k];
                        if (!a.In(xx, yy)) continue;
                        int j = m.Idx(xx, yy);
                        if (gapT.Contains(j)) { if (done.Add(j)) q2.Enqueue(j); }
                        else { var z = m.ZoneAt(xx, yy); if (z != null) g.zones.Add(z.index); }
                    }
                }
                m.Gaps.Add(g);
                foreach (int zi in g.zones)
                {
                    foreach (var t in g.tiles) for (int k = 0; k < 4; k++) if (m.ZoneAt(t.x + Dx[k], t.y + Dy[k])?.index == zi) { m.Zones[zi].gapTiles++; break; }
                    foreach (int zj in g.zones) if (zj != zi) m.Zones[zi].byGap.Add(zj);
                }
            }
        }
        // map version 3: the necks (4-connected groups of neck tiles) and the zones each touches
        if (encl != null && encl.Necks.Count > 0)
        {
            var done = new HashSet<int>();
            foreach (int s0 in encl.Necks)
            {
                if (!done.Add(s0)) continue;
                var g = new AreaGap(); var q2 = new Queue<int>(); q2.Enqueue(s0);
                while (q2.Count > 0)
                {
                    int i = q2.Dequeue(); int x = X(i), y = Y(i); g.tiles.Add((x, y));
                    for (int k = 0; k < 4; k++)
                    {
                        int xx = x + Dx[k], yy = y + Dy[k];
                        if (!a.In(xx, yy)) continue;
                        int j = m.Idx(xx, yy);
                        if (encl.Necks.Contains(j)) { if (done.Add(j)) q2.Enqueue(j); }
                        else { var z = m.ZoneAt(xx, yy); if (z != null) g.zones.Add(z.index); }
                    }
                }
                m.Necks.Add(g);
                foreach (int zi in g.zones)
                {
                    foreach (var t in g.tiles) for (int k = 0; k < 4; k++) if (m.ZoneAt(t.x + Dx[k], t.y + Dy[k])?.index == zi) { m.Zones[zi].neckTiles++; break; }
                    foreach (int zj in g.zones) if (zj != zi) m.Zones[zi].byNeck.Add(zj);
                }
            }
        }
        // the walls round each zone (each wall tile once), and the zones one wall tile away
        foreach (var z in m.Zones)
        {
            var seen = new HashSet<(int, int)>();
            var sets = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var t in z.tiles)
                for (int k = 0; k < 4; k++)
                {
                    int wx = t.x + Dx[k], wy = t.y + Dy[k];
                    char c = a.At(wx, wy);
                    if (!IsWall(c) || !seen.Add((wx, wy))) continue;
                    if (c == '#') { z.wallHash++; string ts = a.Tileset(wx, wy); if (ts != "") sets[ts] = sets.TryGetValue(ts, out int v) ? v + 1 : 1; }
                    else if (c == 'B') z.wallB++; else if (c == 'S') z.wallS++; else z.wallF++;
                    for (int k2 = 0; k2 < 4; k2++)
                    {
                        var o = m.ZoneAt(wx + Dx[k2], wy + Dy[k2]);
                        if (o != null && o != z) z.byWall.Add(o.index);
                    }
                }
            var sl = new List<KeyValuePair<string, int>>(sets);
            sl.Sort((p, r) => p.Value != r.Value ? r.Value.CompareTo(p.Value) : string.CompareOrdinal(p.Key, r.Key));
            for (int i = 0; i < sl.Count && i < 2; i++) z.hashSets.Add(sl[i].Key);
            foreach (int dz in z.byDoor) z.byWall.Remove(dz);
        }
        // objects: the zone of their tile (an object on no zone tile: a zone next to it)
        foreach (var o in a.objects)
        {
            if (o.kind == "spawnpad" || o.kind == "respawn" || o.kind == "door" || o.kind == "owndoor") continue;   // doors: the door list
            AreaZone z = null;
            foreach (var t in o.tiles) { z = m.ZoneAt(t.x, t.y); if (z != null) break; }
            if (z == null) foreach (var t in o.tiles) { for (int k = 0; k < 4 && z == null; k++) z = m.ZoneAt(t.x + Dx[k], t.y + Dy[k]); if (z != null) break; }
            if (z == null) continue;
            if (o.kind == "core") { z.hasCore = true; continue; }
            // 검수 반영 중간 3: only a person's kind is a placed object; an unknown kind (object, statue, …) is 기타 물체
            bool human = !o.scene && HumanKinds.Contains(o.kind);
            var book = o.scene ? z.sceneObj : human ? z.placed : z.other;
            book[o.kind] = book.TryGetValue(o.kind, out int c0) ? c0 + 1 : 1;
            if (o.claimed && human) z.claimed++;
            if (human && a.aiPlaced.Count > 0 && o.tiles.Count > 0 && a.aiPlaced.Contains(AnchorOf(o))) z.aiPlaced++;
        }
        // scenes near each zone
        foreach (var s in a.scenes)
            foreach (var z in m.Zones)
            {
                if (s.x < z.x0 - SceneNear || s.x > z.x1 + SceneNear || s.y < z.y0 - SceneNear || s.y > z.y1 + SceneNear) continue;
                int best = int.MaxValue;
                foreach (var t in z.tiles) best = Math.Min(best, Math.Max(Math.Abs(t.x - s.x), Math.Abs(t.y - s.y)));
                if (best <= SceneNear) z.scenesNear.Add((s.name, best));
            }
        // the record's dug tiles each zone holds (none: 0 everywhere, the rules as before)
        if (a.pinned.Count > 0) foreach (var z in m.Zones) foreach (var t in z.tiles) if (a.pinned.Contains(t)) z.pinned++;
        Name(m, baseZone);
        return m;
    }

    // 검수 반영 중간 1 (HEAD 결정): which zones get a name when there are more than MaxIds — (a) the base's zone, (b) the zones a
    // person was in (nearer first), (c) the zones a door joins to the base's (nearer first), (d) the rest, the largest first.
    // The names go by the distance to the base (the base's zone A). A person's zone left '*' is a map warning.
    static void Name(AreaMap m, AreaZone baseZone)
    {
        int Group(AreaZone z) => z == baseZone ? 0 : z.Human ? 1 : baseZone != null && baseZone.byDoor.Contains(z.index) ? 2 : 3;
        var order = new List<AreaZone>(m.Zones);
        order.Sort((p, r) =>
        {
            int gp = Group(p), gr = Group(r);
            if (gp != gr) return gp.CompareTo(gr);
            if (gp < 3 && p.baseDist != r.baseDist) return p.baseDist.CompareTo(r.baseDist);
            if (p.Area != r.Area) return r.Area.CompareTo(p.Area);
            return p.index.CompareTo(r.index);
        });
        var named = new List<AreaZone>();
        foreach (var z in order) { if (named.Count < MaxIds) named.Add(z); else z.id = "*"; }
        named.Sort((p, r) => p == r ? 0 : p == baseZone ? -1 : r == baseZone ? 1 : p.baseDist != r.baseDist ? p.baseDist.CompareTo(r.baseDist) : r.Area != p.Area ? r.Area.CompareTo(p.Area) : p.index.CompareTo(r.index));
        for (int i = 0; i < named.Count; i++) { named[i].id = Ids[i].ToString(); m.ById[named[i].id] = named[i]; }
        m.Unnamed = m.Zones.Count - named.Count;
        var left = new List<string>();
        foreach (var z in m.Zones) if (z.id == "*" && z.Human) left.Add($"({z.x0}..{z.x1},{z.y0}..{z.y1}) {z.Area}칸");
        if (left.Count > 0) m.Warnings.Add($"사람 흔적 구역 {left.Count}개가 이름 없이 남음(*): " + string.Join(", ", left));
    }
    /// <summary>An object's anchor: the lowest x and y of its tiles (the placed-object ledger's row, AIBasePlanMap.Box's x0 · y0).</summary>
    public static (int x, int y) AnchorOf(AreaObject o)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue;
        foreach (var t in o.tiles) { if (t.x < x0) x0 = t.x; if (t.y < y0) y0 = t.y; }
        return (x0, y0);
    }

    // the named zones in id order
    public static List<AreaZone> Named(AreaMap m)
    {
        var l = new List<AreaZone>();
        foreach (char c in Ids) if (m.ById.TryGetValue(c.ToString(), out var z)) l.Add(z);
        return l;
    }

    // the next window: a linked trace (the base point too) within WiderMargin of the window's edge, or the seed square reaching it
    // (AIBaseAreaEnclose); false once the window is maxR (the kind's last step: the base range judgement AreaMaxR 128; the dump
    // WideRadius 96) and for a map built without the enclosure (map version 1 · 2)
    public static bool NeedsWider(AreaMap m, out string why, int maxR = WideRadius)
    {
        why = "";
        if (m?.Encl == null || m.Input.Radius >= maxR || !m.Encl.Wider) return false;
        why = m.Encl.WiderWhy;
        return true;
    }

    // ------------------------------------------------------------------ the coarse grid

    // Cell×Cell tiles a letter, the top row first: '@' the base point, '+' a door in it, '?' mostly not loaded, else the zone with
    // the most tiles there when it has Cell tiles or more or no fewer than the walls ('*' an unnamed zone), else '#'
    public static List<string> Grid(AreaMap m)
    {
        var a = m.Input; int n = a.n, g = (n + Cell - 1) / Cell;
        var res = new List<string>();
        var count = new Dictionary<int, int>();
        for (int gr = 0; gr < g; gr++)
        {
            var sb = new StringBuilder(g);
            for (int gc = 0; gc < g; gc++)
            {
                bool hasBase = false, hasDoor = false, hasGap = false; int un = 0, wall = 0, tiles = 0, ring = 0;
                count.Clear();
                for (int dr = 0; dr < Cell; dr++)
                    for (int dc = 0; dc < Cell; dc++)
                    {
                        int r = gr * Cell + dr, c = gc * Cell + dc;
                        if (r >= n || c >= n) continue;
                        int x = a.loX + c, y = a.loY + n - 1 - r;
                        tiles++;
                        char ch = a.rows[r][c];
                        if (x == a.baseX && y == a.baseY) hasBase = true;
                        if (ch == 'D') hasDoor = true;
                        else if (ch == '?') un++;
                        else if (m.gapTile != null && m.gapTile.Contains(m.Idx(x, y)) || m.IsNeck(x, y)) { hasGap = true; wall++; }
                        else if (m.IsRing(x, y)) { ring++; wall++; }
                        else
                        {
                            int z = m.zoneOf[m.Idx(x, y)];
                            if (z >= 0) count[z] = count.TryGetValue(z, out int v) ? v + 1 : 1; else wall++;
                        }
                    }
                int bz = -1, bc = 0;
                foreach (var kv in count) if (kv.Value > bc || kv.Value == bc && kv.Key < bz) { bz = kv.Key; bc = kv.Value; }
                char o = hasBase ? '@' : hasDoor ? '+' : un * 2 > tiles ? '?' : hasGap ? '|' : bz >= 0 && (bc >= Cell || bc >= wall) ? m.Zones[bz].id[0] : ring * 2 > tiles ? ' ' : '#';
                sb.Append(o);
            }
            res.Add(sb.ToString());
        }
        return res;
    }

    // ------------------------------------------------------------------ the text

    static readonly (string kind, string word)[] PlacedWords =
    {
        ("chest", "상자"), ("station", "작업대·화로"), ("light", "횃불·등"), ("bed", "침대"), ("plant", "화분·밭"), ("pot", "요리솥"),
        ("placeable", "그밖 놓은 물건"), ("statue", "석상·제단"), ("object", "모르는 물체"),
    };
    static string Kinds(Dictionary<string, int> d)
    {
        var l = new List<string>();
        foreach (var w in PlacedWords) if (d.TryGetValue(w.kind, out int v) && v > 0) l.Add(w.word + v);
        foreach (var kv in d) { bool known = false; foreach (var w in PlacedWords) if (w.kind == kv.Key) known = true; if (!known && kv.Value > 0) l.Add(kv.Key + kv.Value); }
        return string.Join(" ", l);
    }
    // the zones' ids in id order ('*' once)
    static string IdList(AreaMap m, IEnumerable<int> zs)
    {
        var l = new List<string>();
        foreach (int z in zs) { string id = m.Zones[z].id; if (!l.Contains(id)) l.Add(id); }
        l.Sort((p, r) => (p == "*" ? 99 : Ids.IndexOf(p[0])).CompareTo(r == "*" ? 99 : Ids.IndexOf(r[0])));
        return string.Join(",", l);
    }

    // one zone's clue line (설계 3.2): "id: …" (검수 반영 중간 1: the ids are letters and digits, the colon keeps a digit id
    // apart from the numbers after it)
    public static string ZoneLine(AreaMap m, AreaZone z)
    {
        var p = new List<string>();
        p.Add($"{z.id}: {z.Area}칸{(z.pinned > 0 ? $" (판 칸 {z.pinned})" : "")} x{z.x0}..{z.x1} y{z.y0}..{z.y1}" + (z.edge ? " 창 끝(더 이어짐)" : "") + (z.unloadedEdge ? " 아직 못 본 칸에 닿음(더 이어질 수 있음)" : "") + (z.Wide ? " 넓음" : ""));
        var mark = new List<string>();
        if (z.hasBase) mark.Add("@스캔 시작");   // 기지범위 v2 (사용자 결정 2026-11-26): the base point is the scan's start, nothing more
        if (z.hasCore) mark.Add("코어");
        if (z.hasHost) mark.Add("호스트");
        p.Add(mark.Count > 0 ? string.Join(" ", mark) : $"스캔 시작 위치까지 {z.baseDist}칸");
        if (z.floor > 0) p.Add($"깐 바닥 {z.floor}");
        string placed = Kinds(z.placed);
        p.Add(placed == "" ? "놓은 물건 0" : placed + (z.claimed > 0 ? $"(주인 있음 {z.claimed})" : ""));
        if (z.aiPlaced > 0) p.Add($"AI가 놓은 시설 {z.aiPlaced}개");
        if (z.SceneObjects > 0) p.Add($"장면물체{z.SceneObjects}({Kinds(z.sceneObj)})");
        if (z.Other > 0) p.Add($"기타 물체 {z.Other}개");   // 검수 반영 중간 3: not a person's trace
        var w = new List<string>();
        if (z.wallHash > 0) w.Add($"#{z.wallHash}" + (z.hashSets.Count > 0 ? $"({string.Join(",", z.hashSets)})" : ""));
        if (z.wallB > 0) w.Add($"B{z.wallB}");
        if (z.wallS > 0) w.Add($"S{z.wallS}");
        if (z.wallF > 0) w.Add($"f{z.wallF}");
        if (w.Count > 0) p.Add("둘레 " + string.Join(" ", w));
        if (z.doors > 0) p.Add($"문 {z.doors}개" + (z.byDoor.Count > 0 ? "→" + IdList(m, z.byDoor) : ""));
        if (z.byWall.Count > 0) p.Add("벽 너머→" + IdList(m, z.byWall));
        if (z.gapTiles > 0) p.Add($"가상 벽 {z.gapTiles}칸" + (z.byGap.Count > 0 ? "→" + IdList(m, z.byGap) : ""));
        if (z.neckTiles > 0) p.Add($"목 {z.neckTiles}칸" + (z.byNeck.Count > 0 ? "→" + IdList(m, z.byNeck) : ""));
        if (z.ring) p.Add("가둠 벽에 닿음");
        if (z.scenesNear.Count > 0)
        {
            var s = new List<string>();
            foreach (var t in z.scenesNear) s.Add(t.dist == 0 ? $"{t.name}(안)" : $"{t.name} {t.dist}칸");
            p.Add("둘레 장면 " + string.Join(", ", s));
        }
        return string.Join(" · ", p);
    }

    // 검수 반영 중간 1: the grid's letters and digits are zone ids; the other marks are no letter or digit (# + ? @ *)
    public static readonly string Legend = "[범례] 격자: 영문자·숫자 = 구역 이름(대소문자 구별)  # 벽  + 문  ? 아직 못 본 칸  @ 스캔 시작 위치  * 이름 없는 구역\n" +
        "[범례] 구역 줄은 '이름: 넓이 …'. 둘레 벽: # 자연 재료 벽(흙·돌 등, 놓은 블록일 수 있음)  B 만든 벽  S 구조물 벽  f 울타리. " +
        $"넓음 = 창 끝에 닿고 {EdgeWideTiles}칸 넘음, 또는 {WideTiles}칸 넘고 횃불 말고는 놓은 물건이 없음. 기타 물체 = 종류를 모르는 물체(사람 흔적 아님)";

    // 가상 벽: one legend line, only on a map built with gaps (rev stays 5: the brief is unchanged — design-gapwall.md 5장)
    public static readonly string GapLegend = $"[범례] | 가상 벽: 벽·울타리 사이 1~{GapMax}칸 틈을 막아 구역을 나눴다. 기지 안 방 사이 통로나 부서진 울타리일 수 있다. 구역 줄의 '가상 벽 N칸→' = 그 틈 너머 구역";   // 가상 벽 검수 중요 3 (HEAD 결정 문구)

    // map version 3: the enclosure's legend lines
    public static readonly string EncloseLegend = $"[범례] 가둠 벽(격자 빈칸): 사람 흔적(놓은 물건·깐 바닥·만든 벽)에서 멀어 이번 판단에 넣지 않은 곳. 구역 줄의 '가둠 벽에 닿음' = 그쪽으로 더 이어지지만 흔적이 없는 땅\n" +
        $"[범례] | 목: 벽 사이 1~{GapMax}칸 좁은 곳(자연 벽 포함)을 스크립트가 막은 칸. 구역 줄의 '목 N칸→' = 그 목 너머 구역";

    /// <summary>The zone that is always the base (map version 3): the base point's zone of the enclosure, the core room, WideTiles at most; null: none.</summary>
    public static AreaZone AlwaysBase(AreaMap m)
    {
        var z = m?.Encl != null ? m.Base : null;
        return z != null && z.OwnArea <= WideTiles ? z : null;
    }

    // the map part of the prompt: legend, coarse grid, zones
    public static string MapText(AreaMap m)
    {
        var a = m.Input;
        var sb = new StringBuilder();
        sb.Append(Legend).Append('\n');
        if (m.GapsOn) sb.Append(GapLegend).Append('\n');
        if (m.Encl != null) sb.Append(EncloseLegend).Append('\n');
        sb.Append($"[거친 격자 {Cell}×{Cell}칸=1글자, 맨 윗줄 y={a.loY + a.n - 1}..{a.loY + a.n - Cell}, 왼쪽 x={a.loX}..{a.loX + Cell - 1}, 한 글자 오른쪽 x+{Cell}, 한 줄 아래 y-{Cell}]\n");
        foreach (var r in Grid(m)) sb.Append(r).Append('\n');
        sb.Append($"[구역] 스캔 시작 위치 ({a.baseX},{a.baseY})").Append(a.hasCore ? $" · 코어 ({a.coreX},{a.coreY})" : "").Append(a.hasHost ? $" · 호스트 ({a.hostX},{a.hostY})" : "").Append('\n');
        var always = AlwaysBase(m);
        if (always != null) sb.Append($"[기지점 구역] {always.id}는 스캔 시작 위치가 든 방이라 늘 기지다(스크립트가 넣음). base에는 그 밖에 기지에 드는 구역만 고른다.").Append('\n');
        foreach (var z in Named(m)) sb.Append(ZoneLine(m, z)).Append('\n');
        if (m.Unnamed > 0) sb.Append($"(그 밖에 이름 없는 구역 {m.Unnamed}개 *)\n");
        return sb.ToString();
    }

    // the judge's instructions (설계 7장 판단 프롬프트 초안; S3 judge-brief.md keeps the same words)
    public static string Brief(int n, IList<string> hostNotes)
    {
        string notes = hostNotes == null || hostNotes.Count == 0 ? "없음" : string.Join(" / ", hostNotes);
        // 기지범위 v2 (rev 5, design-v2.md 6장, 사용자 원칙 '사실만, 끄는 말 없음'): @ is the scan's start; an empty base is an answer
        int r = (n - 1) / 2;
        return
            "너는 Core Keeper 월드에서 호스트(사람 플레이어)가 쌓은 기지가 있으면 그 범위를 정한다.\n" +
            $"아래 지도는 스캔 시작 위치(@) 둘레 {n}×{n}칸이다(반경 {r}칸{(r >= AreaMaxR ? ", 가장 큰 창" : "")}). 스크립트가 벽과 문으로 나뉜 공간마다 구역 이름(A, B, …)을 붙였다.\n" +
            "- 호스트는 기지를 흙·돌 블록으로 두르는 일이 많다. 그 벽은 자연 벽과 구별되지 않는다(#).\n" +
            "- 기지는 보통 벽으로 둘러싸이고, 뚫린 곳은 문으로 막는다.\n" +
            "- 자연 생성 구조물(유적 등)의 물건은 '장면물체'로, 구조물 벽은 S로 적었다. 장면물체·구조물 벽만 있는 구역은 보통 기지가 아니다. 단, 놓은 물건·깐 바닥이 같이 있으면 호스트가 유적 안에 차린 기지다.\n" +
            "- @는 스캔을 시작한 위치다.\n" +
            "- 기지 가까이에서 일군 땅에 작물을 심은 공간(화분·밭)은 문이 없어도 호스트가 만든 밭이다. 기지에 넣는다. 일구지 않은 땅의 자연 식물은 '기타 물체'로 적었다.\n" +
            "- 구역을 고르면 그 구역 전체가 기지가 된다. '창 끝(더 이어짐)'은 창 밖으로 더 이어지는 구역, '아직 못 본 칸에 닿음'은 다 보지 못한 구역이다.\n" +
            "할 일: 호스트 기지에 드는 구역을 모두 고른다. 기지 안의 방·창고·밭·통로도 포함한다.\n" +
            "기지 바깥의 자연 동굴, 유적, 멀리 떨어진 곳은 넣지 않는다. 판단이 어려운 구역은 unsure에 넣는다.\n" +
            "기지로 볼 곳이 없으면 base를 빈 목록으로 둔다.\n" +
            $"호스트가 남긴 말: {notes}\n" +
            "답은 JSON 하나만: {\"base\":[\"A\",...],\"unsure\":[\"F\",...],\"why\":\"한두 문장\"} (구역 이름은 숫자라도 따옴표로: \"3\")\n";
    }

    // the whole prompt the judge gets (brief + map)
    public static string Prompt(AreaMap m, IList<string> hostNotes = null) => Brief(m.Input.n, hostNotes) + "\n" + MapText(m);

    // a stable hash of the input (late answers to a map that changed are dropped: S4): FNV-1a 64, hex
    public static string MapHash(AreaInput a)
    {
        ulong h = 14695981039346656037UL;
        void Add(string s) { foreach (char c in s ?? "") { h ^= c; h *= 1099511628211UL; } h ^= 0xff; h *= 1099511628211UL; }
        Add(a.baseId); Add(a.baseX + "," + a.baseY); Add(a.loX + "," + a.loY + "," + a.n);
        foreach (var r in a.rows) Add(r);
        var keys = new List<string>(a.tilesets.Keys); keys.Sort(StringComparer.Ordinal);
        foreach (var k in keys) { Add(k); Add(a.tilesets[k]); }
        foreach (var o in a.objects) { Add(o.id); Add(o.kind); Add(o.scene ? "s" : "-"); Add(o.claimed ? "c" : "-"); foreach (var t in o.tiles) Add(t.x + "," + t.y); }
        foreach (var s in a.scenes) Add(s.name + "@" + s.x + "," + s.y);
        if (a.placedWalls.Count > 0)   // 가상 벽 검수 중요 1: they change the gaps (an input with none hashes as before)
        {
            var pl = new List<(int x, int y)>(a.placedWalls); pl.Sort((p, q) => p.y != q.y ? p.y.CompareTo(q.y) : p.x.CompareTo(q.x));
            Add("placed"); foreach (var t in pl) Add(t.x + "," + t.y);
        }
        if (a.pinned.Count > 0)   // the dug tiles change the size rules (an input with none hashes as before)
        {
            var pn = new List<(int x, int y)>(a.pinned); pn.Sort((p, q) => p.y != q.y ? p.y.CompareTo(q.y) : p.x.CompareTo(q.x));
            Add("pinned"); foreach (var t in pn) Add(t.x + "," + t.y);
        }
        return h.ToString("x16", CultureInfo.InvariantCulture);
    }
}
