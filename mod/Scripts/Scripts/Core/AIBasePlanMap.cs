// AIBasePlanMap — 기지 설계 ①단계 B3 (설계 2026-11-15-기지설계-1단계 design.md 3.2 · 3.3, 9장 B3 줄): the base-design judge's map.
// Unity-free: core-tests BASEPLANMAP. Nothing in the mod calls this yet (B7 / B8 wire it; no behaviour changes in B3).
//   BasePlanInput  what the map is made of: the S2 area-input v1 (AreaInput: '#' 'B' 'S' 'f' '.' '=' '~' '^' 'D' 'O' 'N' '?'), the
//                  game's overlay per tile that area-input v1 does not carry (rail, tilled, crop, not hoeable, the ground's tileset —
//                  B8's reader fills it; none: those marks are not drawn), the S4 range (inside), the tiles the AI dug, the wall rule
//                  of B4 (KeepWall: a natural-material wall not to dig → 'H'), the widen signal, the plan before, the fact lines
//   BasePlanGrid   the design marks of every tile of the area window, and the window shown:
//                  - the range's box + 6 tiles, at most 64×64; no range: the base point's zone box + 6; no zone either: ±20
//                  - a range over 64: 64×64 round the base point + the widen band (the farm zones' box + 12 for the farm signal, the
//                    zone of the slot's kind + 12 for a slot signal), the plan's other zones as summary lines (설계 3.2 고침 2 G5)
//   Marks (설계 3.2): the area codes as they are ('B' 'S' 'f' '=' '~' '^' 'D' 'N' '?'), and
//                  ','  ground the hoe cannot till   'r' rail   'd' tilled ground   'p' a crop on tilled ground   'g' a tile the AI dug
//                  'W' station  'C' chest  'K' cooking pot  'T' light  'N' a spawn pad, the respawn point (B6)  '*' any other object
//                  'x' an open tile outside the range
//                  '1'…'9', 'a'… a natural-material wall that may be dug, by its tileset (the legend names those in the window)
//                  'H' a wall not to dig (B4's rule: the one layer to the outside; a '#' whose tileset is not known)
//                  'U' a wall a person may have placed (B4's evidence 2–6, not on the rim): dug when the digs item keeps user_walls on (B7)
//   MapText / Facts / Brief / Prompt   the judge's text: the legend, the rows (y in front of each row, the x's last digit above), the
//                  fact lines (30 at most), the game's facts and the answer shape. 3판 (2026-11-22 기지-설계-3판.md 3절, 사용자 결정
//                  "프롬프트에 금지 규칙같은건 전부 빼고 … 배치할 때 필요한 정보만 준다"): information only (no must / must-not lines, no
//                  design principles) — the purpose, how to read the map, [상황] (a signal or the host's '설계 다시' only), [게임 사실],
//                  [답 형식] (zones · rows · slots · digs · moves · keep), [사실], the map, [공간 표] (AIBasePlanSpace)
//   Turn2Text      3판 2.2: turn 2's words after the turn-1 text — the turn-1 answer laid on the map ([결과 지도]), what was laid and
//                  cut ([적용 결과]), the warnings with whose they are ([경고]), the turn-1 answer, and how to answer
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class PlanTile
{
    public bool Rail, Tilled, Crop, NoHoe;
    public string Ground = "";   // the ground layer's tileset (Dirt, Stone, …): the farm zones' ground line
}

public sealed class ChestStockFact
{
    public int X, Y, Total, AgeSec;
    public bool Opened, EmptyMovable60s;
    public string Group = "", Label = "";
    public readonly List<(string item, int count)> TopItems = new List<(string item, int count)>();
    public readonly Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);
}

public sealed class DeviceFact
{
    public int X, Y;
    public string Id = "", Category = "", Detail = "";
    public PowerRole PowerRole = PowerRole.Unknown;
    public bool WalkablePower, Active;
}

public sealed class BasePlanInput
{
    public AreaInput Area;
    public readonly Dictionary<(int x, int y), PlanTile> Tiles = new Dictionary<(int x, int y), PlanTile>();
    public HashSet<(int x, int y)> Range;                                       // S4 inside; null: no range
    public readonly HashSet<(int x, int y)> Dug = new HashSet<(int x, int y)>(); // the AI dug these (digs' dug + S4 add_tiles of dig:)
    public Func<int, int, bool> KeepWall;                                       // B4: a natural wall not to dig; null: AIBaseDigRules.KeepWall on DigFacts (검수 K2)
    public Func<int, int, bool> UserWall;                                       // B7: of those, a person's wall (dug with user_walls on) → 'U'; null: B4's rule when KeepWall is null too, else none
    public int CraftableCatalog = -1;                                           // S2's recipe catalogue size (dump craftable_catalog; 0 or -1: not read → every object is unsure, 재검수 G9)
    public BaseDigFacts DigFacts;                                               // B4's facts (the ledger, wall data …); null or one missing: no wall may be dug
    public string Signal = "";                                                  // "" | "farm" | "slot:<key>" (key: station1x1, chest1x1 …)
    public bool NoDig;                                                          // B8a (HEAD 결정 5): baseplan-dig.off — the judge is told it cannot dig, its digs are not taken
    public BasePlanRecord Previous;                                             // the plan before (a widen judgement), or null
    // 3판 2.3 (K1 · S10): the main base's own judgement (not the test command, not Only) — the facility facts (ToPlace · 시설 수요 · 기지
    // 밖 AI 시설) and the base point's access line; no code-made layout any more (the Starter placing is gone)
    public bool ForMainBase;
    // 사용자 결정 2026-11-22 "초반에는 확장 없이 설계하게 하자": the main base's first design (AIBasePlanFlow.FirstDesign: no design before at
    // its point, no widening signal) — it is asked and taken with the open tiles only: no digs in [답 형식], its digs not taken (turn 2 too); a wall
    // under a zone or row is cut as it is (the cut warning, turn 2). The designs after it (a widening signal) dig as before
    public bool FirstDesign;
    public bool Redesign;                                                      // the host requested a fresh layout at the same base point ([상황])
    public bool MembersJoined;                                                 // designed again: the design before was made before any member joined and a member's station has no slot ([상황])
    public int Members;
    public int MembersComing;                                                   // the members the mod runs (0: not given) — told when none joined yet
    public readonly List<string> HostNotes = new List<string>();
    public readonly List<(string item, int w, int h)> ToPlace = new List<(string item, int w, int h)>();   // stations to place later (bag, chests, recipes)
    public readonly List<string> FacilityDemand = new List<string>();
    public readonly List<string> TemporaryFacilities = new List<string>();
    public readonly List<string> FarmLines = new List<string>();                // the farm plan's total and the grounds per crop (B10 makes them)
    public readonly Dictionary<(int x, int y), string> PlacedBy = new Dictionary<(int x, int y), string>(); // an object's tile → the AI member who placed it
    // ②단계 N3: the move switch (baseplan-move.off; 3판 2.5: baseplan-near.off is gone with the near fill), the placed-object ledger
    // (null with the move switch off or not read), what the game read of each object, the time now
    public bool Move;
    public int MaxMoveObjects = AIBasePlanMove.MaxObjects;
    public bool OfflineAllMoves;
    public AIPlacedObjects Ledger;
    public readonly Dictionary<(int x, int y), PlanObjectFact> ObjFacts = new Dictionary<(int x, int y), PlanObjectFact>();
    public long Now;
    // Rich chest/power/device facts (kept out of InputHash so volatile chest counts never churn judge retries)
    public readonly List<ChestStockFact> ChestStocks = new List<ChestStockFact>();
    public readonly Dictionary<string, PowerRole> PowerRoles = new Dictionary<string, PowerRole>(StringComparer.OrdinalIgnoreCase);
    public readonly List<DeviceFact> Devices = new List<DeviceFact>();
    public readonly HashSet<(int x, int y)> Wires = new HashSet<(int x, int y)>();
    public readonly HashSet<(int x, int y)> AncientWires = new HashSet<(int x, int y)>();
    public readonly HashSet<(int x, int y)> WalkablePowerTiles = new HashSet<(int x, int y)>();
    public readonly List<string> PreviousIssues = new List<string>();
    public bool TwoLineRuler;
    public bool RichFacts;
    // 검수 G4 (B7, after the S4 merge): the one rail rule — the overlay's rail (PlanTile.Rail) or the area-input's rails (S4 C2,
    // AreaInput.rails); the map's 'r', the slot rule 5, the farm rule 4 and the dig rules all read this
    public bool Rail(int x, int y) => Tiles.TryGetValue((x, y), out var t) && t.Rail || Area != null && Area.rails.Contains((x, y));
    public PowerRole PowerRoleOf(string item) => !string.IsNullOrEmpty(item) && PowerRoles.TryGetValue(item, out var role) ? role : AIFacilityRules.PowerRoleByName(item);
}

public sealed class BasePlanGrid
{
    public BasePlanInput In;
    public AreaInput A => In.Area;
    public char[] Sym;
    public (int x0, int y0, int x1, int y1) Main;
    public bool HasBand; public (int x0, int y0, int x1, int y1) Band;
    public string BandWhy = "";
    public readonly SortedDictionary<char, string> Legend = new SortedDictionary<char, string>();   // material mark → tileset, those in the window
    public readonly Dictionary<(int x, int y), AreaObject> ObjAt = new Dictionary<(int x, int y), AreaObject>();
    public readonly HashSet<(int x, int y)> Doors = new HashSet<(int x, int y)>();   // every door in the window, whoever hung it: all are passed
    public readonly List<string> Summary = new List<string>();   // the plan's zones outside the window shown
    public readonly List<string> Warnings = new List<string>();  // 재검수 G8: what the map could not draw as asked (Check copies them)
    public int Idx(int x, int y) => (y - A.loY) * A.n + (x - A.loX);
    public char At(int x, int y) => A.In(x, y) ? Sym[Idx(x, y)] : '\0';
    public static bool InRect((int x0, int y0, int x1, int y1) r, int x, int y) => x >= r.x0 && x <= r.x1 && y >= r.y0 && y <= r.y1;
    public bool InPlan(int x, int y) => A.In(x, y) && (InRect(Main, x, y) || HasBand && InRect(Band, x, y));
    public bool InRange(int x, int y) => In.Range == null || In.Range.Contains((x, y));
    public bool HasPowerTile(int x, int y) =>
        In.Wires.Contains((x, y)) || In.AncientWires.Contains((x, y)) || In.WalkablePowerTiles.Contains((x, y));

    // Unified walkability check shared by AIBasePlanSpace, AIBasePlanRules, AIBasePlanMove, and AIBasePlanTools:
    // floor/ground, rail, spawn pads, doors, lights, WayPoint, walkable lowered power sources, and wires.
    public bool Walkable(int x, int y, bool allowOutsideOpen = false)
        => A != null && A.In(x, y) && WalkableChar(At(x, y), x, y, allowOutsideOpen);

    public bool WalkableChar(char c, int x, int y, bool allowOutsideOpen = false)
    {
        if (c == '\0') return false;
        if (".,dpg=rNTD".IndexOf(c) >= 0) return true;
        if (c == '*' || c == 'W' || c == 'x' && allowOutsideOpen && A.At(x, y) == 'O')
        {
            var t = (x, y);
            if (ObjAt.TryGetValue(t, out var o))
            {
                if (o.id == "WayPoint" || AIFacilityRules.WalkablePowerByName(o.id)) return true;
                if (o.kind == "core" || o.kind == "statue" || o.kind == "chest" || o.tiles.Count > 1) return false;
                // An underground wire can share coordinates with a solid object above it.
                return In.WalkablePowerTiles.Contains(t) && !In.Wires.Contains(t) && !In.AncientWires.Contains(t);
            }
            return HasPowerTile(x, y);
        }
        if (allowOutsideOpen && c == 'x') { char raw = A.At(x, y); return raw == '.' || raw == '='; }
        return false;
    }
}

public static class PlanHostNotes
{
    public const int MaxCount = 6, MaxChars = 600;

    public static string Display(IList<string> raw)
    {
        if (raw == null || raw.Count == 0) return "없음";
        var notes = new List<string>(); int chars = 0;
        for (int i = raw.Count - 1; i >= 0 && notes.Count < MaxCount; i--)
        {
            string n = raw[i] ?? "";
            int nLen = CodePoints(n);
            if (chars + nLen > MaxChars)
            {
                n = TakeCodePoints(n, Math.Max(0, MaxChars - chars));
                nLen = CodePoints(n);
            }
            if (n == "") break;
            notes.Insert(0, n); chars += nLen;
        }
        return notes.Count == 0 ? "없음" : string.Join(" / ", notes);
    }

    static int CodePoints(string s)
    {
        int n = 0;
        for (int i = 0; i < s.Length; i++)
        {
            n++;
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
        }
        return n;
    }

    static string TakeCodePoints(string s, int max)
    {
        if (max <= 0 || string.IsNullOrEmpty(s)) return "";
        int cp = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (cp == max) return s.Substring(0, i);
            cp++;
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
        }
        return s;
    }
}

public static class AIBasePlanMap
{
    // PromptRev 2 (B7): the digs item's user_walls, the 'U' mark (a person's wall) and H narrowed to the one layer / an unknown material
    // PromptRev 3 (②단계 N3, 확인5): the near and move lines — one rev; which switches were on goes into the input hash (both off: the
    // words of rev 2 byte for byte, only the record's prompt_rev is 3)
    // PromptRev 4 (3판 3절): information only — [게임 사실] · [답 형식] with rows · [공간 표]; no instruction lines (Q1 · Q2 · Q3 · Q5, the
    // four zones a must, store 20 tiles, T2 · T4)
    public const int MaxWindow = 64, Margin = 6, BandMargin = 12, NoZoneR = 20, PromptRev = 4;
    // fixed marks of the commonest natural walls (설계 3.2: 1 Dirt · 2 Clay · 3 Stone · 4 Sand …); the others take the next marks
    static readonly string[] FixedMaterials = { "Dirt", "Clay", "Stone", "Sand", "Turf", "Meadow", "Nature", "Mold", "Desert" };
    const string MorePool = "abceijklmnoqstuvwyz";   // never d f g p r x (other marks) nor a capital
    public const string Objects = "WCKT*";

    public static bool IsMaterial(char c) => c >= '1' && c <= '9' || MorePool.IndexOf(c) >= 0;
    public static bool IsWall(char c) => c == '#' || c == 'H' || c == 'U' || c == 'B' || c == 'S' || c == 'f' || IsMaterial(c);
    public static bool IsObject(char c) => Objects.IndexOf(c) >= 0;
    // ground the farm and the slots may use (3.4 4 · 5)
    public static bool IsGround(char c) => c == '.' || c == ',' || c == 'g';

    // 0 an object that closes its tile, 1 a spawn pad / the respawn point ('N'), 2 the WayPoint (S2: kind object over the 3×3 pads,
    // walked on); a lower rank wins the tile
    static int WalkOnRank(AreaObject o) => o.kind == "core" || o.kind == "statue" ? -1 :
        o.kind == "spawnpad" || o.kind == "respawn" ? 1 : o.id == "WayPoint" ? 2 :
        AIFacilityRules.WalkablePowerByName(o.id) ? 3 : 0;

    public static BasePlanGrid Build(BasePlanInput input)
    {
        var a = input.Area;
        var g = new BasePlanGrid { In = input, Sym = new char[a.n * a.n] };
        foreach (var o in a.objects)
            foreach (var t in o.tiles)
            {
                if (!a.In(t.x, t.y)) continue;
                if (o.kind == "door" || o.kind == "owndoor") g.Doors.Add(t);
                // 검수 좋음 1: whatever the objects' order, a tile's object is the one that closes it most: any other object beats
                // the walk-on ones (spawn pad, respawn point, the WayPoint over them), a pad beats the WayPoint; so 'N' is drawn
                // only where every object is walked on, and a chest on a pad is a chest
                else if (!g.ObjAt.TryGetValue(t, out var had) || WalkOnRank(o) <= WalkOnRank(had)) g.ObjAt[t] = o;
            }
        Window(g);
        // the material marks: fixed ones, then the window's other natural tilesets in name order
        var others = new SortedSet<string>(StringComparer.Ordinal);
        for (int y = a.loY; y < a.loY + a.n; y++)
            for (int x = a.loX; x < a.loX + a.n; x++)
                if (a.At(x, y) == '#' && g.InPlan(x, y)) { string ts = a.Tileset(x, y); if (ts != "" && Array.IndexOf(FixedMaterials, ts) < 0) others.Add(ts); }
        var marks = new Dictionary<string, char>(StringComparer.Ordinal);
        for (int i = 0; i < FixedMaterials.Length; i++) marks[FixedMaterials[i]] = (char)('1' + i);
        int k = 0; foreach (var ts in others) if (k < MorePool.Length) marks[ts] = MorePool[k++];
        // 검수 K2: no KeepWall given → B4's rule on this input. 재검수 G8: the dig facts missing (or one of them) → every natural wall
        // is H even with a KeepWall given (the check digs nothing then: the map must not offer digging), and a warning says why
        Func<int, int, bool> keep, user;
        var facts = input.DigFacts;
        if (facts == null || !facts.Ready)
        {
            keep = (x, y) => true; user = (x, y) => false;
            g.Warnings.Add((facts == null ? "캐기 사실 없음" : facts.MissingText) + " — 지도의 자연 벽을 모두 H로 그림(캘 곳 없음)");
        }
        else
        {
            var rule = input.KeepWall == null || input.UserWall == null ? AIBaseDigRules.Context(input, facts) : null;
            keep = input.KeepWall ?? AIBaseDigRules.KeepWall(rule);
            // B7: a person's wall drawn 'U' (B4's rule only when the keep rule is B4's too: a KeepWall given alone draws no U)
            user = input.UserWall ?? (input.KeepWall == null ? AIBaseDigRules.UserWall(rule) : (x, y) => false);
        }
        for (int y = a.loY; y < a.loY + a.n; y++)
            for (int x = a.loX; x < a.loX + a.n; x++)
            {
                char s = Mark(g, x, y, marks, keep, user);
                g.Sym[g.Idx(x, y)] = s;
                if (IsMaterial(s) && g.InPlan(x, y) && !g.Legend.ContainsKey(s)) g.Legend[s] = a.Tileset(x, y);
            }
        Summary(g);
        return g;
    }

    static char Mark(BasePlanGrid g, int x, int y, Dictionary<string, char> marks, Func<int, int, bool> keep, Func<int, int, bool> user)
    {
        var a = g.A; var input = g.In;
        char c = a.At(x, y);
        input.Tiles.TryGetValue((x, y), out var t);
        if ((c == '.' || c == '=') && g.HasPowerTile(x, y))
            c = 'O';
        char s;
        switch (c)
        {
            case '?': return '?';
            case '#':
                if (keep(x, y)) return user(x, y) ? 'U' : 'H';
                return marks.TryGetValue(a.Tileset(x, y), out char m) ? m : 'H';
            case 'B': case 'S': case 'f': case 'D': return c;
            case 'O':
                g.ObjAt.TryGetValue((x, y), out var o);
                string kind = o?.kind ?? "object";
                // B6 (S2 덤프): a spawn pad and the respawn point are 'N' as the legend says (walked on; no slot, no farm on them) —
                // the S2 base point stands on the respawn point in the middle of 8 spawn pads
                s = kind == "station" ? 'W' : kind == "chest" ? 'C' : kind == "pot" ? 'K' : kind == "light" ? 'T' : kind == "spawnpad" || kind == "respawn" ? 'N' : '*';
                if (kind == "plant" && t != null && t.Crop) s = 'p';   // B8b: a crop on tilled ground (the game's overlay: a plant, not a planter)
                break;
            case '=': s = input.Rail(x, y) ? 'r' : '='; break;
            case '.':
                s = t != null && t.Crop ? 'p' : t != null && t.Tilled ? 'd' : input.Dug.Contains((x, y)) ? 'g' : t != null && t.NoHoe ? ',' : '.';
                break;
            default: s = c; break;   // '~' '^' 'N'
        }
        if (input.Range != null && !input.Range.Contains((x, y)) && !input.Dug.Contains((x, y))) return 'x';
        return s;
    }

    /// <summary>B8b: the window the map shows for this input (main, and the band when there is one) — the game reads the overlay there.</summary>
    public static List<(int x0, int y0, int x1, int y1)> WindowBoxes(BasePlanInput input)
    {
        var l = new List<(int x0, int y0, int x1, int y1)>();
        if (input?.Area == null || input.Area.n <= 0) return l;
        var g = new BasePlanGrid { In = input };
        Window(g);
        l.Add(g.Main);
        if (g.HasBand) l.Add(g.Band);
        return l;
    }

    // the window shown (설계 3.2)
    static void Window(BasePlanGrid g)
    {
        var a = g.A; var input = g.In;
        (int x0, int y0, int x1, int y1) box; bool has;
        if (input.Range != null && input.Range.Count > 0) { box = Box(input.Range); has = true; }
        else
        {
            var m = AIBaseAreaMap.Build(a);
            var bz = m?.Base;
            has = bz != null;
            box = has ? (bz.x0, bz.y0, bz.x1, bz.y1) : (a.baseX, a.baseY, a.baseX, a.baseY);
            if (!has) { g.Main = Clip(a, (a.baseX - NoZoneR, a.baseY - NoZoneR, a.baseX + NoZoneR, a.baseY + NoZoneR)); return; }
        }
        var w = (box.x0 - Margin, box.y0 - Margin, box.x1 + Margin, box.y1 + Margin);
        if (w.Item3 - w.Item1 + 1 <= MaxWindow && w.Item4 - w.Item2 + 1 <= MaxWindow) { g.Main = Clip(a, w); return; }
        // over 64: 64×64 round the base point, and the band the widen signal looks at
        int h = MaxWindow / 2;
        g.Main = Clip(a, (a.baseX - h, a.baseY - h, a.baseX + h - 1, a.baseY + h - 1));
        var prev = input.Previous;
        if (prev == null || string.IsNullOrEmpty(input.Signal)) return;
        string kind = input.Signal == "farm" ? "farm" : input.Signal.StartsWith("slot:", StringComparison.Ordinal) ? (input.Signal.Contains("chest") ? "store" : "craft") : "";
        bool any = false; (int x0, int y0, int x1, int y1) zb = (0, 0, 0, 0);
        foreach (var z in prev.Zones)
        {
            if (z.Kind != kind) continue;
            foreach (var r in z.Rects) { zb = any ? (Math.Min(zb.x0, r.x1), Math.Min(zb.y0, r.y1), Math.Max(zb.x1, r.x2), Math.Max(zb.y1, r.y2)) : (r.x1, r.y1, r.x2, r.y2); any = true; }
        }
        if (!any) return;
        var band = (zb.x0 - BandMargin, zb.y0 - BandMargin, zb.x1 + BandMargin, zb.y1 + BandMargin);
        // at most 64 a side, round the zones' middle
        int cx = (zb.x0 + zb.x1) / 2, cy = (zb.y0 + zb.y1) / 2;
        if (band.Item3 - band.Item1 + 1 > MaxWindow) { band.Item1 = cx - h; band.Item3 = cx + h - 1; }
        if (band.Item4 - band.Item2 + 1 > MaxWindow) { band.Item2 = cy - h; band.Item4 = cy + h - 1; }
        var bc = Clip(a, band);
        if (bc.x0 > bc.x1 || bc.y0 > bc.y1 || bc.x0 >= g.Main.x0 && bc.x1 <= g.Main.x1 && bc.y0 >= g.Main.y0 && bc.y1 <= g.Main.y1) return;   // inside the main window already
        g.HasBand = true; g.Band = bc; g.BandWhy = kind == "farm" ? "밭 구역 둘레(밭을 넓힐 쪽)" : $"{(kind == "store" ? "상자" : "제작")} 구역 둘레(자리를 넓힐 쪽)";
    }

    static void Summary(BasePlanGrid g)
    {
        var prev = g.In.Previous;
        if (prev == null) return;
        foreach (var z in prev.Zones)
        {
            bool shown = true;
            foreach (var r in z.Rects)
                for (int x = r.x1; x <= r.x2 && shown; x++)
                    for (int y = r.y1; y <= r.y2 && shown; y++)
                        if (!g.InPlan(x, y)) shown = false;
            if (shown) continue;
            g.Summary.Add($"{z.Id}({z.Kind}) {Rects(z.Rects)} — 창 밖에 걸침, 앞 설계 그대로");
        }
    }

    public static (int x0, int y0, int x1, int y1) Box(IEnumerable<(int x, int y)> tiles)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (var t in tiles) { if (t.x < x0) x0 = t.x; if (t.y < y0) y0 = t.y; if (t.x > x1) x1 = t.x; if (t.y > y1) y1 = t.y; }
        return (x0, y0, x1, y1);
    }
    static (int x0, int y0, int x1, int y1) Clip(AreaInput a, (int x0, int y0, int x1, int y1) r) =>
        (Math.Max(r.x0, a.loX), Math.Max(r.y0, a.loY), Math.Min(r.x1, a.loX + a.n - 1), Math.Min(r.y1, a.loY + a.n - 1));

    // ------------------------------------------------------------------ text

    public const string LegendH = "H 캐지 않는 벽(지도 끝·안 본 곳 옆 한 겹·바깥 바닥·물건 옆·재료 모름)";   // 기지 넓히기 1차 X6 (plan-6 3.2-2)
    public const string RimOld = "바깥 열린 칸·?·지도 끝과 맞닿지 않게 바깥 한 겹은 남긴다", RimNew = "?·지도 끝, 기지 밖 바닥·물건·밭과 맞닿지 않게 한 겹은 남긴다. 바깥 동굴·빈 통로와 맞닿은 벽은 캐도 된다 — 다 캔 뒤 넓힌 범위 둘레를 막는다";
    public static readonly string LegendText =
        "[범례] . 땅  , 괭이로 못 일구는 땅  d 일군 땅  p 작물 있는 일군 땅  g AI가 캔 칸(땅)  = 깐 바닥  r 레일  ~ 물  ^ 용암·구덩이  D 문  N 스폰 받침·보호 칸\n" +
        "[범례] W 시설(작업대 등)  C 상자  K 솥  T 조명  * 그 밖의 물체  x 기지 범위 밖 칸  ? 로드 안 됨\n" +
        "[범례] 벽: 숫자·소문자 = 캐도 되는 자연 재료 벽(아래 재료 줄)  U 사람이 놓았을 수 있는 벽  B 만든 벽(사람 벽)  H 캐지 않는 벽(바깥 한 겹·재료 모름)  S 구조물 벽  f 울타리";

    public static string Rows(BasePlanGrid g, (int x0, int y0, int x1, int y1) r)
        => Rows(g, r, false);

    public static string RowsTwoLine(BasePlanGrid g, (int x0, int y0, int x1, int y1) r)
        => Rows(g, r, true);

    public static string Rows(BasePlanGrid g, (int x0, int y0, int x1, int y1) r, bool twoLineRuler)
    {
        var sb = new StringBuilder();
        if (twoLineRuler)
        {
            sb.Append("      ");
            for (int x = r.x0; x <= r.x1; x++)
            {
                int ax = Math.Abs(x);
                if (ax >= 10) sb.Append((char)('0' + (ax / 10) % 10));
                else sb.Append(x < 0 ? '-' : ' ');
            }
            sb.Append('\n');
        }
        sb.Append("      ");
        for (int x = r.x0; x <= r.x1; x++) sb.Append((char)('0' + Math.Abs(x) % 10));
        sb.Append('\n');
        for (int y = r.y1; y >= r.y0; y--)
        {
            sb.Append(y.ToString(CultureInfo.InvariantCulture).PadLeft(5)).Append(' ');
            for (int x = r.x0; x <= r.x1; x++) sb.Append(g.At(x, y));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    public static string MapText(BasePlanGrid g) => MapText(g, g?.In?.TwoLineRuler == true);

    public static string MapText(BasePlanGrid g, bool twoLineRuler)
    {
        var sb = new StringBuilder();
        string legend = AIBaseWiden.SealFlow ? LegendText.Replace("H 캐지 않는 벽(바깥 한 겹·재료 모름)", LegendH) : LegendText;   // 기지 넓히기 1차 X6 (plan-6 3.2-2)
        if (g.In?.FirstDesign == true) legend = legend.Replace("캐도 되는 자연 재료 벽", "자연 재료 벽");   // 사용자 결정 2026-11-22: the first design digs nothing
        sb.Append(legend).Append('\n');
        if (g.Legend.Count > 0)
        {
            var l = new List<string>(); foreach (var kv in g.Legend) l.Add($"{kv.Key} {kv.Value}");
            sb.Append("[재료 벽] ").Append(string.Join(" · ", l)).Append('\n');
        }
        string ground = FarmGround(g);
        if (ground != "") sb.Append(ground).Append('\n');
        var m = g.Main;
        string rulerHint = twoLineRuler
            ? "윗줄이 큰 y, 줄 앞 숫자 = y, 맨 위 두 줄 = x의 십의 자리(-는 -9..-1)·일의 자리"
            : "윗줄이 큰 y, 줄 앞 숫자 = y, 맨 윗줄 숫자 = x의 끝자리";
        sb.Append($"[지도] x={m.x0}..{m.x1}, y={m.y0}..{m.y1} ({rulerHint})\n");
        sb.Append(Rows(g, m, twoLineRuler));
        if (g.HasBand)
        {
            var b = g.Band;
            sb.Append($"[넓힐 쪽 띠] {g.BandWhy}: x={b.x0}..{b.x1}, y={b.y0}..{b.y1}\n");
            sb.Append(Rows(g, b, twoLineRuler));
        }
        if (g.Summary.Count > 0) { sb.Append("[구역 요약]\n"); foreach (var s in g.Summary) sb.Append(s).Append('\n'); }
        return sb.ToString();
    }

    // "밭 구역 바닥: Dirt 40, Stone 12" — the plan's farm zones (before), from the overlay's ground tilesets
    static string FarmGround(BasePlanGrid g)
    {
        var prev = g.In.Previous;
        if (prev == null) return "";
        var count = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var z in prev.Zones)
        {
            if (z.Kind != "farm") continue;
            foreach (var r in z.Rects)
                for (int x = r.x1; x <= r.x2; x++)
                    for (int y = r.y1; y <= r.y2; y++)
                        if (g.In.Tiles.TryGetValue((x, y), out var t) && t.Ground != "" && ".,dpg".IndexOf(g.At(x, y)) >= 0) count[t.Ground] = (count.TryGetValue(t.Ground, out int n) ? n : 0) + 1;
        }
        if (count.Count == 0) return "";
        var l = new List<KeyValuePair<string, int>>(count);
        l.Sort((p, q) => p.Value != q.Value ? q.Value.CompareTo(p.Value) : string.CompareOrdinal(p.Key, q.Key));
        return "밭 구역 바닥: " + string.Join(", ", l.ConvertAll(p => $"{p.Key} {p.Value}"));
    }

    public const string MembersJoinedLine = "[상황] 멤버가 들어오기 전에 만든 설계다. 들어온 멤버의 시설에 맞는 자리가 없어 다시 설계한다. 이미 놓인 시설은 [사실]의 앞 설계 자리 그대로 둔다.\n";
    // the members line: joined now, or none joined yet with the members coming
    public static string MembersText(BasePlanInput input) => input.Members == 0 && input.MembersComing > 0 ? $" · 멤버 접속 전(곧 들어올 멤버 {input.MembersComing}명)" : $" · 멤버 {input.Members}명";
    public const string MembersLater = "멤버 접속 전 설계: 나중 멤버가 가져올 작업대류·상자를 위해 아무 작업대나 받는 자리 4개와 상자 자리 2개를 남겨 줘";

    // the fact lines
    public static List<string> Facts(BasePlanGrid g)
    {
        var a = g.A; var input = g.In;
        var l = new List<string>();
        l.Add($"기지 지점 ({a.baseX},{a.baseY})" + (a.hasCore ? $" · 코어 ({a.coreX},{a.coreY})" : "") + (a.hasHost ? $" · 호스트 ({a.hostX},{a.hostY})" : "") + MembersText(input));
        if (input.Members == 0 && input.MembersComing > 0) l.Add(MembersLater);
        if (input.FacilityDemand.Count > 0) l.Add("시설 수요: " + string.Join(" · ", input.FacilityDemand));
        if (input.TemporaryFacilities.Count > 0) l.Add("기지 밖 AI 시설(현장 사용·회수 판단용): " + string.Join(" · ", input.TemporaryFacilities));
        if (input.ForMainBase)
        {
            var routes = new AIBasePlanRules.Filler(g, g.Sym);
            var from = routes.Reach();
            var way = routes.Side(a.baseX, a.baseY);
            var core = a.hasCore ? routes.Side(a.coreX, a.coreY) : null;
            l.Add("기지 지점 둘레의 열린 접근: " + routes.AccessText(way, from) +
                (core == null ? "" : " · 코어 본체 둘레의 열린 접근: " + routes.AccessText(core, from)));
        }
        var doors = new List<string>();
        foreach (var d in Sorted(g.Doors)) if (g.InPlan(d.x, d.y)) doors.Add($"({d.x},{d.y}) 문");
        if (doors.Count > 0) l.Add("문: " + string.Join(", ", doors));
        var things = new List<string>();
        if (input.Move)
        {
            var objs = AIBasePlanMove.Objects(g);
            if (objs.Count > 0) { l.Add("지금 기지 안 물건(번호 — moves의 n):"); foreach (var m in objs) l.Add("  " + AIBasePlanMove.Line(m)); }
        }
        else
        foreach (var o in a.objects)
        {
            if (o.kind != "station" && o.kind != "chest" && o.kind != "pot" || o.tiles.Count == 0) continue;
            var b = Box(o.tiles);
            if (!g.InPlan(b.x0, b.y0) || !g.InRange(b.x0, b.y0)) continue;
            things.Add($"{o.id} ({b.x0},{b.y0}) {b.x1 - b.x0 + 1}×{b.y1 - b.y0 + 1}");
        }
        if (things.Count > 0) { l.Add("지금 기지 안 물건(옮기기 꺼짐 — 옮기지 않음):"); foreach (var t in things) l.Add("  " + t); }
        if (input.ToPlace.Count > 0) l.Add("앞으로 놓을 시설: " + string.Join(", ", input.ToPlace.ConvertAll(p => $"{p.item} {p.w}×{p.h}")));
        l.Add(NearFact);
        foreach (var f in input.FarmLines) l.Add(f);
        if (input.Previous != null && input.Previous.Zones.Count > 0)
            l.Add("앞 설계: " + string.Join(" · ", input.Previous.Zones.ConvertAll(z => $"{z.Id}({z.Kind}) {Rects(z.Rects)}")));
        if (input.Previous != null && input.Previous.Rows.Count > 0)
        {
            var openRows = new List<string>();
            var seenRows = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in input.Previous.Rows)
                foreach (var seg in OpenRowSegments(g, r))
                {
                    string rt = RowText(seg);
                    if (seenRows.Add(rt)) openRows.Add(rt);
                }
            if (openRows.Count > 0)
                l.Add("앞 설계 줄: " + string.Join(" · ", openRows));
        }
        if (!string.IsNullOrEmpty(input.Signal))
        {
            if (input.Signal == SignalNow.FirstFarmKey)
                l.Add("넓힐 까닭: 씨앗을 처음 심을 수 있는 밭이 아직 없음.");
            else if (input.Signal == "farm")
            {
                var ex = input.Previous?.Farm?.Expand;
                if (ex != null && ex.NeedTiles > 0)
                {
                    var ep = new List<string> { $"목표 {ex.NeedTiles.ToString(CultureInfo.InvariantCulture)}칸" };
                    if (ex.PreferGrounds.Count > 0) ep.Add("선호 바닥 " + string.Join(", ", ex.PreferGrounds));
                    if (!string.IsNullOrEmpty(ex.Why)) ep.Add(ex.Why);
                    l.Add("넓힐 까닭: 밭 확장 요청(" + string.Join(" · ", ep) + ")");
                }
                else l.Add("넓힐 까닭: 밭 계획 칸 수가 밭 구역 자리보다 큼");
            }
            else l.Add($"넓힐 까닭: {input.Signal.Substring(5)} 크기 자리가 남지 않음");
        }
        l.Add("호스트 말: " + PlanHostNotes.Display(input.HostNotes));
        return l;
    }

    // Extracts contiguous in-plan segments of a row that do not already hold an object.
    public static List<BasePlanRow> OpenRowSegments(BasePlanGrid g, BasePlanRow r)
    {
        var segs = new List<BasePlanRow>();
        if (g == null || r == null) return segs;
        var tiles = r.Tiles();
        int start = -1;
        for (int i = 0; i <= tiles.Count; i++)
        {
            bool open = i < tiles.Count && g.InPlan(tiles[i].x, tiles[i].y) && !IsObject(g.At(tiles[i].x, tiles[i].y));
            if (open)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                var first = tiles[start];
                var last = tiles[i - 1];
                segs.Add(new BasePlanRow { Zone = r.Zone, Kind = r.Kind, X0 = first.x, Y0 = first.y, X1 = last.x, Y1 = last.y, Front = r.Front });
                start = -1;
            }
        }
        return segs;
    }

    static List<(int x, int y)> Sorted(HashSet<(int x, int y)> s) { var l = new List<(int x, int y)>(s); l.Sort((p, q) => p.y != q.y ? q.y.CompareTo(p.y) : p.x.CompareTo(q.x)); return l; }
    public static string Rects(List<(int x1, int y1, int x2, int y2)> rs) => "[" + string.Join(",", rs.ConvertAll(r => $"[{r.x1},{r.y1},{r.x2},{r.y2}]")) + "]";

    public static string RowText(BasePlanRow r) => $"{r.Zone} {r.Kind} [{r.X0},{r.Y0}]→[{r.X1},{r.Y1}] front {r.Front}";

    // ②단계 N3 (2.4) · 3판 3.4: the facts line of what is used together (always)
    public const string NearFact = "같이 쓰는 것: 화로→광물 상자 · 솥→음식 상자 · 작업대→블록 상자(나무·흙) · 밭→음식 상자(씨앗)";

    // ------------------------------------------------------------------ 3판 3절: the turn-1 text (information only)

    public const string Intro =
        "AI 멤버들과 호스트가 같이 쓰는 본 기지를 설계한다.\n" +
        "아래 [지도]는 기지 범위 둘레를 위에서 본 글 지도다. 줄 앞 숫자가 그 줄의 y(위 줄이 큰 y, 북), 맨 윗줄 숫자는 x의 끝자리다. x는 [지도] 줄의 첫 x부터 한 칸에 1씩 센다(오른쪽이 큰 x, 동). " +
        "[공간 표]에 열린 공간(R)·벽면 줄(L)·밭 후보(F)의 월드 좌표가 있다.\n";

    /// <summary>3판 3.1-2: [상황] — one fact line when the judgement widens (a signal) or the host asked for a new design; "" else.</summary>
    public static string Situation(BasePlanGrid g)
    {
        if (!string.IsNullOrEmpty(g.In.Signal)) return "[상황] 앞 설계를 넓히는 판단이다. 까닭은 [사실]의 '넓힐 까닭' 줄에 있다.\n";
        if (g.In.MembersJoined) return MembersJoinedLine;
        if (g.In.Redesign) return "[상황] 호스트가 기지 설계를 다시 하라고 했다(설계 다시). 앞 설계는 [사실]에 있다.\n";
        return "";
    }

    /// <summary>3판 3.2: [게임 사실] — what the map cannot tell (each line a fact of the game or of the script).</summary>
    public static string GameFacts(BasePlanGrid g) => GameFacts(g, false);

    static string GameFacts(BasePlanGrid g, bool preview)
    {
        string rim = AIBaseWiden.SealFlow ? "?·지도 끝, 기지 밖 바닥·물건·밭과 맞닿은 한 겹" : "바깥 열린 칸·?·지도 끝과 맞닿은 한 겹";
        string dig = g.In.NoDig
            ? "- 이번에는 캐지 않는다(digs는 읽지 않는다).\n"
            : g.In.FirstDesign ? FirstDesignFact   // 사용자 결정 2026-11-22: the first design takes the open tiles only (digging comes with a widening)
            : preview && g.In.DigFacts?.Ready != true ? "- 채굴 자료가 부족해 이번에는 벽을 파지 않는다.\n"
            : preview ? "- 자연 재료 벽을 파려면 안에서 닿는 벽부터 상하좌우로 이어져야 한다. H·S·f 및 " + rim + ", 레일·물·용암 옆은 보호된다. U·B는 사람이 놓았을 수 있다. user_walls는 생략하면 허용, false면 보존한다.\n"
            : "- 캐기: 숫자·소문자 벽은 캘 수 있다. U·B 벽은 digs의 user_walls가 true일 때 캐진다. H·S·f는 캐지지 않는다. 캘 칸은 기지 안 열린 칸에서 4방으로 이어질 때 캐진다. " +
              rim + ", 레일 옆·물·용암 옆 벽, 문·레일·깐 바닥·물체는 캐지지 않는다. " + (AIBaseWiden.SealFlow ? "다 캔 뒤 넓힌 범위 둘레는 스크립트가 막는다. " : "") +
              "캘 칸이 많을수록 공사가 오래 걸린다(80칸에 약 10분).\n";
        return "[게임 사실]\n" +
            (preview ? "- 작업대·화로는 반경 10칸에서 가까운 상자 20개까지 쓴다. 이미 상자가 있으면 실제 상자로 거리를 확인한다.\n"
                     : "- 작업대·화로 같은 제작 시설은 10칸 안에 있는 상자의 재료를 쓸 수 있다.\n") +
            "- 밭은 땅(. , d p g) 칸에 괭이질해서 만든다. 괭이질은 둘레 칸까지 한 번에 눌러 그 안의 레일·깐 바닥을 캐내므로, 레일(r)·깐 바닥(=)에서 2칸 안 칸은 스크립트가 일구지 않는다.\n" +
            "- 시설·상자 자리는 땅(. , g)·깐 바닥(=) 칸에 생긴다. 기지 지점과 그 4방, 일군 땅(d p)·물·용암·레일·스폰 받침(N)·벽·물체 칸에는 생기지 않는다.\n" +
            "- 기지 범위 밖(x) 칸에 준 구역·줄은 잘린다.\n" +
            "- 문(D, [사실]의 문 줄)은 누가 달았든 지나갈 수 있다.\n" +
            dig +
            (preview ? "- 예상도는 직접 제출한 공사만 반영한다. 문을 닫았을 때 안팎이 나뉘는지, 열었을 때 양쪽으로 통하는지 따로 살핀다.\n" : "") +
            (g.In.Move ? "- 이미 있는 물건(W C K T *)은 [사실]의 번호로 가리킨다. '사람 또는 모름' 물건은 옮기기 전에 스크립트가 호스트에게 묻는다. '옮길 수 없음'이 붙은 물건은 옮겨지지 않는다.\n"
                       : "- 이미 있는 물건은 옮겨지지 않는다.\n");
    }

    public const string DigsForm = "- digs: 캘 곳 {\"for\":구역 id,\"rects\":[[x1,y1,x2,y2]],\"user_walls\":true|false}. 캔 칸은 어느 구역의 rects에 들어 있을 때 그 구역이 된다.\n";
    public const string FirstDesignFact = "- 이번 설계는 지금 열린 칸만 쓴다(캐기는 나중에 기지를 넓힐 때 한다).\n";

    /// <summary>
    /// 사용자 결정 2026-11-22 "초반에는 확장 없이": the main base's first design (BasePlanInput.FirstDesign) — [답 형식] without the digs line
    /// (nor digs in the example); the other judgements the whole form.
    /// </summary>
    public static string AnswerFormOf(BasePlanGrid g) => g?.In?.FirstDesign == true ? AnswerForm.Replace(DigsForm, "").Replace("\"digs\":[],", "") : AnswerForm;

    /// <summary>3판 3.3: [답 형식] — the answer's form and what the script does with each part.</summary>
    public const string AnswerForm =
        "[답 형식] JSON 하나로 쓴다.\n" +
        "- zones: 구역 목록. 구역마다 id, kind, rects. kind는 craft(작업대·화로 같은 시설을 둘 곳) · store(상자를 둘 곳) · farm(밭) · path(비워 둘 길). rects는 직사각형 [x1,y1,x2,y2](양끝 포함, 월드 칸 좌표) 목록이다.\n" +
        "- rows: 시설·상자를 놓을 곧은 줄 목록. 스크립트가 from부터 to까지 한 칸에 하나씩 놓고, 각 칸의 front 쪽 한 칸을 통로로 비워 둔다. " +
        "zone은 줄이 속한 구역 id(craft 또는 store 종류)이고, kind는 craft 구역에서 \"make\"(작업대·모루·수리대) · \"smelt\"(화로) · \"cook\"(요리솥) · \"power_src\"(발전기) · \"power_use\"(전기 소비 시설) · \"station\"(그 밖의 시설), store 구역에서 \"chest\"(상자). " +
        "from·to는 [x, y]이고 가로 한 줄(같은 y)이나 세로 한 줄(같은 x)로 쓴다. front는 \"N\"(y+1) · \"S\"(y-1) · \"E\"(x+1) · \"W\"(x-1)이고 가로 줄은 N/S, 세로 줄은 E/W로 쓴다. [사실]의 '앞으로 놓을 시설'은 kind가 맞는 줄에 놓인다.\n" +
        "- slots: 특정 칸에 특정 시설을 둘 때 {\"item\":\"Workbench\",\"x\":0,\"y\":0}(앵커 = 왼쪽 아래 칸). 없으면 [].\n" +
        DigsForm +
        "- moves: 옮길 물건 {\"n\":[사실]의 번호,\"to\":구역 id,\"why\":\"한 문장\"}.\n" +
        "- keep: 앞 설계를 그대로 쓸 때 true(이번 답의 다른 칸은 쓰지 않는다). why: 한두 문장.\n" +
        "예: {\"zones\":[{\"id\":\"craft\",\"kind\":\"craft\",\"rects\":[[-5,-5,-1,-2]]},{\"id\":\"store\",\"kind\":\"store\",\"rects\":[[2,-4,6,-2]]},{\"id\":\"farm1\",\"kind\":\"farm\",\"rects\":[[-3,-9,2,-7]]},{\"id\":\"path1\",\"kind\":\"path\",\"rects\":[[0,-6,1,-2]]}]," +
        "\"rows\":[{\"zone\":\"craft\",\"kind\":\"make\",\"from\":[-5,-2],\"to\":[-2,-2],\"front\":\"S\"},{\"zone\":\"store\",\"kind\":\"chest\",\"from\":[2,-2],\"to\":[6,-2],\"front\":\"S\"}]," +
        "\"slots\":[],\"digs\":[],\"moves\":[],\"keep\":false,\"why\":\"한두 문장\"}\n";

    /// <summary>The [사실] block (its frame sentences are the code's; the values the read's).</summary>
    public static string FactsText(BasePlanGrid g)
    {
        var sb = new StringBuilder("[사실]\n");
        foreach (var f in Facts(g)) sb.Append(f).Append('\n');
        return sb.ToString();
    }

    /// <summary>3판 3.1: the turn-1 text — purpose and map reading, [상황], [게임 사실], [답 형식], [사실], the map, [공간 표].</summary>
    public static string Prompt(BasePlanGrid g, string retryNote = null)
    {
        var sb = new StringBuilder();
        sb.Append(Intro);
        string sit = Situation(g);
        if (sit != "") sb.Append(sit);
        sb.Append('\n').Append(GameFacts(g));
        sb.Append('\n').Append(AnswerFormOf(g));
        sb.Append('\n').Append(FactsText(g));
        if (g.In?.RichFacts == true)
        {
            string cs = ChestStockText(g); if (cs != "") sb.Append('\n').Append(cs);
            string fp = FacilityPowerText(g); if (fp != "") sb.Append('\n').Append(fp);
            string pi = PreviousIssuesText(g); if (pi != "") sb.Append('\n').Append(pi);
        }
        sb.Append('\n').Append(MapText(g));
        sb.Append('\n').Append(AIBasePlanSpace.Read(g).Table());
        if (g.In?.RichFacts == true)
        {
            string cand = PrecomputedCandidatesText(g);
            if (cand != "") sb.Append('\n').Append(cand);
        }
        if (!string.IsNullOrEmpty(retryNote)) sb.Append('\n').Append(retryNote).Append('\n');
        return sb.ToString();
    }

    public static string ChestStockText(BasePlanGrid g)
    {
        if (g?.In == null) return "";
        var stocks = new List<ChestStockFact>(g.In.ChestStocks);
        var covered = new HashSet<(int x, int y)>();
        foreach (var cs in stocks) covered.Add((cs.X, cs.Y));
        foreach (var o in g.A.objects)
        {
            if (o.kind != "chest" || o.tiles.Count == 0) continue;
            var b = Box(o.tiles);
            if (!g.InRange(b.x0, b.y0) || !covered.Add((b.x0, b.y0))) continue;
            g.In.ObjFacts.TryGetValue((b.x0, b.y0), out var of);
            stocks.Add(new ChestStockFact
            {
                X = b.x0, Y = b.y0, Opened = of != null && of.InnerKnown,
                Total = of != null && of.InnerKnown ? of.Inner : 0,
                EmptyMovable60s = of != null && of.InnerKnown && of.Inner == 0,
                Label = o.id,
            });
        }
        if (stocks.Count == 0) return "";
        stocks.Sort((p, q) => p.Total != q.Total ? q.Total.CompareTo(p.Total) : p.Y != q.Y ? q.Y.CompareTo(p.Y) : p.X.CompareTo(q.X));
        var sb = new StringBuilder("[재료 상자]\n");
        foreach (var cs in stocks)
        {
            string grp = string.IsNullOrEmpty(cs.Group) ? "미분류" : cs.Group;
            string top = cs.TopItems.Count > 0
                ? string.Join(", ", cs.TopItems.ConvertAll(t => $"{t.item}:{t.count.ToString(CultureInfo.InvariantCulture)}"))
                : (cs.Opened ? (cs.Total == 0 ? "비어 있음" : $"총 {cs.Total.ToString(CultureInfo.InvariantCulture)}개") : "미열람");
            string age = cs.Opened ? $" · 관측 {cs.AgeSec.ToString(CultureInfo.InvariantCulture)}초 전" : "";
            string mov = cs.EmptyMovable60s ? " · 60초 빈 상자(이동 가능)" : "";
            sb.Append($"- ({cs.X.ToString(CultureInfo.InvariantCulture)},{cs.Y.ToString(CultureInfo.InvariantCulture)}) [{grp}] 총 {cs.Total.ToString(CultureInfo.InvariantCulture)}개 ({top}){age}{mov}\n");
        }
        return sb.ToString();
    }

    public static string FacilityPowerText(BasePlanGrid g)
    {
        if (g?.In == null) return "";
        var powerNodes = BuildPowerNodes(g);
        var net = AIFacilityRules.EvaluatePower(powerNodes);
        var sb = new StringBuilder("[시설·전력·수요]\n");
        sb.Append($"- 전력망 규칙: 발전기 공급 {AIFacilityRules.DefaultSourceEnergy.ToString(CultureInfo.InvariantCulture)}, P(d)=E-(d-1), 소비 작동 조건 P(d)>1 (최대 전선 {AIFacilityRules.MaxWireHops.ToString(CultureInfo.InvariantCulture)}개 + 소비 시설 = 거리 24). 일반 발전기 3방 T자, 매설형 4방 십자.\n");
        sb.Append($"- 발전기 {net.GeneratorCount.ToString(CultureInfo.InvariantCulture)}대 · 통전 소비 시설 {net.PoweredConsumers.Count.ToString(CultureInfo.InvariantCulture)}대 · 미통전 소비 시설 {net.UnpoweredConsumers.Count.ToString(CultureInfo.InvariantCulture)}대 · 전선 {g.In.Wires.Count.ToString(CultureInfo.InvariantCulture)}칸\n");
        foreach (var o in g.A.objects)
        {
            if (o.kind != "station" && o.kind != "pot" || o.tiles.Count == 0) continue;
            var b = Box(o.tiles);
            if (!g.InRange(b.x0, b.y0)) continue;
            var role = g.In.PowerRoleOf(o.id);
            string rk = AIBasePlanRules.RowKindByName(o.id);
            string pState = role == PowerRole.Consumer ? (net.PowerOf(b.x0, b.y0) > 1 ? $" · 통전(P={net.PowerOf(b.x0, b.y0).ToString(CultureInfo.InvariantCulture)})" : " · 미통전")
                          : role == PowerRole.Source ? (AIFacilityRules.WalkablePowerByName(o.id) ? " · 보행 가능(매설형)" : " · 비보행(3방 T자 권장)")
                          : "";
            sb.Append($"- 시설 {o.id} ({b.x0.ToString(CultureInfo.InvariantCulture)},{b.y0.ToString(CultureInfo.InvariantCulture)}) kind={rk} power={role.ToString().ToLowerInvariant()}{pState}\n");
        }
        foreach (var dev in g.In.Devices)
            sb.Append($"- 공용 장치 사실: {dev.Id} ({dev.X.ToString(CultureInfo.InvariantCulture)},{dev.Y.ToString(CultureInfo.InvariantCulture)}) [{dev.Category}] power={dev.PowerRole.ToString().ToLowerInvariant()}{(dev.Active ? " 가동 중" : "")}{(dev.Detail != "" ? " — " + dev.Detail : "")}\n");
        if (g.In.ToPlace.Count > 0)
            sb.Append("- 앞으로 놓을 시설: ").Append(string.Join(", ", g.In.ToPlace.ConvertAll(p => $"{p.item}({AIBasePlanRules.RowKindByName(p.item)}, power={g.In.PowerRoleOf(p.item).ToString().ToLowerInvariant()})"))).Append('\n');
        return sb.ToString();
    }

    public static List<PowerNode> BuildPowerNodes(BasePlanGrid g)
    {
        var nodes = new List<PowerNode>();
        if (g?.In == null) return nodes;
        var seen = new HashSet<(int x, int y, string id)>();
        foreach (var o in g.A.objects)
        {
            if (o.tiles.Count == 0) continue;
            var b = Box(o.tiles);
            var role = g.In.PowerRoleOf(o.id);
            bool isWire = AIFacilityRules.IsWireByName(o.id);
            bool isAncient = AIFacilityRules.IsAncientWireByName(o.id);
            if (role == PowerRole.Source || role == PowerRole.Consumer || isWire || isAncient)
            {
                if (seen.Add((b.x0, b.y0, isAncient ? "AncientWire" : isWire ? "ElectricalWire" : o.id)))
                    nodes.Add(new PowerNode
                    {
                        X = b.x0, Y = b.y0, Id = o.id, Role = role,
                        WalkablePower = AIFacilityRules.WalkablePowerByName(o.id) || g.In.WalkablePowerTiles.Contains((b.x0, b.y0)),
                        IsWire = isWire, IsAncientWire = isAncient,
                    });
            }
        }
        foreach (var dev in g.In.Devices)
        {
            bool isWire = dev.Category == "wire" || AIFacilityRules.IsWireByName(dev.Id);
            bool isAncient = dev.Category == "ancient_wire" || AIFacilityRules.IsAncientWireByName(dev.Id);
            if (dev.PowerRole == PowerRole.Source || dev.PowerRole == PowerRole.Consumer || isWire || isAncient)
            {
                if (seen.Add((dev.X, dev.Y, isAncient ? "AncientWire" : isWire ? "ElectricalWire" : dev.Id)))
                    nodes.Add(new PowerNode
                    {
                        X = dev.X, Y = dev.Y, Id = dev.Id, Role = dev.PowerRole,
                        WalkablePower = dev.WalkablePower || g.In.WalkablePowerTiles.Contains((dev.X, dev.Y)),
                        IsWire = isWire, IsAncientWire = isAncient,
                    });
            }
        }
        foreach (var w in g.In.Wires)
            if (seen.Add((w.x, w.y, "ElectricalWire")))
                nodes.Add(new PowerNode { X = w.x, Y = w.y, Id = "ElectricalWire", IsWire = true, WalkablePower = true });
        foreach (var aw in g.In.AncientWires)
            if (seen.Add((aw.x, aw.y, "AncientWire")))
                nodes.Add(new PowerNode { X = aw.x, Y = aw.y, Id = "AncientWire", IsAncientWire = true, WalkablePower = true });
        return nodes;
    }

    public static string PreviousIssuesText(BasePlanGrid g)
    {
        if (g?.In == null) return "";
        var issues = new List<string>(g.In.PreviousIssues);
        var net = AIFacilityRules.EvaluatePower(BuildPowerNodes(g));
        foreach (var uc in net.UnpoweredConsumers)
            issues.Add($"미통전 전기 시설: {uc.Id} ({uc.X.ToString(CultureInfo.InvariantCulture)},{uc.Y.ToString(CultureInfo.InvariantCulture)})");
        if (issues.Count == 0) return "";
        var sb = new StringBuilder("[지난 설계 실사용 문제]\n");
        foreach (var line in issues) sb.Append("- ").Append(line).Append('\n');
        return sb.ToString();
    }

    public static string PrecomputedCandidatesText(BasePlanGrid g, bool includeFarm = true)
    {
        if (g == null) return "";
        var rows = AIBasePlanSpace.FindRowCandidates(g, minLen: 2, allowIsland: true, extendExisting: true, limit: 12);
        var farms = includeFarm ? AIBasePlanSpace.FindSprinklerFarmSites(g, limit: 4) : new List<PlanSprinklerSite>();
        if (rows.Count == 0 && farms.Count == 0) return "";
        var sb = new StringBuilder("[후보 자리]\n");
        foreach (var c in rows)
            sb.Append($"- [{c.Kind}] from [{c.X0.ToString(CultureInfo.InvariantCulture)},{c.Y0.ToString(CultureInfo.InvariantCulture)}] to [{c.X1.ToString(CultureInfo.InvariantCulture)},{c.Y1.ToString(CultureInfo.InvariantCulture)}] front \"{c.Front}\" 길이 {c.Len.ToString(CultureInfo.InvariantCulture)} · 도보 {c.Steps.ToString(CultureInfo.InvariantCulture)}걸음 · 10칸 실상자 {c.RealChests10.ToString(CultureInfo.InvariantCulture)}개 · 통로 폭 {c.AisleWidth.ToString(CultureInfo.InvariantCulture)}\n");
        foreach (var f in farms)
            sb.Append($"- [5x5 밭 모듈] [{f.X0.ToString(CultureInfo.InvariantCulture)},{f.Y0.ToString(CultureInfo.InvariantCulture)},{f.X1.ToString(CultureInfo.InvariantCulture)},{f.Y1.ToString(CultureInfo.InvariantCulture)}] 스프링클러 중앙 ({f.CenterX.ToString(CultureInfo.InvariantCulture)},{f.CenterY.ToString(CultureInfo.InvariantCulture)}) · 작물 {f.CropTiles.ToString(CultureInfo.InvariantCulture)}칸 · 외곽 맨땅 통로 {(f.BareAisleOk ? "양호" : "바닥/레일 간섭")} · 도보 {f.Steps.ToString(CultureInfo.InvariantCulture)}걸음\n");
        return sb.ToString();
    }

    static string BoundaryOptions(BasePlanContext ctx)
        => "[기지 경계 후보] 각 안은 일부 공간의 계산 예시다. 같은 안의 줄·앞 통로·공사량이 한 묶음이다.\n" +
           AIBasePlanTools.FindSites(ctx, new Dictionary<string, object> { ["kind"] = "boundary" });

    internal static string OfflineTables(BasePlanContext ctx, bool needFarm)
    {
        var space = AIBasePlanSpace.Read(ctx.Grid);
        if (!needFarm) space.Farms.Clear();
        var sb = new StringBuilder();
        sb.Append('\n').Append(space.Table());
        string candidates = PrecomputedCandidatesText(ctx.Grid, needFarm);
        if (candidates != "") sb.Append('\n').Append(candidates);
        return sb.Append('\n').Append(BoundaryOptions(ctx)).ToString();
    }

    internal static string FixedFeaturesText(BasePlanGrid g)
    {
        var sb = new StringBuilder();
        foreach (var o in g.A.objects)
        {
            if (o.kind != "core" && o.kind != "statue" || !o.tiles.Exists(t => g.InPlan(t.x, t.y))) continue;
            sb.Append($"- {o.id} 점유 {Rects(AIBasePlanRules.ToRectangles(o.tiles))}\n");
        }
        void Wire(string label, HashSet<(int x, int y)> layer)
        {
            var walk = new List<(int x, int y)>();
            int count = 0;
            foreach (var t in layer)
            {
                if (!g.InPlan(t.x, t.y)) continue;
                count++;
                if (g.Walkable(t.x, t.y, true)) walk.Add(t);
            }
            if (count > 0) sb.Append($"- {label} {count}칸 중 통행 {walk.Count}칸 {Rects(AIBasePlanRules.ToRectangles(walk))} · 빈 자리가 아니다.\n");
        }
        Wire("전선", g.In.Wires);
        Wire("고대 전선(일반 회로와 분리)", g.In.AncientWires);
        return sb.ToString();
    }

    // Show both the size of a repair and the cost of regrouping the other movable benches of the same use.
    static string WorkshopCounts(BasePlanContext ctx)
    {
        var g = ctx.Grid;
        if (!g.In.Move || g.In.FirstDesign) return "";
        var objects = AIBasePlanMove.Objects(g);
        string Use(string name) => ctx.Ask.RowKindOf?.Invoke(name) ?? AIBasePlanRules.RowKindByName(name);
        var sb = new StringBuilder();
        foreach (string use in new[] { "make", "smelt", "cook" })
        {
            var known = objects.FindAll(o => o.Movable && o.W == 1 && o.H == 1 && o.Obj.kind != "chest" && Use(o.Obj.id) == use);
            var tidy = known.FindAll(o => o.Misfit.Count > 0);
            int incoming = g.In.ToPlace.FindAll(p => p.w == 1 && p.h == 1 && Use(p.item) == use).Count;
            if (known.Count <= tidy.Count || incoming + known.Count < 2) continue;
            string Numbers(List<PlanMoveObject> group) =>
                string.Join(",", group.ConvertAll(m => "#" + m.N.ToString(CultureInfo.InvariantCulture)));
            if (sb.Length == 0) sb.Append("\n[공방의 1×1 자리 수] 기존 시설은 옮길 때만 새 자리가 필요하다.\n");
            sb.Append($"- {use} 신규 {incoming}대 · ");
            if (tidy.Count > 0) sb.Append($"정리 대상 {Numbers(tidy)}까지 옮기면 {incoming + tidy.Count}자리 · ");
            sb.Append($"이전 가능한 {Numbers(known)} 전부를 모으면 신규 포함 {incoming + known.Count}자리\n");
        }
        return sb.ToString();
    }

    const string DigField = "- digs는 [{\"for\":\"구역 id\",\"rects\":[[x1,y1,x2,y2]],\"user_walls\":false}] 형식이다. 팔 벽만 구간으로 묶고 완성된 자리와 길을 zones에도 포함한다. 구역에서 빠진 칸은 캐지 않는다.\n";
    public const string ExtendedAnswerForm =
        "[답 형식] 설계 전체를 JSON 하나로 쓴다. 직사각형은 양끝을 포함한다. 동쪽은 x+, 북쪽은 y+다.\n" +
        "- zones는 [{\"id\":\"이름\",\"kind\":\"용도\",\"rects\":[[x1,y1,x2,y2]]}] 형식이다. 용도는 craft(공방), store(상자), farm(밭), path(길)이다. 겹치면 path, farm, craft, store 순으로 차지한다.\n" +
        "- rows에는 zone(구역 id), kind, from과 to([x,y]), front를 쓴다. 가로 줄은 N/S, 세로 줄은 E/W를 향한다. 한 칸에 한 자리씩 놓이고 앞 한 칸은 길로 남는다. craft에는 make, smelt, cook, power_src, power_use, station, store에는 chest를 쓴다.\n" +
        "- slots에는 특정 시설을 고정할 때만 {\"item\":\"시설명\",\"x\":정수,\"y\":정수}로 왼쪽 아래 칸을 지정한다. 고정한 칸은 rows에서 빠진다.\n" +
        DigField +
        "- moves는 [{\"n\":물건 번호,\"to\":\"받을 구역 id\",\"why\":\"이유\"}] 형식이다. 이전할 물건이 먼저 맞는 줄의 빈자리를 쓴다. 옛 자리는 이전 뒤에 비므로 이번 설계의 rows·slots로는 쓸 수 없다.\n" +
        "- walls는 새 벽 구간 [[x1,y1,x2,y2]], doors는 새 문 [[x,y]]다. 문의 양옆은 벽, 앞뒤는 서서 지나는 길이다. 이미 막힌 면과 기존 문은 그대로 쓸 수 있다.\n" +
        "- 쓰지 않는 목록은 []로 둔다. 새 설계는 keep:false, 앞 설계를 그대로 쓸 때만 keep:true다. why에는 판단에 쓴 근거와 감수한 점을 간단히 적는다.\n";

    const string ToolFormat =
        "[도구 사용 형식] 한 라운드에 최대 4개까지 묶을 수 있다. 예를 들어 {\"action\":\"tools\",\"calls\":[{\"tool\":\"find_sites\",\"args\":{\"kind\":\"boundary\"}}]}처럼 보낸다.\n";
    const string ToolDetails =
        "- find_sites의 kind는 boundary(현재 지형과 확장 비교), expand(확장 후보), row, power, farm이다. boundary·expand는 count를 생략하면 수요에 맞춰 계산한다. use, count, near_group, allow_island, extend_existing, limit로 좁힐 수 있다.\n" +
        "- inspect_region은 rect:[x1,y1,x2,y2]의 현재 지형을 최대 17×17까지 보여준다. 편집 창 밖도 관찰할 수 있다.\n" +
        "- simulate_plan의 args에 draft:{zones,rows,slots,digs,moves,walls,doors,keep,why}로 전체 안을 넣는다. 같은 라운드에 여러 번 호출하면 결과를 나란히 비교한다. render_crop:false면 예상도를 생략한다.\n" +
        "- 마지막 simulate_plan 한 건만 남는다. 그 안이 committable=true이면 {\"action\":\"commit\",\"why\":\"선택 근거\"}로 확정할 수 있다. 변경할 때는 전체 안을 다시 쓴다.\n";
    public const string ToolsSpec3 = ToolFormat + ToolDetails;
    public const string ToolsSpec4 = ToolFormat +
        "- inspect_base의 detail은 summary(재고·전력·수요·이력) 또는 full(공간 표와 후보 포함)이다.\n" + ToolDetails;

    /// <summary>Builds (prefixText, turnText) for the 4 offline comparison arms: baseline | precomputed | combined | pure.</summary>
    public static void PromptForArm(BasePlanGrid g, string arm, out string prefixText, out string turnText, BasePlanAsk ask = null)
    {
        string mode = (arm ?? "baseline").Trim().ToLowerInvariant();
        if (mode == "baseline")
        {
            prefixText = "";
            turnText = Prompt(g);
            return;
        }
        bool first = g.In.FirstDesign;
        bool dig = !first && !g.In.NoDig && g.In.DigFacts?.Ready == true;
        bool tools = !first && (mode == "combined" || mode == "pure");
        bool tables = mode == "precomputed" || mode == "combined";
        var ctx = new BasePlanContext(g, ask);
        var p = new StringBuilder("AI 멤버들과 호스트가 함께 쓰는 본 기지를 설계한다. 아래 지도와 빈자리 표는 공사 전 상태다.\n");
        p.Append(string.IsNullOrEmpty(g.In.Signal) ? Situation(g) : "[상황] 기존 설계에서 필요한 자리가 부족하다.\n")
            .Append('\n').Append(GameFacts(g, true));
        p.Append('\n').Append(dig ? ExtendedAnswerForm : ExtendedAnswerForm.Replace(DigField, ""));
        if (tools) p.Append('\n').Append(mode == "pure" ? ToolsSpec4 : ToolsSpec3);
        p.Append('\n').Append(FactsText(g)).Append(FixedFeaturesText(g)).Append(AIBasePlanTools.FarmFacts(ctx, out bool needFarm))
            .Append(WorkshopCounts(ctx));
        if (tables)
        {
            string cs = ChestStockText(g); if (cs != "") p.Append('\n').Append(cs);
            string fp = FacilityPowerText(g); if (fp != "") p.Append('\n').Append(fp);
            string pi = PreviousIssuesText(g); if (pi != "") p.Append('\n').Append(pi);
        }
        p.Append('\n').Append(MapText(g, twoLineRuler: true).Replace("캐도 되는 자연 재료 벽", "자연 재료 벽"));
        if (tables) p.Append(OfflineTables(ctx, needFarm));
        prefixText = p.ToString();
        turnText = "[설계] 지금의 지형과 수요, 호스트의 요청을 바탕으로 함께 쓰기 좋은 기지를 설계한다. " +
            (tools ? "도구 요청, 검증한 안의 확정 또는 설계 JSON 중 하나로 답한다.\n" : "최종 기지 설계 JSON 하나로 답한다.\n");
    }

    // ------------------------------------------------------------------ 3판 2.2: turn 2

    public const string ResultLegend =
        "[결과 지도 범례] 1턴 [지도]의 기호 위에 네 답을 얹었다: M 작업대류 · F 화로 · Q 솥 · G 발전기 · E 전기소비 · Z 그 밖의 시설 · V 상자 (실제로 놓인 자리) · : 줄 앞 통로 · X 잘린 칸(놓이지 못한 줄 칸) · g 캘 칸\n" +
        "               빈 땅·바닥 위 구역: + craft · & store · \" farm · _ path (다른 기호는 1턴 [지도]와 같다)\n";

    static char SlotMark(BasePlanSlot s)
    {
        if (AIBasePlanRules.KindOf(s.Item) == "store") return 'V';
        string k = s.Use != "" ? s.Use : AIBasePlanRules.RowKindByName(s.Item);
        return k == "make" ? 'M' : k == "smelt" ? 'F' : k == "cook" ? 'Q' : k == "power_src" ? 'G' : k == "power_use" ? 'E' : 'Z';
    }

    /// <summary>3판 2.2 (VisionSim ResultMap): the turn-1 map with the answer laid on it — zones on free ground, dig tiles, the rows'
    /// aisles, the new slots, the cut row tiles.</summary>
    public static string ResultMap(BasePlanGrid g, BasePlanVerdict v) => ResultMap(g, v, g?.In?.TwoLineRuler == true);

    internal static BasePlanGrid ResultGrid(BasePlanGrid g, BasePlanVerdict v, bool preview)
    {
        var rg = new BasePlanGrid { In = g.In, Sym = (char[])g.Sym.Clone(), Main = g.Main, HasBand = g.HasBand, Band = g.Band, BandWhy = g.BandWhy };
        void Put(int x, int y, char c) { if (g.A.In(x, y)) rg.Sym[g.Idx(x, y)] = c; }
        foreach (var z in v.Zones)
        {
            if (!v.ZoneTiles.TryGetValue(z.Id, out var tiles)) continue;
            char m = z.Kind == "craft" ? '+' : z.Kind == "store" ? '&' : z.Kind == "farm" ? '"' : '_';
            foreach (var t in tiles)
                if (AIBasePlanSpace.Floor(g.At(t.x, t.y)) && (!preview || g.At(t.x, t.y) != 'p')) Put(t.x, t.y, m);
        }
        foreach (var d in v.Digs) foreach (var t in d.tiles) Put(t.x, t.y, 'g');
        if (preview)
            foreach (var mv in v.Moves)
                for (int x = mv.FromX; x < mv.FromX + mv.W; x++)
                    for (int y = mv.FromY; y < mv.FromY + mv.H; y++) Put(x, y, '@');
        var slotTiles = new HashSet<(int x, int y)>();
        foreach (var s in v.Slots) if (s.By != "seen") for (int x = s.X; x < s.X + s.W; x++) for (int y = s.Y; y < s.Y + s.H; y++) slotTiles.Add((x, y));
        foreach (var r in v.Rows)
            foreach (var t in r.Tiles())
                if (slotTiles.Contains(t))
                {
                    int fx = t.x + BasePlanRow.Dx(r.Front), fy = t.y + BasePlanRow.Dy(r.Front);
                    if (!slotTiles.Contains((fx, fy)) && AIBasePlanSpace.Floor(g.At(fx, fy)) && (!preview || g.At(fx, fy) != 'p'))
                        Put(fx, fy, ':');
                }
        foreach (var s in v.Slots) if (s.By != "seen") { char m = SlotMark(s); for (int x = s.X; x < s.X + s.W; x++) for (int y = s.Y; y < s.Y + s.H; y++) Put(x, y, m); }
        foreach (var c in v.Cuts) Put(c.x, c.y, 'X');
        foreach (var w in v.Walls) Put(w.x, w.y, '#');
        foreach (var dr in v.Doors) Put(dr.x, dr.y, 'D');
        return rg;
    }

    public static string ResultMap(BasePlanGrid g, BasePlanVerdict v, bool twoLineRuler)
    {
        var rg = ResultGrid(g, v, false);
        var sb = new StringBuilder();
        var mm = g.Main;
        string rulerHint = twoLineRuler
            ? "윗줄이 큰 y, 줄 앞 숫자 = y, 맨 위 두 줄 = x의 십의 자리(-는 -9..-1)·일의 자리"
            : "윗줄이 큰 y, 줄 앞 숫자 = y, 맨 윗줄 숫자 = x의 끝자리";
        sb.Append($"[결과 지도] x={mm.x0}..{mm.x1}, y={mm.y0}..{mm.y1} ({rulerHint})\n");
        sb.Append(Rows(rg, mm, twoLineRuler));
        if (g.HasBand) { var b = g.Band; sb.Append($"[넓힐 쪽 띠] x={b.x0}..{b.x1}, y={b.y0}..{b.y1}\n").Append(Rows(rg, b, twoLineRuler)); }
        return sb.ToString();
    }

    /// <summary>3판 2.2: [적용 결과] and [경고] of a verdict (the warnings marked with whose they are).</summary>
    public static string Applied(BasePlanVerdict v)
    {
        var sb = new StringBuilder("[적용 결과]\n");
        int stations = 0, chests = 0;
        foreach (var s in v.Slots) if (s.By != "seen") { if (AIBasePlanRules.KindOf(s.Item) == "store") chests++; else stations++; }
        sb.Append($"- 놓인 자리 {stations + chests}개(시설 {stations} · 상자 {chests}) · 잘린 칸 {v.Cuts.Count}개 · 캘 칸 {v.DigTiles}개\n");
        foreach (var z in v.Zones) sb.Append($"- 구역 {z.Id}({z.Kind}): 칸 {(v.ZoneTiles.TryGetValue(z.Id, out var t) ? t.Count : 0)}개\n");
        for (int i = 0; i < v.Rows.Count; i++)
        {
            var r = v.Rows[i]; var tiles = r.Tiles();
            int placed = 0, cut = 0;
            foreach (var p in tiles) { if (v.Slots.Exists(s => s.By != "seen" && s.Covers(p.x, p.y))) placed++; if (v.Cuts.Exists(c => c.x == p.x && c.y == p.y)) cut++; }
            sb.Append($"- 줄 {RowText(r)}: {tiles.Count}칸 중 {placed}칸 놓임{(cut > 0 ? $" · 잘림 {cut}칸" : "")}\n");
        }
        if (v.Moves.Count > 0) sb.Append($"- moves {v.Moves.Count}개: " + string.Join(", ", v.Moves.ConvertAll(m => $"{m.N} {m.Item} → {m.ToZone}")) + "\n");
        if (v.Walls.Count > 0 || v.Doors.Count > 0)
            sb.Append($"- 기지 경계: 외벽 {v.Walls.Count}칸 · 출입문 {v.Doors.Count}개 · 마감={(v.BoundaryClosed ? "완료" : $"미마감(출구 {v.BoundaryLeaks}곳)")}{(v.DoorErrors > 0 ? $" · 문오류 {v.DoorErrors}" : "")}{(v.OutsideZoneTiles > 0 ? $" · 경계밖구역 {v.OutsideZoneTiles}칸" : "")}\n");
        sb.Append("[경고]\n");
        if (v.Warnings.Count == 0) sb.Append("- 없음\n");
        foreach (var w in v.Warnings) sb.Append("- ").Append(w).Append(v.Mine(w) ? " (대상: 이번 답)" : " (대상: 있던 물건·지도)").Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// 3판 2.2: turn 2's words, put after the whole turn-1 text (the runner's retry note: "\n" + this) — the result map with its legend,
    /// [적용 결과], [경고] (whose), the turn-1 answer, and how to answer. No list of what to check.
    /// </summary>
    public static string Turn2Text(BasePlanGrid g, BasePlanVerdict v, string raw)
    {
        var sb = new StringBuilder("=====\n");
        sb.Append("[2턴] 위는 1턴에 받은 글이다. 아래 [결과 지도]는 네가 1턴에 낸 답을 실제 지도에 얹은 결과다.\n");
        sb.Append(ResultLegend).Append(ResultMap(g, v));
        sb.Append(Applied(v));
        sb.Append("[1턴에 네가 낸 답]\n").Append((raw ?? "").Trim()).Append('\n');
        sb.Append("그대로면 {\"confirm\":true}, 고칠 곳이 있으면 수정한 전체 답 JSON(1턴과 같은 꼴) 하나를 쓴다.\n");
        return sb.ToString();
    }

    // A reread resets the retry state when the input hash changes.
    public static string InputHash(BasePlanGrid g)
    {
        ulong h = 14695981039346656037UL;
        void Add(string s) { foreach (char c in s ?? "") { h ^= c; h *= 1099511628211UL; } h ^= 0xff; h *= 1099511628211UL; }
        Add(AIBaseAreaMap.MapHash(g.A)); Add(g.In.Signal);
        if (g.In.NoDig) Add("nodig");   // B8a: the dig switch is part of what was asked (off: the hash as before)
        if (g.In.FirstDesign) Add("first");   // 사용자 결정 2026-11-22: a first design is asked without digs
        if (g.In.Move) Add("move");   // ②단계 N3 (확인5): the switch into the hash, not the rev
        foreach (string demand in g.In.FacilityDemand) Add(demand);
        foreach (string facility in g.In.TemporaryFacilities) Add(facility);
        if (g.In.Redesign) Add("redesign");   // 3판 3.1-2: [상황] is part of what was asked
        if (g.In.MembersJoined) Add("members_joined");
        if (g.In.Previous != null)            // 3판 2.7: the design before is in [사실] (its zones and rows)
        {
            foreach (var zone in g.In.Previous.Zones) { Add(zone.Id); Add(zone.Kind); Add(Rects(zone.Rects)); }
            foreach (var row in g.In.Previous.Rows) Add(RowText(row));
        }
        Add(new string(g.Sym));
        Add("host_notes"); Add(PlanHostNotes.Display(g.In.HostNotes));
        return h.ToString("x16", CultureInfo.InvariantCulture);
    }
}
