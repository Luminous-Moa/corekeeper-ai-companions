// AIPlaces (Core) — place identifiers the upper LLM writes in goto / place goals and the report's places list
// (제작대-놓기 설계 1-설계.md §2.1, §2.6, §2.7, §2.11). Unity-free: Tools/core-tests PlaceGoalTests checks the round trip,
// the forms, the shapes and the sentences.
// Identifiers (§2.7, shared with 코어-안전지대 단계 4 지리 조회):
//   here · base · core · farm                      fixed places
//   tile:x,y                                        a tile (AIBody.TileOf integer tiles, as memgraph)
//   <kind>:<ObjectID>@x,y                          a remembered object; kind = station · chest · pot (AIBaseMap words) · ore
//   water:x,y                                       a known water tile
//   rect:x1,y1,x2,y2 · line:x1,y1,x2,y2           several tiles (place only, §2.11)
//   plan:<slot id>                                  a slot of the base design (기지 설계 B9, design 6.1 G7; place only — Item is the id)
using System;
using System.Collections.Generic;
using System.Globalization;

public enum PlaceErrorKind { UnknownPlace, NotXY, NotXYXY, LineNotStraight, TooManyTiles, NotPlanSlot, NotObjectAt, UnknownKind }

// A place that could not be read: the kind of fault, the place as written (trimmed), its kind word (lower case) and, for a shape
// too large, its tile count.
public sealed class PlaceError
{
    public PlaceErrorKind Kind { get; }
    public string Raw { get; }
    public string KindWord { get; }
    public long Tiles { get; }
    public PlaceError(PlaceErrorKind kind, string raw, string kindWord, long tiles = 0) { Kind = kind; Raw = raw ?? ""; KindWord = kindWord ?? ""; Tiles = tiles; }
}

public sealed class PlaceRef
{
    public string Kind = "";      // here base core farm tile station chest pot ore boss water rect line plan
    public string Item = "";      // the ObjectID name of an object place (station/chest/pot/ore/boss); plan: the slot id
    public int X, Y, X2, Y2;
    public bool IsShape => Kind == "rect" || Kind == "line";
    public bool IsObject => Kind == "station" || Kind == "chest" || Kind == "pot";
    public bool HasTile => Kind == "tile" || Kind == "water" || IsObject || Kind == "ore" || Kind == "boss" || Kind == "warp";
    public override string ToString() => AIPlaces.Format(this);
}

// One line of the report's places list (the game side fills it; Pick chooses what goes in).
public sealed class PlaceLine
{
    public const byte FmtText = 0, FmtOre = 1, FmtWater = 2, FmtStation = 3, FmtPot = 4, FmtBoss = 5, FmtWarp = 6;
    public string Group;   // fixed · mine · other · ore · water
    public string Sub;     // ore kind (one per kind), else ""
    public string Key;     // object identifier ("station:..." / "chest:..." / "pot:..."), null when none
    public bool IsChestArea;
    public float Dist;
    public string Text;
    internal byte FormatKind;
    internal int FmtX, FmtY;
    internal long FmtSeenUnix, FmtNowUnix;
    internal bool FmtInMain;
    internal string FmtExtra;
}

public static partial class AIPlaces
{
    public const int MaxShapeTiles = int.MaxValue;       // §2.11: the cap of one rect / line (as gather's count)
    public const int PlacesMax = int.MaxValue;           // §2.6: lines of the report's places list
    public const int MineMax = int.MaxValue, OtherMax = int.MaxValue, OreKinds = int.MaxValue, WaterMax = int.MaxValue;
    public static readonly string[] Fixed = { "here", "base", "core", "farm" };
    public static readonly string[] ObjectKinds = { "station", "chest", "pot", "ore", "boss", "warp" };

    public static string ObjectId(string kind, string item, int x, int y) => $"{kind}:{item}@{x},{y}";
    public static string TileId(int x, int y) => $"tile:{x},{y}";
    public static string PlanId(string slotId) => "plan:" + (slotId ?? "");   // 기지 설계 B9: a slot of the base design

    public static string Format(PlaceRef r)
    {
        if (r == null) return "";
        switch (r.Kind)
        {
            case "tile": return TileId(r.X, r.Y);
            case "water": return $"water:{r.X},{r.Y}";
            case "rect": case "line": return $"{r.Kind}:{r.X},{r.Y},{r.X2},{r.Y2}";
            case "station": case "chest": case "pot": case "ore": case "boss": case "warp": return ObjectId(r.Kind, r.Item, r.X, r.Y);
            case "plan": return PlanId(r.Item);
            default: return r.Kind;
        }
    }

    // where -> PlaceRef; null where (place without one) is base. err: why it cannot be read (ErrorText of the PlaceError).
    public static bool Parse(string where, out PlaceRef r, out string err)
    {
        bool ok = Read(where, out r, out PlaceError e);
        err = ok ? null : ErrorText(e);
        return ok;
    }

    // where -> PlaceRef; e: what could not be read (null when read).
    public static bool Read(string where, out PlaceRef r, out PlaceError e)
    {
        r = null; e = null;
        string s = (where ?? "").Trim();
        if (s == "" || s == "null") s = "base";
        string low = s.ToLowerInvariant();
        foreach (var f in Fixed) if (low == f) { r = new PlaceRef { Kind = f }; return true; }
        int colon = s.IndexOf(':');
        if (colon <= 0) { e = new PlaceError(PlaceErrorKind.UnknownPlace, s, ""); return false; }
        string kind = low.Substring(0, colon), rest = s.Substring(colon + 1).Trim();
        if (kind == "tile" || kind == "water")
        {
            if (!Ints(rest, 2, out var v)) { e = new PlaceError(PlaceErrorKind.NotXY, s, kind); return false; }
            r = new PlaceRef { Kind = kind, X = v[0], Y = v[1] }; return true;
        }
        if (kind == "rect" || kind == "line")
        {
            if (!Ints(rest, 4, out var v)) { e = new PlaceError(PlaceErrorKind.NotXYXY, s, kind); return false; }
            r = new PlaceRef { Kind = kind, X = v[0], Y = v[1], X2 = v[2], Y2 = v[3] };
            if (kind == "line" && v[0] != v[2] && v[1] != v[3]) { e = new PlaceError(PlaceErrorKind.LineNotStraight, s, kind); r = null; return false; }
            long n = ShapeCount(r);   // 검수 S2: the real tile count, not the capped list
            if (n > int.MaxValue) { e = new PlaceError(PlaceErrorKind.TooManyTiles, s, kind, n); r = null; return false; }
            return true;
        }
        // 기지 설계 B9 (design 6.1 G7): plan:<slot id> — the slot's id as the design wrote it (letters, digits, '-', '_')
        if (kind == "plan")
        {
            if (rest == "" || !PlanSlotId(rest)) { e = new PlaceError(PlaceErrorKind.NotPlanSlot, s, kind); return false; }
            r = new PlaceRef { Kind = "plan", Item = rest }; return true;
        }
        if (Array.IndexOf(ObjectKinds, kind) >= 0)
        {
            int at = rest.LastIndexOf('@');
            string item = at > 0 ? rest.Substring(0, at) : "";
            if (at <= 0 || !ObjectItemId(item) || !Ints(rest.Substring(at + 1), 2, out var v)) { e = new PlaceError(PlaceErrorKind.NotObjectAt, s, kind); return false; }
            r = new PlaceRef { Kind = kind, Item = item, X = v[0], Y = v[1] }; return true;
        }
        e = new PlaceError(PlaceErrorKind.UnknownKind, s, kind);
        return false;
    }

    // The sentence for the model of a place that could not be read.
    public static string ErrorText(PlaceError e)
    {
        if (e == null) return null;
        string s = e.Raw, kind = e.KindWord;
        switch (e.Kind)
        {
            case PlaceErrorKind.UnknownPlace: return $"모르는 장소 '{s}'(here·base·core·farm·tile:x,y·station:<ID>@x,y·chest:…·pot:…·ore:<ID>@x,y·boss:<ID>@x,y·water:x,y·rect:x1,y1,x2,y2·line:x1,y1,x2,y2)";
            case PlaceErrorKind.NotXY: return $"'{s}' — {kind}:x,y 꼴이 아님";
            case PlaceErrorKind.NotXYXY: return $"'{s}' — {kind}:x1,y1,x2,y2 꼴이 아님";
            case PlaceErrorKind.LineNotStraight: return $"'{s}' — line은 가로나 세로 한 줄이어야 함";
            case PlaceErrorKind.TooManyTiles: return $"'{s}' — {e.Tiles}칸, 한 번에 {MaxShapeTiles}칸까지";
            case PlaceErrorKind.NotPlanSlot: return $"'{s}' — plan:<자리 id> 꼴이 아님";
            case PlaceErrorKind.NotObjectAt: return $"'{s}' — {kind}:<ObjectID>@x,y 꼴이 아님";
            default: return $"모르는 장소 종류 '{kind}'";
        }
    }

    static bool PlanSlotId(string id) { foreach (char c in id) if (!(char.IsLetterOrDigit(c) || c == '-' || c == '_')) return false; return id.Length <= 32; }

    static bool ObjectItemId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
        char c0 = id[0];
        if (!((c0 >= 'A' && c0 <= 'Z') || (c0 >= 'a' && c0 <= 'z'))) return false;
        for (int i = 1; i < id.Length; i++)
        {
            char c = id[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return false;
        }
        return true;
    }

    // the form of a goto / place step's where (a later plan step: only the form is checked, §2.3)
    public static string WhereForm(string doKind, string where)
    {
        if (doKind == "goto" && string.IsNullOrWhiteSpace(where)) return "goto에 where가 없음";
        if (!Parse(where, out var r, out string err)) return err;
        if (doKind == "goto" && r.IsShape) return $"goto의 where는 한 곳(rect·line은 place만)";
        if (doKind == "goto" && r.Kind == "plan") return "goto의 where에 plan:은 안 됨(기지 설계 자리는 place만)";   // 기지 설계 B9
        if (doKind == "place" && r.Kind == "warp") return "place의 where에 warp:은 안 됨";
        if (doKind == "hunt" && r.Kind == "warp") return "hunt where must be boss:<ObjectID>@x,y or tile:x,y";
        if (doKind == "place" && r.Kind == "boss") return "place의 where에 boss:는 안 됨";
        return null;
    }

    // the tiles a rect / line covers (0 for other places), without listing them
    public static long ShapeCount(PlaceRef r)
    {
        if (r == null || !r.IsShape) return 0;
        long width = (long)Math.Max(r.X, r.X2) - Math.Min(r.X, r.X2) + 1;
        long height = (long)Math.Max(r.Y, r.Y2) - Math.Min(r.Y, r.Y2) + 1;
        return width > long.MaxValue / height ? long.MaxValue : width * height;
    }

    /// <summary>Whether a step's where is a rect / line.</summary>
    public static bool IsShapeWhere(string where) => Parse(where, out var r, out _) && r != null && r.IsShape;

    // 검수 B1: a place goal's count. No count (the bridge reads it as -1) or 0 is 1, as brief says; a shape's count is its
    // tiles (the count given is not used). null when taken, else why not.
    public static string PlaceCount(PlaceRef r, int count, out int n)
    {
        if (r != null && r.IsShape) { n = (int)Math.Min(ShapeCount(r), int.MaxValue); return null; }
        n = count < 1 ? 1 : count;
        return n > int.MaxValue ? $"개수 범위 밖({count}, 1~{MaxShapeTiles})" : null;
    }

    public static bool IsExactTile(string refKind, int initialCount) => refKind == "tile" && initialCount == 1;

    // 검수 F1: "there" for a goto / home: within the place's arrive distance of its centre, or standing on one of the
    // tiles the walk aims at (a stand of a big station, a base stand out to ring 6)
    public const float StandArrive = 0.7f;
    // 반복오류 2026-11-11 (C, 실기 07:19 t955-1094: "기지 (0,0)(으)로 가기 … (0,0)에 서면 끝" chosen 343 times at
    // (0.70,0.38), 0.80 tiles from the stand — each walk ended at once with '목표 (0,0) 도착 · 벽 0개 뚫음', and the place
    // choices never came): a walk to a stand was offered while farther than StandArrive (0.7) from it, but the walk itself
    // (TunnelSkill) called 1.2 tiles "arrived". The walk to a stand tile now ends by the distance it is offered by
    // (StandWalkArrive, carried on the choice: AICandidate.digArrive); every other dig target keeps TunnelArrive.
    public const float TunnelArrive = 1.2f;
    public const float StandWalkArrive = StandArrive;
    // The tiles to stand on to pick up a drop at (px, py) on tile (x, y), nearest to it first: the pickup reach covers it from where a walk
    // there ends (DropArrive).
    public static List<(int x, int y)> DropStands(int x, int y, float px, float py, float reach)
    {
        double D((int x, int y) t) => Math.Sqrt((t.x - px) * (t.x - px) + (t.y - py) * (t.y - py));
        var l = new List<(int x, int y)>();
        for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) if (D((x + dx, y + dy)) <= reach - DropArriveLeast) l.Add((x + dx, y + dy));
        l.Sort((a, b) => { int c = D(a).CompareTo(D(b)); return c != 0 ? c : a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x); });
        return l;
    }
    public const float DropArriveLeast = 0.35f;
    // how near its stand (standDist from the drop) a walk to a drop ends
    public static float DropArrive(float standDist, float reach) => Math.Min(StandWalkArrive, Math.Max(DropArriveLeast, reach - standDist));
    public static float WalkArrive(float choiceArrive) => choiceArrive > 0f ? choiceArrive : TunnelArrive;
    // The walk ends before it moves (the body is already "there" for the walk) while the option's rule still says "not there":
    // the band in which offering and arriving disagree. Empty when the two distances are the same.
    public static bool WalkEndsUnarrived(float standDist, float offeredBeyond, float walkArrive) => standDist > offeredBeyond && standDist <= walkArrive;
    // fardest 1 (Core/AIFarDest): rangeR — a goto tile goal whose tile and sides had no walk is there anywhere within it (0: as before)
    public static bool ArrivedAt(float centreDist, float arriveR, float nearestStandDist, float rangeR = 0f) => centreDist <= arriveR || nearestStandDist <= StandArrive || rangeR > 0f && centreDist <= rangeR;
    // 반복오류 2026-11-11 (E, 실기 07:19 t334-364: "goto ore:CopperOre@11,-13" — the ore sat inside the wall, none of its four
    // sides was walkable, and the step had no choice at all ('둘레에 아는 걸을 수 있는 칸 없음'); the model asked for a new plan
    // and went exploring): a place with no stand tile around it is dug toward — the dig walk to the place's own tile, which
    // ends TunnelArrive (1.2) tiles from it. Offered only when ending there is "there" for the step: a goto needs its
    // arrive distance to reach that far (ore / tile / water 1.5; the base and the core, 0.7, have their own stands), a place
    // step is in its area well before.
    public static bool DigInOffered(int stands, bool gotoStep, float arriveR) => stands == 0 && (!gotoStep || arriveR >= TunnelArrive);
    public static string DigInText(string label, string purpose, float dist, int pathTiles, int walls, string blockSummary, float seconds, string edgeText, int x, int y)
        => $"{label}(으)로 파들어가기 — {purpose}. 둘레(네 옆 칸)에 설 수 있는 칸이 없어 벽을 파며 다가감. 여기서 {dist:F0}칸. 아는 길 {pathTiles}칸{(walls > 0 ? $", 부술 {blockSummary}" : ", 부술 벽 0개")}, 예상 약 {seconds:F0}초.{edgeText} ({x},{y})에서 {TunnelArrive:F1}칸 안에 들면 끝.";
    public static string NoStandNoWayText(string label, string why) => $"{label} 둘레에 아는 걸을 수 있는 칸 없음, 파서 다가갈 길도 없음({why})";
    /// <summary>
    /// review-b9-fix2 꼭 1 (HEAD): the walk back into the main base (a place goal in it, the member outside) added no option. goWhy is
    /// what the walk's search wrote: empty — the walk there goes on ("continue": that build is 'walking back', blocked = false, not a
    /// blocked target); else no way there (blocked = true, the fact said as it is).
    /// </summary>
    public static string WalkBackWhy(string goWhy, string item, string label, out bool blocked)
    {
        blocked = !string.IsNullOrEmpty(goWhy);
        return blocked ? $"{item} 놓기: 기지 설계 자리에 놓으려면 먼저 기지 안으로 돌아가야 하는데 {goWhy}"
                       : $"{item} 놓기: 기지 설계 자리에 놓으려고 기지 안({label})으로 돌아가는 중";
    }
    // 가방상자 실기결함 3 (2026-11-10): a place goal at tile:x,y (area radius 3) offered placing only within 3 tiles of the
    // centre; 3.34 tiles away (the AI had stepped aside to place) it offered only the walk to the centre, which its own chests
    // had closed. The place options look searchR tiles around the AI and keep the spots inside the area, so placing is
    // possible from up to areaR + searchR away: look for spots there first (PlaceFromHere), walk only when none is found.
    public static bool PlaceFromHere(float centreDist, float areaR, int searchR) => centreDist <= areaR || areaR > 0f && centreDist <= areaR + searchR;
    // 실기결함 3: the target tile itself is placed last (the live run put a chest on (-40,10) itself, then on all four sides,
    // and nothing could reach the area any more): while more than one is left, an option covering the centre is held back
    // when another option is there.
    public static bool HoldCentre(int left, bool coversCentre, int otherOptions) => left > 1 && coversCentre && otherOptions > 0;
    public static bool Covers(int ax, int ay, int sx, int sy, int x, int y) => x >= ax && x < ax + sx && y >= ay && y < ay + sy;
    // 실기결함 검수 1 F1 (2026-11-10): the place goal's options are the spots its count takes (in the area); from up to
    // areaR + searchR away the look also finds spots outside it — left out, and said when they were all there was
    public static string OutsideOnlyText(string label, float areaR, int outside)
        => $"둘레에서 찾은 놓을 자리 {outside}곳이 모두 {label} 반경 {areaR:F0} 밖이라 목표 개수로 세지 않음 — 영역 안으로 가서 놓아야 함";
    // 실기결함 검수 2 N1 (2026-11-10): standing in the area with no spot in it said "go into the area". Whether part of the area
    // lies beyond the place options' look (anchors within searchR of the AI on both axes, AIPlaceGrid.All): at the area's edge
    // its far side does, and a walk toward the centre may find spots there.
    public static bool AreaBeyondLook(int meX, int meY, int cx, int cy, float areaR, int searchR)
    {
        int r = (int)Math.Ceiling(areaR);
        for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
                if (Math.Sqrt(dx * dx + dy * dy) <= areaR && Math.Max(Math.Abs(cx + dx - meX), Math.Abs(cy + dy - meY)) > searchR) return true;
        return false;
    }
    // N1: the reason when the AI stands in the area, sees all of it and there is no spot in it
    public static string InAreaNoSpotText(string label, float areaR, int filled, string kinds, int outside)
        => $"{label} 반경 {areaR:F0} 안에 놓을 빈자리가 없음(물건으로 찬 칸 {filled}개{(string.IsNullOrEmpty(kinds) ? "" : ": " + kinds)})"
           + (outside > 0 ? $" — 둘레의 영역 밖 자리 {outside}곳은 목표 개수로 세지 않음" : "");
    // 실기결함 3: why no tile of the area is free to stand on (the planner's last reason — "도구 부족 벽 48개" — was not it)
    public static string NoStandText(string label, float areaR, int objects, string kinds)
        => $"{label} 둘레 반경 {areaR:F0} 안에 비어 있는 걸을 수 있는 칸이 없음(물건으로 찬 칸 {objects}개{(string.IsNullOrEmpty(kinds) ? "" : ": " + kinds)})";
    // 가방상자 실기2 [2] (live t2316.2: "칸 (-38,13)(으)로 갈 길 없음(… 도구 부족 벽 48개 …)" — the three nearest stands were
    // free tiles the AI's own chests closed in): the free tiles of the area are there but none is reached on foot.
    public static string UnreachedStandText(string label, float areaR, int free, int objects, string kinds)
        => $"{label} 둘레 반경 {areaR:F0} 안의 빈 칸 {free}곳이 물건으로 둘러싸여 닿지 않음(물건으로 찬 칸 {objects}개{(string.IsNullOrEmpty(kinds) ? "" : ": " + kinds)})";
    // 실기2 [2]: free tiles reached on foot, yet the walk's planner found no way to the nearest `tried` of them (unseen tiles,
    // doors …)
    public static string NoAreaWalkText(string label, float areaR, int reached, int tried)
        => $"{label} 둘레 반경 {areaR:F0} 안의 걸어서 닿아 보이는 빈 칸 {reached}곳{(tried < reached ? $" 중 가까운 {tried}곳" : "")}에 아는 길이 없음";
    // 실기2 [2] / 검수 1 지적 3: the walk-in tries this many reached stands (a failed plan costs ~20-30 ms), or the old count
    public const int AreaWalkTries = 6, OldWalkTries = 3;

    // 가방상자 실기4 결함 3 (placefull t1423-1480: out of view the AI's own 24 chests in the area were read as free tiles — "빈 칸
    // 29곳 중 가까운 6곳에 아는 길이 없음" 72 times, six failed walk plans per build): the tiles of the goal's area that an object
    // was seen on. A tile in view is what is seen now; a tile out of view stays as it was last seen.
    public sealed class AreaSeen
    {
        private (int x, int y) centre; private float radius = -1f;
        private readonly Dictionary<(int x, int y), string> tiles = new Dictionary<(int x, int y), string>();
        public int Count => tiles.Count;
        // another area: nothing is remembered of the last one
        public void For((int x, int y) c, float r) { if (c.x == centre.x && c.y == centre.y && r == radius) return; centre = c; radius = r; tiles.Clear(); }
        public void Clear() { tiles.Clear(); radius = -1f; }
        // p as read now: occupied (by `kind`) or not; out of view nothing is learnt
        public void Note((int x, int y) p, bool inView, bool occupied, string kind) { if (!inView) return; if (occupied) tiles[p] = kind ?? ""; else tiles.Remove(p); }
        public bool Holds((int x, int y) p, out string kind) => tiles.TryGetValue(p, out kind);
    }
    // the verdict "no spot in the area" made standing in it (InAreaNoSpotText, `fullFilled` tiles filled) stays while the
    // area, by what is seen and remembered, holds at least as many filled tiles — away from it too (no walk back into it)
    public static bool KeepFull(bool fullSeen, int fullFilled, int filledNow) => fullSeen && filledNow >= fullFilled;
    // 검수 1 작은 것 3: that verdict is kept only when the whole area lay within the look it was made from. Made at the area's
    // edge with part of it beyond the look (no stand nearer the centre), it says nothing of the far part — away from the area
    // the walk into it is planned as before.
    public static bool FullVerdictLasts(bool areaBeyondLook) => !areaBeyondLook;
    // Area memory keeps lasting objects only — not a tile held only by a critter.
    public static bool LastingObject(bool occupied, bool critterOnly) => occupied && !critterOnly;
    // … the part beyond the look counts as seen when every tile of it holds an object (seen now or remembered, `occupied`):
    // only a tile there that may be free leaves the verdict open
    public static bool AreaBeyondLookFree(int meX, int meY, int cx, int cy, float areaR, int searchR, Func<int, int, bool> occupied)
    {
        int r = (int)Math.Ceiling(areaR);
        for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
                if (Math.Sqrt(dx * dx + dy * dy) <= areaR && Math.Max(Math.Abs(cx + dx - meX), Math.Abs(cy + dy - meY)) > searchR && !occupied(cx + dx, cy + dy)) return true;
        return false;
    }
    // a walk into the area that found no way for the same stands is not planned again for NoWalkKeepSeconds while the AI stays
    // within NoWalkKeepTiles (the build-local plan cache searched the same six stands again on every build)
    public const float NoWalkKeepSeconds = 10f; public const int NoWalkKeepTiles = 2;
    public static bool ReuseNoWalk(bool sameAsk, float secondsAgo, int movedTiles) => sameAsk && secondsAgo >= 0f && secondsAgo < NoWalkKeepSeconds && movedTiles <= NoWalkKeepTiles;
    // 실기2 [2]: the tiles reached on foot from `start` over `free` tiles, within the box lo..hi; at most maxNodes are visited
    public static HashSet<(int x, int y)> WalkReach((int x, int y) start, Func<int, int, bool> free, int loX, int loY, int hiX, int hiY, int maxNodes = 4096)
    {
        var seen = new HashSet<(int x, int y)> { start };
        var queue = new Queue<(int x, int y)>(); queue.Enqueue(start);
        int[] dx = { 1, -1, 0, 0 }, dy = { 0, 0, 1, -1 };
        while (queue.Count > 0 && seen.Count < maxNodes)
        {
            var p = queue.Dequeue();
            for (int i = 0; i < 4; i++)
            {
                var q = (x: p.x + dx[i], y: p.y + dy[i]);
                if (q.x < loX || q.y < loY || q.x > hiX || q.y > hiY || seen.Contains(q) || !free(q.x, q.y)) continue;
                seen.Add(q); queue.Enqueue(q);
            }
        }
        return seen;
    }
    // 실기2 [2]: the stands of the walk into a tile goal's area, nearest to the AI first.
    //  - the area's free tiles reached on foot from the AI's tile (`free`: walkable, no object, no water) — all of them;
    //    before, the three nearest free tiles with one free side, reached or not (the live run's closed pocket)
    //  - none reached (검수 1 지적 1): no conclusion — a wall, a breakable object, a root, a shut door or a way out of the
    //    search box may be what parts them, and the walk's planner digs through walls. fallback: the stands are the free tiles
    //    with a free side as before. objectsOnly: over `passable` (walkable, objects ignored) the area is reached — only
    //    objects part it from the AI (the reason may say so when the planner finds no way either).
    // unreached: the area's free tiles not reached on foot.
    public static List<(int x, int y)> AreaGoStands((int x, int y) me, float meX, float meY, (int x, int y) centre, float areaR, Func<int, int, bool> free, Func<int, int, bool> passable, out int freeTiles, out int unreached, out bool fallback, out bool objectsOnly, int margin = 8)
    {
        int r = (int)Math.Ceiling(areaR);
        var area = new List<(int x, int y)>();
        for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            {
                if (Math.Sqrt(dx * dx + dy * dy) > areaR) continue;
                var p = (x: centre.x + dx, y: centre.y + dy);
                if (free(p.x, p.y)) area.Add(p);
            }
        freeTiles = area.Count;
        int loX = Math.Min(me.x, centre.x - r) - margin, loY = Math.Min(me.y, centre.y - r) - margin, hiX = Math.Max(me.x, centre.x + r) + margin, hiY = Math.Max(me.y, centre.y + r) + margin;
        var reach = WalkReach(me, free, loX, loY, hiX, hiY);
        var res = area.FindAll(p => reach.Contains(p));
        unreached = area.Count - res.Count;
        fallback = res.Count == 0; objectsOnly = false;
        if (fallback)
        {
            res = area.FindAll(p => free(p.x + 1, p.y) || free(p.x - 1, p.y) || free(p.x, p.y + 1) || free(p.x, p.y - 1));
            if (area.Count > 0) { var through = WalkReach(me, passable, loX, loY, hiX, hiY); objectsOnly = area.Exists(p => through.Contains(p)); }
        }
        res.Sort((a, b) => ((a.x - meX) * (a.x - meX) + (a.y - meY) * (a.y - meY)).CompareTo((b.x - meX) * (b.x - meX) + (b.y - meY) * (b.y - meY)));
        return res;
    }

    // 검수 F3: the fact a place goal is taken with when the bag holds fewer than it needs ("" when enough). shape: tiles
    // ground: how many more the place can pick up on its way (not a shape)
    public static string ShortFact(string item, int have, int need, bool shape, int ground = 0)
    {
        if (need <= 0 || have + ground >= need) return "";
        if (ground > 0) return $"가방에 {item} {have}개, 바닥에 {ground}개, {need}개 놓기 — {have + ground}개만 놓임";
        return shape ? $"가방에 {item} {have}개, 놓을 칸 {need}개 — {have}칸만 놓임" : $"가방에 {item} {have}개, {need}개 놓기 — {have}개만 놓임";
    }

    // 검수 F3/F4: where a place goal stands. done: placed (a shape: tiles holding the item), left: still to place (skipped
    // tiles not counted), have: in the bag now.
    public enum PlaceEnd { Going, Done, Short, Stuck }
    public static PlaceEnd EndOf(int done, int left, int have)
    {
        if (left <= 0) return done > 0 ? PlaceEnd.Done : PlaceEnd.Stuck;   // nothing left: all there, or every tile skipped
        if (have <= 0) return done > 0 ? PlaceEnd.Short : PlaceEnd.Stuck;  // the bag ran out after some
        return PlaceEnd.Going;
    }

    // 재검수 N1: the tiles of a shape this goal placed (distinct, on the shape) — tiles that held the item before the
    // goal are not counted (they are skipped when the goal is taken: "이미 놓여 있음")
    public static int ShapePlaced(List<(int x, int y)> shape, List<(int x, int y)> placedAt)
    {
        var on = new HashSet<(int, int)>(shape); var seen = new HashSet<(int, int)>();
        foreach (var p in placedAt) if (on.Contains(p)) seen.Add(p);
        return seen.Count;
    }

    // 재검수 N2: a tile's PlaceSkill that did not start: skip that tile when the tile is why (no spot / stand), else stop
    // the whole batch (the bag, the hand slot: every other tile would fail the same way)
    public enum TileStartFail { Skip, Stop }
    public static TileStartFail OnTileStartFail(bool tileFault) => tileFault ? TileStartFail.Skip : TileStartFail.Stop;

    // 실게임2 P1: the door a walk tries when the game's path search found no way and the plan's sides do not tell (own
    // edge doors and my doors alike): within NearDoorR of the AI, a detour of at most NearDoorExtra over the straight way,
    // the shortest detour first
    public const float NearDoorR = 12f, NearDoorExtra = 12f;
    // 검수 Q1: the own edge doors join that choice only with a plan and when the AI and the target are not both inside
    // (a walk between two inside tiles never goes out through the edge — base-s3's same-side rule); my doors always
    public static bool EdgeDoorsJoin(bool planActive, bool atInside, bool targetInside) => planActive && !(atInside && targetInside);
    public static bool NearDoor((float x, float y) a, (float x, float y) b, List<(int x, int y)> edgeDoors, List<(int x, int y)> myDoors, out (int x, int y) door)
    {
        door = default; float best = float.MaxValue;
        float D(float ax, float ay, float bx, float by) => (float)Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
        float straight = D(a.x, a.y, b.x, b.y);
        foreach (var list in new[] { edgeDoors, myDoors })
            if (list != null)
                foreach (var d in list)
                {
                    float da = D(a.x, a.y, d.x, d.y);
                    if (da > NearDoorR) continue;
                    float c = da + D(d.x, d.y, b.x, b.y);
                    if (c > straight + NearDoorExtra) continue;
                    if (c < best) { best = c; door = d; }
                }
        return best < float.MaxValue;
    }

    // Tilemap vs entity placement check matching PlaceObjectSlot (TileCD on prefab; fallback to !isPseudoTileType without prefab).
    public static bool IsTilemapPlaced(bool hasTileType, bool hasPrefab, bool hasTileCd, bool isPseudoTileType)
    {
        if (!hasTileType) return false;
        return hasPrefab ? hasTileCd : !isPseudoTileType;
    }

    // 실게임2 P3: the tile types whose item goes on water (by name: Core has no TileType) — a bridge
    public static bool TileGoesOnWater(string tileType) => string.Equals(tileType, "bridge", StringComparison.OrdinalIgnoreCase);

    // 실게임3 R-b: may the item go on a walkable (ground) tile? The game (PlacementHandler.Activate) reads
    // canPlaceOnWalkableTiles from the placement prefab's properties: when the placement-settings flag (-975748197) is
    // there, the land flag (1497889171) decides; without settings it is true. A bridge tile (TileGoesOnWater) is water
    // only: the game refused WoodBridge on ground tiles (-12,3)·(-13,3) three presses each (실게임3 t=384) — [관찰]; which
    // game flag makes it so is not read (bridge prefab properties not dumped), so the tile type decides as for water.
    public static bool LandOk(bool hasPlacementSettings, bool hasLandFlag, string tileType) =>
        (!hasPlacementSettings || hasLandFlag) && !TileGoesOnWater(tileType);

    // 실게임3 R-a: which station of the placed kind is the one just placed: not one that stood there before the place
    // (an old anvil 1.4 tiles away was named), the one on the chosen footprint first, else the nearest within maxDist;
    // -1 when none is new.
    public static int NewPlacedIndex(bool[] wasBefore, bool[] onSpot, float[] dist, float maxDist)
    {
        int best = -1; float bd = float.MaxValue;
        for (int i = 0; i < wasBefore.Length; i++)
        {
            if (wasBefore[i] || dist[i] > maxDist) continue;
            float d = onSpot[i] ? -1f : dist[i];
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    // Whether a press put the item down: the bag has fewer than before, or — for a facility (a chest, a pot, a crafting station, a power source) —
    // the game took a placing of this player since the first press on the spot (its placing timer started anew: tookThen → tookNow) and a new one
    // of the item stands there: the bag may have picked up another meanwhile. One another player put there first starts no timer of this one.
    public static bool WentDown(int before, int have, bool facility, int presses, uint tookThen, uint tookNow, Func<bool> stands)
        => have < before || facility && presses > 0 && tookNow != tookThen && stands();

    // the reason a water-only item has no spot in the window (no known water there) — the options' "none" sentence
    public static string WaterOnlyNote(string item, int waterSpots, int searchR) =>
        waterSpots > 0 ? "" : $"{item}은(는) 물 위에만 놓임 — 지금 둘레 {searchR}칸 안에 놓을 수 있는 아는 물 칸이 없음(물가로 가서 놓기: place의 where를 물 근처 칸으로)";
    public static string WaterOnlyNoteShape(string item, int waterSpots) =>
        waterSpots > 0 ? "" : $"{item}은(는) 물 위에만 놓임 — 지금 둘레 #칸 안에 놓을 수 있는 아는 물 칸이 없음(물가로 가서 놓기: place의 where를 물 근처 칸으로)";

    // 실게임2 S-b: the rect / line edge sentence (the bracket belongs to the gap tiles only)
    public static string ShapeEdgeText(SortedDictionary<int, int> perGap, int door, int inside)
    {
        var parts = new List<string>();
        var gaps = new List<string>();
        if (perGap != null) foreach (var kv in perGap) gaps.Add($"{kv.Value}칸이 둘레 틈 {kv.Key} 위");
        if (gaps.Count > 0) parts.Add(string.Join(", ", gaps) + "(틈 위에 걷지 못하는 것을 놓으면 그 틈을 메움)");
        if (door > 0) parts.Add("1칸이 둘레 문 자리");
        if (inside > 0) parts.Add($"{inside}칸이 기지 안쪽");
        return parts.Count == 0 ? "" : "그중 " + string.Join(", ", parts);
    }

    // 검수 E2: the doors on a dig plan's route ("(x,y)" each), or null
    public static string DoorsOnText(List<string> doors) =>
        doors == null || doors.Count == 0 ? null : $"계획 길은 문 {string.Join(" ", doors)}를 지남(열기→지나기→닫기; 게임 길찾기가 다른 길을 찾으면 그 길로 감)";

    // the skipped tiles of a shape, grouped by why (실게임 D3: every reason is said, with its count and up to `perWhy`
    // tiles; the rest of a reason's tiles counted)
    public static string SkippedText(List<(int x, int y, string why)> skipped, int perWhy = 3)
    {
        if (skipped == null || skipped.Count == 0) return "";
        var order = new List<string>(); var by = new Dictionary<string, List<(int x, int y)>>();
        foreach (var s in skipped)
        {
            string w = s.why ?? "";
            if (!by.TryGetValue(w, out var l)) { by[w] = l = new List<(int, int)>(); order.Add(w); }
            l.Add((s.x, s.y));
        }
        var parts = new List<string>();
        foreach (var w in order)
        {
            var l = by[w];
            var tiles = new List<string>();
            for (int i = 0; i < l.Count && i < perWhy; i++) tiles.Add($"({l[i].x},{l[i].y})");
            parts.Add($"{w} {l.Count}칸 {string.Join(" ", tiles)}{(l.Count > perWhy ? $" 외 {l.Count - perWhy}칸" : "")}");
        }
        return $"건너뛴 칸 {skipped.Count}개: {string.Join("; ", parts)}";
    }

    // the end sentence of a place goal (Done or Short). need: what the goal asked (a shape: its tiles)
    public static string EndText(string item, string label, PlaceEnd end, int done, int need, bool shape, int skippedN, string skippedText)
    {
        string unit = shape ? "칸" : "개";
        string head = shape ? $"{label}의 {need}칸 중 {done}칸에 {item} 놓음" : $"{item} {done}개 놓음({label})";
        string tail = end == PlaceEnd.Short ? $" — 가방에 {item}이(가) 떨어져 {Math.Max(0, need - done - skippedN)}{unit} 못 놓음" : "";
        return head + tail + (string.IsNullOrEmpty(skippedText) ? "" : " · " + skippedText);
    }

    // Keeps items within maxChars (each item's text length + 3 for quotes and comma), in order, counting dropped items.
    public static List<string> CapChars(List<string> items, int maxChars, out int dropped)
        => CapChars(items, x => x, maxChars, out dropped);

    public static List<T> CapChars<T>(List<T> items, Func<T, string> textOf, int maxChars, out int dropped)
    {
        var res = new List<T>(); dropped = 0; int used = 0;
        if (items == null) return res;
        foreach (var x in items)
        {
            int len = (textOf(x) ?? "").Length + 3;
            if (used + len <= maxChars) { res.Add(x); used += len; } else dropped++;
        }
        return res;
    }

    // can_do.craft groups kept within maxChars (the group names and the item texts); what does not fit is counted in more
    public static List<(string where, List<string> items)> CapGroups(List<(string where, List<string> items)> groups, Func<string, string, string> textOf, int maxChars, ref int more)
    {
        var res = new List<(string, List<string>)>(); int used = 0;
        foreach (var g in groups)
        {
            var items = new List<string>();
            int head = g.where.Length + 6;
            foreach (var x in g.items)
            {
                int len = (textOf != null ? textOf(g.where, x) : x ?? "").Length + 3 + (items.Count == 0 ? head : 0);
                if (used + len <= maxChars) { items.Add(x); used += len; } else more++;
            }
            if (items.Count > 0) res.Add((g.where, items));
        }
        return res;
    }

    // rect / line tiles in row order (x then y), deduplicated
    // Coordinate arithmetic is lazy: a million-tile request does not allocate a million entries.
    public sealed class ShapeTileView : IReadOnlyList<(int x, int y)>
    {
        private readonly long _x, _y, _width;
        public int Count { get; }
        public ShapeTileView(PlaceRef r)
        {
            if (r == null || !r.IsShape) return;
            long count = ShapeCount(r);
            if (count > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(r), "shape exceeds integer work-count representation");
            _x = Math.Min(r.X, r.X2); _y = Math.Min(r.Y, r.Y2);
            _width = (long)Math.Max(r.X, r.X2) - _x + 1;
            Count = (int)count;
        }
        public (int x, int y) this[int i]
        {
            get { if (i < 0 || i >= Count) throw new ArgumentOutOfRangeException(nameof(i)); return ((int)(_x + i % _width), (int)(_y + i / _width)); }
        }
        public IEnumerator<(int x, int y)> GetEnumerator() { for (long i = 0; i < Count; i++) yield return this[(int)i]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    public static ShapeTileView ShapeTiles(PlaceRef r) => new ShapeTileView(r);
    public static bool ShapeContains(PlaceRef r, int x, int y) => r != null && r.IsShape && x >= Math.Min(r.X,r.X2) && x <= Math.Max(r.X,r.X2) && y >= Math.Min(r.Y,r.Y2) && y <= Math.Max(r.Y,r.Y2);

    private static bool Ints(string s, int n, out int[] v)
    {
        v = new int[n];
        var p = s.Split(',');
        if (p.Length != n) return false;
        for (int i = 0; i < n; i++) if (!int.TryParse(p[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v[i])) return false;
        return true;
    }

    // The report's places (§2.6): fixed lines first, then my objects (MineMax), others' stations (OtherMax), the nearest
    // ore of each kind (OreKinds), the nearest water (WaterMax), nearest first in each group, PlacesMax lines in all.
    // more: what did not fit, by group (ore, station, …).
    public const int PlacesChars = int.MaxValue;        // §2.6 / 검수 보고 길이: the places list in characters (the rest counted in more)
    // 보고 줄이기 M1 (slim, AITestSwitches.ReportSlim; Core/AIReportSlim): ore keeps the nearest SlimOreNear of each
    // kind and water the nearest SlimWaterNear, each cut kind with a count line at the end of the list (more counts
    // them as before). slim false: the list as before.
    public const int SlimOreNear = 6, SlimWaterNear = 3;
    public static List<string> Pick(List<PlaceLine> lines, out Dictionary<string, int> more, int maxChars = PlacesChars, bool slim = false, Func<PlaceLine, string> format = null)
    {
        if (slim) return PickSlim(lines, out more, maxChars, format);
        var mo = new Dictionary<string, int>(); more = mo;
        var res = new List<string>();
        int used = 0;
        var byGroup = new Dictionary<string, List<PlaceLine>>();
        foreach (var l in lines) { if (!byGroup.TryGetValue(l.Group, out var g)) byGroup[l.Group] = g = new List<PlaceLine>(); g.Add(l); }
        foreach (var g in byGroup.Values) g.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        void Take(string group, int cap, bool perSub)
        {
            if (!byGroup.TryGetValue(group, out var g)) return;
            var subs = new HashSet<string>();
            int n = 0;
            foreach (var l in g)
            {
                if (res.Count < PlacesMax && n < cap && (!perSub || !subs.Contains(l.Sub ?? "")))
                {
                    string txt = l.Text ?? (format != null ? format(l) : null);
                    int len = (txt ?? "").Length + 3;
                    if (used + len <= maxChars)
                    {
                        if (perSub) subs.Add(l.Sub ?? "");
                        res.Add(txt); n++; used += len;
                        continue;
                    }
                }
                string k = group == "mine" || group == "other" ? (l.Sub ?? group) : group;
                mo.TryGetValue(k, out int c);
                mo[k] = c + 1;
            }
        }
        Take("fixed", int.MaxValue, false);
        Take("mine", MineMax, false);
        Take("other", OtherMax, false);
        Take("ore", OreKinds, false);
        Take("water", WaterMax, false);
        return res;
    }

    private static List<string> PickSlim(List<PlaceLine> lines, out Dictionary<string, int> more, int maxChars, Func<PlaceLine, string> format)
    {
        var mo = new Dictionary<string, int>(); more = mo;
        var res = new List<string>();
        var tail = new List<string>();
        int used = 0;
        var byGroup = new Dictionary<string, List<PlaceLine>>();
        foreach (var l in lines) { if (!byGroup.TryGetValue(l.Group, out var g)) byGroup[l.Group] = g = new List<PlaceLine>(); g.Add(l); }
        foreach (var g in byGroup.Values) g.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        // perSubCap: the nearest that many of each Sub (ore kinds); the cut ones of each Sub counted for its line
        void Take(string group, int cap, int perSubCap, Func<string, int, int, string> line)
        {
            if (!byGroup.TryGetValue(group, out var g)) return;
            var subOrder = new List<string>();
            var subAll = new Dictionary<string, int>(); var subKept = new Dictionary<string, int>();
            int n = 0;
            foreach (var l in g)
            {
                string sub = l.Sub ?? "";
                if (!subAll.ContainsKey(sub)) { subOrder.Add(sub); subAll[sub] = 0; subKept[sub] = 0; }
                subAll[sub]++;
                if (res.Count < PlacesMax && n < cap && subKept[sub] < perSubCap)
                {
                    string txt = l.Text ?? (format != null ? format(l) : null);
                    int len = (txt ?? "").Length + 3;
                    if (used + len <= maxChars)
                    {
                        res.Add(txt); n++; used += len; subKept[sub]++;
                        continue;
                    }
                }
                string k = group == "mine" || group == "other" ? (l.Sub ?? group) : group;
                mo.TryGetValue(k, out int c);
                mo[k] = c + 1;
            }
            if (line != null) foreach (var sub in subOrder) if (subKept[sub] < subAll[sub]) tail.Add(line(sub, subAll[sub], subKept[sub]));
        }
        Take("fixed", int.MaxValue, int.MaxValue, null);
        Take("mine", MineMax, int.MaxValue, null);
        Take("other", OtherMax, int.MaxValue, null);
        Take("ore", OreKinds, SlimOreNear, (sub, all, kept) => $"(ore:{sub} {all}곳 중 가까운 {kept}곳만 실음 — 나머지는 기억 검색으로)");
        Take("water", WaterMax, SlimWaterNear, (sub, all, kept) => $"(아는 물 {all}칸 중 가까운 {kept}칸만 실음 — 나머지는 기억 검색으로)");
        res.AddRange(tail);
        return res;
    }

    // can_do.craft grouped by where it is made: each item keeps the place with the highest material readiness (2 > 1 > 0, ties keep first);
    // within each group ready items come first, then partial, then none; at most `max` in all, the rest counted in more.
    public static List<(string where, List<string> items)> CraftGroups(List<(string where, string item, int have)> rows, int max, out int more)
    {
        more = 0;
        var best = new Dictionary<string, (string where, int have, int idx)>(StringComparer.Ordinal);
        var order = new List<string>();
        var whereSeen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (whereSeen.Add(r.where)) order.Add(r.where);
            if (!best.TryGetValue(r.item, out var cur) || r.have > cur.have)
                best[r.item] = (r.where, r.have, i);
        }
        var g = new Dictionary<string, List<(string text, int have, int i)>>(StringComparer.Ordinal);
        foreach (var kv in best)
        {
            if (!g.TryGetValue(kv.Value.where, out var l)) g[kv.Value.where] = l = new List<(string, int, int)>();
            l.Add((kv.Key, kv.Value.have, kv.Value.idx));
        }
        var res = new List<(string, List<string>)>();
        int total = 0;
        foreach (var w in order)
        {
            if (!g.TryGetValue(w, out var l)) continue;
            l.Sort((a, b) => a.have != b.have ? b.have.CompareTo(a.have) : a.i.CompareTo(b.i));   // have: 2 all, 1 some, 0 none
            var items = new List<string>();
            foreach (var x in l) { if (total < max) { items.Add(x.text); total++; } else more++; }
            if (items.Count > 0) res.Add((w, items));
        }
        return res;
    }

    // §2.10: what placing on an edge tile does (Unity-free; the game side gives the tile's marks). "" when nothing.
    // gap: 1-based gap number (0 = no gap tile); openLeft: open tiles of that gap now (this one included); doorSpot: the
    // plan's door spot; doorSide: beside the door spot; walkable: the item is a walkable tile (floor, bridge); isDoor: the
    // item is a door; standOutside: the option's stand is off the inside; doorNow: an own edge door to come in by "(x,y)"
    // or null.
    public static string EdgeFact(int gap, int openLeft, bool doorSpot, bool doorSide, bool walkable, bool isDoor, bool standOutside, string doorNow)
    {
        if (walkable) return gap > 0 || doorSpot ? $"둘레 틈 칸 위 — 둘레는 그대로 열림" : "";
        if (doorSpot) return isDoor ? "둘레 문 자리에 문 달기" : "둘레 문 자리를 막음 — 문을 달 곳이 없어짐";
        if (gap > 0)
        {
            if (isDoor) return $"둘레 틈 {gap}에 문 — 양옆이 벽이어야 놓임";
            if (openLeft <= 1)
                return standOutside
                    ? (doorNow != null ? $"둘레 틈 {gap}의 마지막 칸 — 바깥에서 닫음, 둘레 문 {doorNow}로 드나듦" : $"둘레 틈 {gap}의 마지막 칸 — 바깥에서 닫음, 둘레에 문 없음, 들어가려면 벽 하나를 부숴야 함")
                    : $"둘레 틈 {gap}의 마지막 칸 — 안쪽에서 닫음(둘레가 닫힘)";
            return $"둘레 틈 {gap}을(를) 메움(남은 틈 칸 {openLeft - 1})";
        }
        if (doorSide) return "둘레 문 옆 칸(문은 양옆이 벽일 때만 놓임)";
        return "";
    }
}
