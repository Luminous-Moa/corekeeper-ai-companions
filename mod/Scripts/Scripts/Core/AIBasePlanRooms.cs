// Offline base-plan tools. A site is one usable piece of a plan, checked together with its perimeter.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Site = AIBasePlanTools.BoundarySiteCandidate;
using Tile = System.ValueTuple<int, int>;

public static class AIBasePlanRooms
{
    public static string Describe(BasePlanContext ctx, int count, string use, string nearGroup, int limit, bool expandOnly)
    {
        string title = expandOnly ? "find_sites(kind=expand" : "find_sites(kind=boundary";
        if (ctx?.Grid?.A == null) return title + ") 지도 없음\n";
        var survey = new Survey(ctx, count, use ?? "", nearGroup ?? "");
        return survey.Describe(title, Math.Max(1, Math.Min(20, limit)), expandOnly);
    }

    static string Rects(IEnumerable<(int x, int y)> tiles) => AIBasePlanMap.Rects(AIBasePlanRules.ToRectangles(tiles));
    static string Point((int x, int y) t) => $"[{t.x},{t.y}]";
    static string Heading(Site site) => AIBasePlanPerimeter.Describe(site).Replace(AIBasePlanPerimeter.Fields(site), "").Trim();
    static (int x, int y) Shift((int x, int y) t, char dir, int d = 1)
        => (t.x + d * BasePlanRow.Dx(dir), t.y + d * BasePlanRow.Dy(dir));
    static (int x, int y) Along((int x, int y) t, char front, int d)
        => BasePlanRow.Dx(front) == 0 ? (t.x + d, t.y) : (t.x, t.y + d);
    static char Opposite(char dir) => "SNWE"["NSEW".IndexOf(dir)];

    // Compute geometric keys once. Equal keys keep the order of the original scan.
    static IEnumerable<T> Ranked<T, TKey>(IEnumerable<T> source, Func<T, TKey> key) where TKey : struct, IComparable<TKey>
    {
        var entries = source.Select((item, index) => (item, index, rank: key(item))).ToList();
        entries.Sort((a, b) =>
        {
            int c = a.rank.CompareTo(b.rank);
            return c != 0 ? c : a.index.CompareTo(b.index);
        });
        return entries.Select(e => e.item);
    }

    sealed class Piece
    {
        public readonly List<BasePlanRow> Rows = new List<BasePlanRow>();
        public readonly HashSet<(int x, int y)> Work = new HashSet<Tile>();
        public readonly HashSet<(int x, int y)> Aisle = new HashSet<Tile>();
        public readonly HashSet<(int x, int y)> Dig = new HashSet<Tile>();
        public (int x, int y) Start, End;
        public int Width, Length, Steps, Before, Back, Existing, Demand, Supplied, Near, User, Extended;
        public int Supplies, Outside, Through, NextToWork, Detour, CornerCuts;
        public double Walk;
        public bool Corridor => Rows.Count == 0;
        public bool Supplement;
        public string Direction;
        public List<AreaObject> Around;
        public string Zone => Rows.Count > 0 && Rows[0].Kind == "chest" ? "store" : "craft";

        public void AddRow((int x, int y) from, (int x, int y) to, string kind, char front)
        {
            var row = new BasePlanRow { Zone = kind == "chest" ? "store" : "craft", Kind = kind,
                X0 = from.x, Y0 = from.y, X1 = to.x, Y1 = to.y, Front = front };
            Rows.Add(row);
            Work.UnionWith(row.Tiles());
        }

        public string Fields(HashSet<Tile> userWalls)
        {
            var zones = new List<string>();
            var digs = new List<string>();
            void ZoneFields(string id, HashSet<Tile> tiles)
            {
                if (tiles.Count == 0) return;
                zones.Add($"{{\"id\":\"{id}\",\"kind\":\"{id}\",\"rects\":{Rects(tiles)}}}");
                foreach (bool allow in new[] { false, true })
                {
                    var cut = tiles.Where(t => Dig.Contains(t) && userWalls.Contains(t) == allow).ToList();
                    if (cut.Count != 0)
                        digs.Add($"{{\"for\":\"{id}\",\"rects\":{Rects(cut)},\"user_walls\":{(allow ? "true" : "false")}}}");
                }
            }
            ZoneFields(Zone, Work);
            ZoneFields("path", Aisle);
            var rows = Rows.ConvertAll(r => $"{{\"zone\":\"{r.Zone}\",\"kind\":\"{r.Kind}\",\"from\":[{r.X0},{r.Y0}],\"to\":[{r.X1},{r.Y1}],\"front\":\"{r.Front}\"}}");
            return $"\"zones\":[{string.Join(",", zones)}],\"rows\":[{string.Join(",", rows)}],\"digs\":[{string.Join(",", digs)}]";
        }
    }

    sealed class Survey
    {
        readonly BasePlanContext ctx;
        readonly BasePlanGrid g;
        readonly int count, requested, target;
        readonly string group, primary, secondary, noDig;
        readonly bool pathOnly, allowLink, explicitRoom;
        readonly List<PlanMoveObject> moveObjects;
        readonly Dictionary<string, int> demand = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly Dictionary<string, int> moves = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly List<(int x, int y, string group)> stocked = new List<(int, int, string)>();
        readonly HashSet<(int x, int y)> open = new HashSet<Tile>(), free = new HashSet<Tile>();
        readonly HashSet<(int x, int y)> wall = new HashSet<Tile>(), userWall = new HashSet<Tile>();
        readonly HashSet<Tile> activity = new HashSet<Tile>(), keepOpen = new HashSet<Tile>();
        readonly HashSet<(int x, int y)> pending;
        readonly Dictionary<(Tile tile, string group), (int real, int matches)> supply = new Dictionary<(Tile, string), (int, int)>();
        readonly List<Piece> rooms = new List<Piece>(), links = new List<Piece>(), chosen = new List<Piece>();
        readonly List<string> results = new List<string>();
        readonly HashSet<string> used = new HashSet<string>(StringComparer.Ordinal);
        readonly DigContext digContext;
        AIBasePlanAccess home;
        Site homeSite;
        Piece basis;
        string problem = "";
        int trials, boundaries;

        public Survey(BasePlanContext context, int minimum, string use, string nearGroup)
        {
            ctx = context;
            g = ctx.Grid;
            requested = Math.Max(0, minimum);
            group = nearGroup;
            pathOnly = use == "path";
            allowLink = pathOnly || use == "" && group == "";
            explicitRoom = !pathOnly && (requested > 0 || use != "" || group != "");
            pending = AIBasePlanFlow.OpenDigTiles(g.In.NoDig ? null : g.In.Previous);
            noDig = g.In.FirstDesign ? "첫 설계" : g.In.NoDig ? "캐기 꺼짐" :
                g.In.DigFacts == null ? "캐기 사실 없음" : !g.In.DigFacts.Ready ? g.In.DigFacts.MissingText : "";
            if (noDig == "") digContext = AIBaseDigRules.Context(g.In, g.In.DigFacts);

            void Need(string item, bool moving)
            {
                string kind = AIBasePlanRules.KindOf(item) == "store" ? "chest" :
                    ctx.Ask.RowKindOf?.Invoke(item) ?? AIBasePlanRules.RowKindByName(item);
                demand[kind] = Wanted(kind) + 1;
                if (moving) moves[kind] = moves.TryGetValue(kind, out int n) ? n + 1 : 1;
            }
            foreach (var t in g.In.ToPlace) if (t.w == 1 && t.h == 1) Need(t.item, false);
            moveObjects = g.In.Move ? AIBasePlanMove.Objects(g) : new List<PlanMoveObject>();
            foreach (var m in moveObjects)
                if (m.Movable && m.Misfit.Count > 0 && m.W == 1 && m.H == 1) Need(m.Obj.id, true);
            var kinds = new[] { "make", "smelt", "cook", "station", "chest" };
            primary = use == "store" ? "chest" : Array.IndexOf(AIBasePlanRules.RowKinds, use) >= 0 ? use :
                kinds.Where(k => use != "craft" || k != "chest").OrderByDescending(Wanted).First();
            secondary = primary;
            if ((use == "" || use == "craft") && primary != "chest")
                secondary = kinds.Where(k => k != "chest" && k != primary && Wanted(k) > 0)
                    .OrderByDescending(Wanted).FirstOrDefault() ?? primary;
            target = Wanted(primary) + (secondary == primary ? 0 : Wanted(secondary));
            count = requested > 0 ? requested : pathOnly || target == 0 ? 3 : Math.Min(3, Wanted(primary));
            foreach (var c in ctx.RealChests)
            {
                bool known = ctx.ChestStockAt.TryGetValue((c.x, c.y), out var s) && s.Opened && s.Total > 0;
                stocked.Add((c.x, c.y, known ? c.group : ""));
            }
        }

        int Wanted(string kind) => demand.TryGetValue(kind, out int n) ? n : 0;

        int Missing(string kind) => Math.Max(0, Wanted(kind) -
            (basis == null ? 0 : basis.Rows.Where(r => r.Kind == kind).Sum(r => r.Tiles().Count)));

        string Direction(Piece p)
        {
            var tiles = p.Dig.Count > 0 ? p.Dig : p.Work;
            long dx = tiles.Sum(t => (long)t.x - g.A.baseX);
            long dy = tiles.Sum(t => (long)t.y - g.A.baseY);
            if (dx == 0 && dy == 0) return "중앙";
            // Compare the projection onto the nearest diagonal with that onto the nearest axis.
            long x = Math.Abs(dx), y = Math.Abs(dy), major = Math.Max(x, y);
            string horizontal = dx > 0 ? "동" : "서", vertical = dy > 0 ? "북" : "남";
            if ((x + y) * (x + y) > 2 * major * major) return vertical + horizontal;
            return x > y ? horizontal : vertical;
        }

        public string Describe(string title, int limit, bool expandOnly)
        {
            if (expandOnly && noDig != "") return title + $") {noDig} · 굴착 후보 없음\n";
            ReadTiles();
            var current = ctx.NoDigOptions;
            if (current.Count > 0) Current(current[0], !expandOnly);
            if (noDig == "" && results.Count < limit && wall.Count != 0)
            {
                bool compareRooms = !pathOnly && (expandOnly || explicitRoom || target > 0 && (basis == null || basis.Demand < target));
                if (compareRooms && count <= AIBasePlanRules.MaxRowTiles)
                {
                    Rooms();
                    TryPieces(rooms, limit, 3);
                }
                if (allowLink && results.Count < limit)
                {
                    TryPieces(Galleries(), limit, 2);
                    var gallery = chosen.Find(p => p.Around != null && p.Width == 1);
                    if (expandOnly && results.Count < limit && gallery != null)
                        TryPieces(SteppedGallery(gallery), limit, 1);
                }
                if (compareRooms && results.Count < limit)
                {
                    if (basis != null && basis.Demand < target)
                        TryPieces(Supplements(), limit, 2);
                    TryPieces(OtherRooms(), limit, 2);
                }
                if (allowLink && results.Count < limit)
                {
                    Corridors();
                    TryPieces(links, limit, 2);
                    if (pathOnly) TryPieces(links.Where(p => !chosen.Exists(q => q.Width == p.Width)), limit, 2);
                }
                if (compareRooms || pathOnly)
                    while (results.Count < limit)
                    {
                        int old = results.Count;
                        TryPieces(pathOnly ? links.Where(Different) : OtherRooms(), limit, 2);
                        if (results.Count == old) break;
                    }
            }
            if (!expandOnly)
                for (int i = 1; i < current.Count && results.Count < limit; i++) Current(current[i]);
            var sb = new StringBuilder(title);
            string length = requested > 0 ? count.ToString(CultureInfo.InvariantCulture) : "자동";
            sb.Append($", use={(pathOnly ? "path" : primary)}, count={length}) {results.Count}건 · 독립된 부분안 · 방향은 기지에서 굴착 중심(현 지형은 자리 중심)\n");
            if (!pathOnly)
            {
                var needs = new List<string>();
                foreach (var k in demand.Keys.OrderByDescending(Wanted).ThenBy(k => k, StringComparer.Ordinal))
                {
                    int moving = moves.TryGetValue(k, out int n) ? n : 0;
                    needs.Add($"{k} {Wanted(k) - moving}+{moving}");
                }
                sb.Append(needs.Count == 0 ? "전달된 1×1 수요 없음" :
                    "1×1 새 수요+이전 대상 " + string.Join(", ", needs) + " · 자리 수 비교(이전·전력 별도)");
                if (basis != null)
                    sb.Append(" · 현 지형 비교안 " + Capacity(basis));
                sb.Append('\n');
            }
            for (int i = 0; i < results.Count; i++) sb.Append($"#{i + 1} {results[i]}\n");
            if (results.Count == 0 || results.Count < limit && (expandOnly || noDig != "" || basis == null || basis.Demand < target))
            {
                string crossing = results.Count == 0 && current.Count == 0 ? RangeCrossing() : null;
                string why = crossing ?? (noDig != "" ? noDig : problem != "" ? problem :
                    wall.Count == 0 ? "이어 캘 수 있는 벽 없음" : "검사한 범위에서 다른 길이·동선·마감 조합 미확인");
                sb.Append($"- {why}{(results.Count == 0 && expandOnly ? " · 굴착 후보 없음" : "")}\n");
            }
            return sb.ToString();
        }

        string Capacity(Piece p)
        {
            var parts = new List<string>();
            foreach (string kind in new[] { primary, secondary }.Distinct())
            {
                var lengths = p.Rows.Where(r => r.Kind == kind).Select(r => r.Tiles().Count).ToList();
                int seats = lengths.Sum(), want = Wanted(kind);
                string use = seats < want ? $"부족 {want - seats}" : seats > want ? $"여유 {seats - want}" : "일치";
                parts.Add($"{kind} {(seats == 0 ? "0" : string.Join("+", lengths))}칸/{want} {use}");
            }
            return string.Join(" · ", parts);
        }

        static bool Landmark(AreaObject o) => o.kind == "core" || o.id == "TheCore" || o.kind == "statue";

        string RangeCrossing()
        {
            if (g.In.Range == null) return null;
            var fixedTiles = new Dictionary<(int x, int y), string>();
            foreach (var t in g.In.Wires) fixedTiles[t] = "전선";
            foreach (var t in g.In.AncientWires) fixedTiles[t] = "고대 전선";
            foreach (var o in g.A.objects)
                if (Landmark(o))
                    foreach (var t in o.tiles) fixedTiles[t] = o.kind == "statue" ? "석상" : "코어";

            bool Interior((int x, int y) t) => g.InRange(t.x, t.y) || g.In.Dug.Contains(t) || pending.Contains(t);
            foreach (var t in Ranked(fixedTiles.Keys, point => point))
            {
                if (!g.InPlan(t.x, t.y) || !Interior(t)) continue;
                foreach (char dir in "NSEW")
                {
                    var n = Shift(t, dir);
                    if (!g.InPlan(n.x, n.y) || Interior(n) || !fixedTiles.TryGetValue(n, out var outside)) continue;
                    return $"저장 범위 안쪽 {fixedTiles[t]} {Point(t)}과 바깥쪽 {outside} {Point(n)}이 맞닿음 · 기지 범위를 다시 확인할 필요가 있음";
                }
            }
            return null;
        }

        bool Different(Piece p) => !chosen.Exists(q =>
            p.Corridor == q.Corridor && p.Dig.Count(q.Dig.Contains) * 2 >= Math.Min(p.Dig.Count, q.Dig.Count));

        IEnumerable<Piece> OtherRooms()
        {
            return Ranked(rooms.Where(Different), p => (
                p.User != 0, chosen.Exists(q => !q.Corridor && q.Direction == p.Direction),
                chosen.Exists(q => !q.Corridor && q.Work.Count == p.Work.Count), p.Outside > 0,
                -(p.Zone == "store" ? p.Demand : Math.Min(p.Demand, p.Supplied)),
                -(double)p.Near / p.Work.Count, p.Dig.Count, p.Walk));
        }

        // Unlike a free-standing room, a supplement must replay together with the current-floor rows.
        IEnumerable<Piece> Supplements()
        {
            int first = Missing(primary), other = primary == secondary ? 0 : Missing(secondary);
            string single = first >= other ? primary : secondary;
            int Added(Piece p)
            {
                if (p.Rows.Count == 1) return Math.Min(p.Length, Math.Max(first, other));
                if (primary == secondary) return Math.Min(p.Work.Count, first);
                return p.Rows.Sum(r => Math.Min(r.Tiles().Count, r.Kind == primary ? first : other));
            }
            var extra = Ranked(rooms.Where(p => p.Zone == basis.Zone && !p.Work.Overlaps(basis.Work) &&
                !p.Work.Overlaps(basis.Aisle) && !p.Aisle.Overlaps(basis.Work)),
                p => (p.User != 0, p.Outside > 0, -Added(p), -(double)p.Near / p.Work.Count, p.Dig.Count, p.Work.Count, p.Walk));
            foreach (var p in extra)
            {
                var joined = new Piece { Start = p.Start, End = p.End, Width = Math.Min(p.Width, basis.Width),
                    Length = p.Length, Steps = p.Steps, Supplement = true, User = p.User, Outside = p.Outside,
                    Existing = basis.Work.Count + p.Existing };
                joined.Rows.AddRange(basis.Rows);
                joined.Work.UnionWith(basis.Work);
                foreach (var r in p.Rows)
                    joined.AddRow((r.X0, r.Y0), (r.X1, r.Y1), p.Rows.Count == 1 ? single : r.Kind, r.Front);
                joined.Aisle.UnionWith(basis.Aisle);
                joined.Aisle.UnionWith(p.Aisle);
                joined.Dig.UnionWith(p.Dig);
                Measure(joined, home.Indoors);
                if (joined.Demand > basis.Demand) yield return joined;
            }
        }

        void ReadTiles()
        {
            var candidates = new List<Tile>();
            var b = AIBasePlanSpace.Box(g);
            var prev = g.In.Previous;
            var reserved = new HashSet<Tile>();
            if (prev != null) foreach (var r in prev.Rows) if (r != null) reserved.UnionWith(r.Tiles());
            foreach (var o in g.A.objects)
                if (AIBasePlanAccess.Facility(o) && !moveObjects.Exists(m => m.Obj == o && m.Movable && m.Misfit.Count > 0))
                    foreach (var t in o.tiles)
                        foreach (char dir in "NSEW") activity.Add(Shift(t, dir));
            for (int y = b.y0; y <= b.y1; y++)
                for (int x = b.x0; x <= b.x1; x++)
                {
                    if (!g.InPlan(x, y)) continue;
                    var t = (x, y);
                    char c = g.At(x, y);
                    if (c == 'p' || c == 'd' || c == 'D')
                        foreach (char dir in "NSEW") activity.Add(Shift(t, dir));
                    if (c == 'p' || c == 'd' || c == 'D' || reserved.Contains(t) ||
                        prev != null && prev.Zones.Exists(z => z.Kind == "farm" && z.ContainsUsable(x, y))) continue;
                    if (AIBasePlanMap.IsWall(c))
                    {
                        if (pending.Contains(t)) continue;
                        if (digContext != null && (AIBasePlanMap.IsMaterial(c) || c == 'U' || c == 'B'))
                        {
                            candidates.Add(t);
                            if (prev != null && prev.KeepsOpen(x, y)) keepOpen.Add(t);
                        }
                        continue;
                    }
                    if (!g.InRange(x, y) && !g.In.Dug.Contains(t) || !g.Walkable(x, y)) continue;
                    open.Add(t);
                    bool alreadyDug = g.In.Dug.Contains(t) && c == 'g' &&
                        Math.Abs(x - g.A.baseX) + Math.Abs(y - g.A.baseY) > 1;
                    if ((AIBasePlanSpace.Free(g, x, y) || alreadyDug) && !g.ObjAt.ContainsKey(t) &&
                        !g.In.Wires.Contains(t) && !g.In.AncientWires.Contains(t) && !g.In.WalkablePowerTiles.Contains(t) &&
                        (prev == null || !prev.KeepsOpen(x, y))) free.Add(t);
                }
            if (candidates.Count == 0) return;
            // A coarse screen only. Each whole job, including a supplied DigFilter, is checked again below.
            var skips = new List<BasePlanSkip>();
            digContext.NoCap = true;
            wall.UnionWith(AIBaseDigRules.Filter(digContext)(g, candidates, skips,
                (x, y) => g.At(x, y) == 'U' || g.At(x, y) == 'B', userWall));
            if (wall.Count == 0 && skips.Count > 0) Problem(skips[0]);
        }

        void Problem(BasePlanSkip skip) => problem = $"[{skip.X},{skip.Y}] {skip.Why}";

        string Preferred(string kind) => group != "" ? group : kind == "chest" ? "" : AIBasePlanNear.GroupOf(kind);

        (int real, int matches) Supply((int x, int y) t, string preferred)
        {
            if (!supply.TryGetValue((t, preferred), out var n))
            {
                AIBasePlanSpace.CountNearRealChests(stocked, t.x, t.y, preferred, out int real, out int matches);
                supply[(t, preferred)] = n = (real, matches);
            }
            return n;
        }

        void Measure(Piece p, Dictionary<Tile, int> distances)
        {
            int total = 0;
            int first = 0, other = 0;
            foreach (var r in p.Rows)
            {
                string preferred = Preferred(r.Kind);
                foreach (var t in r.Tiles())
                {
                    if (r.Kind == primary) first++; else other++;
                    var near = Supply(t, preferred);
                    if (near.real > 0) p.Supplied++;
                    if (near.matches > 0 || group == "" && r.Kind == "make" && Supply(t, AIBasePlanNear.Block).matches > 0)
                        p.Near++;
                    p.Supplies += near.real;
                    if (wall.Contains(t)) p.Dig.Add(t);
                    var front = Shift(t, r.Front);
                    if (activity.Contains(front)) p.Through++;
                    if (distances.TryGetValue(front, out int distance)) total += distance;
                    else total += p.Steps + Math.Abs(t.x - p.Start.x) + Math.Abs(t.y - p.Start.y);
                    foreach (char dir in "NSEW")
                    {
                        var side = Shift(t, dir);
                        if ("WCK".IndexOf(g.At(side.x, side.y)) >= 0) { p.NextToWork++; break; }
                    }
                }
            }
            p.Walk = (double)total / p.Work.Count;
            p.Demand = Math.Min(first, Wanted(primary)) + Math.Min(other, Wanted(secondary));
            p.Direction = Direction(p);
        }

        void Rooms()
        {
            int full = primary == secondary ? (target + 1) / 2 : Math.Max(Wanted(primary), Wanted(secondary));
            int gap = Math.Max(Missing(primary), Missing(secondary));
            int minimum = Math.Max(1, requested);
            var lengths = new[] { full, count, Wanted(primary), gap, (full + count) / 2 }
                .Where(n => n > 0).Select(n => Math.Max(minimum, n))
                .Where(n => n <= AIBasePlanRules.MaxRowTiles).Distinct().ToArray();
            var b = AIBasePlanSpace.Box(g);
            for (int y = b.y0; y <= b.y1; y++)
                for (int x = b.x0; x <= b.x1; x++)
                {
                    if (!wall.Contains((x, y)) && !free.Contains((x, y))) continue;
                    foreach (char facing in "NSEW")
                        foreach (int length in lengths)
                            for (int width = 1; width <= 3; width++)
                            {
                                Room((x, y), facing, length, width, false);
                                if (width > 1 && (facing == 'N' || facing == 'E'))
                                    Room((x, y), facing, length, width, true);
                            }
                }
            rooms.Sort(CompareRoom);
        }

        void Room((int x, int y) start, char facing, int length, int width, bool pair)
        {
            int end = pair ? width + 1 : width;
            int steps = int.MaxValue, dug = 0, back = 0, existing = 0;
            for (int i = 0; i < length; i++)
            {
                var a = Along(start, facing, i);
                for (int j = 0; j <= end; j++)
                {
                    var t = Shift(a, facing, j);
                    bool row = j == 0 || pair && j == end;
                    if (wall.Contains(t))
                    {
                        if (row && keepOpen.Contains(t)) return;
                        dug++;
                    }
                    else if (!(row ? free : open).Contains(t)) return;
                    if (row)
                    {
                        var behind = Shift(t, facing, j == 0 ? -1 : 1);
                        if (AIBasePlanMap.IsWall(g.At(behind.x, behind.y))) back++;
                        if (free.Contains(t) && open.Contains(Shift(t, facing, j == 0 ? 1 : -1))) existing++;
                    }
                    else
                    {
                        if (open.Contains(t)) Approach(t, 0);
                        if (i == 0) Approach(Along(t, facing, -1), 1);
                        if (i == length - 1) Approach(Along(t, facing, 1), 1);
                        if (!pair && j == end) Approach(Shift(t, facing), 1);
                    }
                }
            }
            if (dug == 0 || existing == length * (pair ? 2 : 1)) return;
            int entrance = -1, entrySide = -1;
            if (steps == int.MaxValue && pair && length > Math.Max(1, requested) && 2 * length > target)
            {
                // A long room alongside the current floor can open sideways at the end of one row.
                // Leave that tile in the path and count only the remaining places.
                foreach (int side in new[] { 0, end })
                    foreach (int i in new[] { 0, length - 1 })
                    {
                        var t = Shift(Along(start, facing, i), facing, side == 0 ? -1 : end + 1);
                        int previous = steps;
                        Approach(t, 1);
                        if (steps < previous) { entrance = i; entrySide = side; }
                    }
            }
            if (steps == int.MaxValue) return;
            var p = new Piece { Start = start, End = Along(start, facing, length - 1),
                Length = length, Width = width, Steps = steps, Back = back, Existing = existing };
            for (int side = 0; side <= (pair ? end : 0); side += end)
            {
                char front = side == 0 ? facing : Opposite(facing);
                var from = Shift(start, facing, side);
                var to = Shift(p.End, facing, side);
                if (side == entrySide)
                {
                    var opening = entrance == 0 ? from : to;
                    p.Aisle.Add(opening);
                    if (free.Contains(opening) && open.Contains(Shift(opening, front))) p.Existing--;
                    if (entrance == 0) from = Along(from, front, 1);
                    else to = Along(to, front, -1);
                }
                bool first = entrySide == 0 ? side != 0 : side == 0;
                p.AddRow(from, to, first ? primary : secondary, front);
            }
            if (p.Existing == p.Work.Count) return;
            for (int i = 0; i < length; i++)
                for (int j = 1; j <= width; j++) p.Aisle.Add(Shift(Along(start, facing, i), facing, j));
            foreach (var t in p.Aisle) if (wall.Contains(t)) p.Dig.Add(t);
            Measure(p, home?.Indoors ?? ctx.Steps);
            if (p.Zone != "store" && ctx.RealChests.Count > 0 && p.Supplied == 0) return;
            if (home != null)
                p.Outside = p.Work.Concat(p.Aisle).Count(t => !p.Dig.Contains(t) && !home.Inside.Contains(t));
            p.User = p.Dig.Count(userWall.Contains);
            if (g.In.Previous != null)
                foreach (var r in p.Rows)
                    if (g.In.Previous.Rows.Exists(old => old != null && old.Kind == r.Kind && old.Front == r.Front &&
                        (p.Work.Contains(Along((old.X0, old.Y0), r.Front, -1)) || p.Work.Contains(Along((old.X1, old.Y1), r.Front, 1)) ||
                         p.Work.Contains(Along((old.X0, old.Y0), r.Front, 1)) || p.Work.Contains(Along((old.X1, old.Y1), r.Front, -1)))))
                        p.Extended++;
            rooms.Add(p);

            void Approach((int x, int y) tile, int extra)
            {
                if ((home?.Indoors ?? ctx.Steps).TryGetValue(tile, out int distance) &&
                    (home == null || home.Inside.Contains(tile))) steps = Math.Min(steps, distance + extra);
            }
        }

        static int CompareRoom(Piece a, Piece b)
        {
            int c = (a.Outside > 0).CompareTo(b.Outside > 0);
            if (c == 0) c = (b.User == 0).CompareTo(a.User == 0);
            if (c == 0) c = b.Demand.CompareTo(a.Demand);
            if (c == 0 && a.Zone != "store") c = (b.Supplied * a.Work.Count).CompareTo(a.Supplied * b.Work.Count);
            if (c == 0) c = (b.Near * a.Work.Count).CompareTo(a.Near * b.Work.Count);
            if (c == 0) c = (b.Width >= 2).CompareTo(a.Width >= 2);
            if (c == 0) c = a.Work.Count.CompareTo(b.Work.Count);
            if (c == 0) c = (b.Supplied * a.Work.Count).CompareTo(a.Supplied * b.Work.Count);
            if (c == 0) c = (b.NextToWork > 0 || b.Extended > 0).CompareTo(a.NextToWork > 0 || a.Extended > 0);
            if (c == 0) c = (a.Dig.Count * (b.Work.Count - b.Existing)).CompareTo(b.Dig.Count * (a.Work.Count - a.Existing));
            if (c == 0) c = a.Walk.CompareTo(b.Walk);
            if (c == 0) c = (b.Back * a.Work.Count).CompareTo(a.Back * b.Work.Count);
            if (c == 0) c = a.Dig.Count.CompareTo(b.Dig.Count);
            if (c == 0) c = a.Steps.CompareTo(b.Steps);
            if (c == 0) c = a.Start.CompareTo(b.Start);
            if (c == 0) c = a.Rows[0].Front.CompareTo(b.Rows[0].Front);
            if (c == 0) c = a.Width.CompareTo(b.Width);
            return c != 0 ? c : a.Length.CompareTo(b.Length);
        }

        IEnumerable<Piece> Galleries()
        {
            var options = new List<Piece>();
            var landmarks = Ranked(g.A.objects.Where(o => Landmark(o) &&
                o.tiles.Count > 0 && o.tiles.All(t => g.InPlan(t.x, t.y)) &&
                AIBasePlanPerimeter.CanUse(o, ctx.Steps)), o => o.tiles.Min()).ToList();
            for (int width = 1; width <= 2; width++)
            {
                var together = new Piece { Width = width, Around = new List<AreaObject>() };
                foreach (var o in landmarks)
                {
                    var arc = new Piece { Width = width, Around = new List<AreaObject> { o } };
                    foreach (char dir in "NSEW")
                    {
                        var route = Behind(o, dir, width);
                        if (route == null) continue;
                        arc.Aisle.UnionWith(route.Aisle);
                        arc.Dig.UnionWith(route.Dig);
                    }
                    if (arc.Dig.Count == 0) continue;
                    arc.Start = arc.Aisle.Min();
                    options.Add(arc);
                    together.Around.Add(o);
                    together.Dig.UnionWith(arc.Dig);
                    together.Aisle.UnionWith(arc.Aisle);
                }
                if (together.Around.Count > 1)
                {
                    together.Start = together.Aisle.Min();
                    options.Add(together);
                }
            }
            return options.Where(p => p.Aisle.Count >= count).OrderByDescending(p => p.Around.Count)
                .ThenByDescending(p => p.Width).ThenBy(p => p.Dig.Count).ThenBy(p => p.Start);
        }

        IEnumerable<Piece> SteppedGallery(Piece original)
        {
            var wider = new Piece { Width = original.Width, Start = original.Start, Around = original.Around };
            wider.Aisle.UnionWith(original.Aisle);
            wider.Dig.UnionWith(original.Dig);
            foreach (var o in original.Around)
                foreach (char dir in "NSEW")
                {
                    var route = Behind(o, dir, original.Width, stepped: true);
                    if (route == null) continue;
                    wider.Aisle.UnionWith(route.Aisle);
                    wider.Dig.UnionWith(route.Dig);
                }
            wider.CornerCuts = wider.Dig.Count - original.Dig.Count;
            if (wider.CornerCuts > 0) yield return wider;
        }

        // A straight band along the blocked face, then turn each end back onto existing floor.
        // The box sets the corners. Only a wall directly beside an occupied tile can justify an arc.
        Piece Behind(AreaObject o, char face, int width, bool stepped = false)
        {
            var box = AIBasePlanMap.Box(o.tiles);
            var origin = (face == 'E' ? box.x1 : box.x0, face == 'N' ? box.y1 : box.y0);
            bool horizontal = BasePlanRow.Dx(face) == 0;
            int length = (horizontal ? box.x1 - box.x0 : box.y1 - box.y0) + 1;
            int depth = (horizontal ? box.y1 - box.y0 : box.x1 - box.x0) + 1;
            var p = new Piece();
            for (int i = -width; i < length + width; i++)
                for (int d = 1; d <= width; d++)
                    if (!Add(i, d, out _)) return null;
            if (!o.tiles.Exists(t => p.Dig.Contains(Shift(t, face)))) return null;
            if (!Join(-width) || !Join(length)) return null;
            if (stepped)
            {
                // Flare both turns one tile per row into a continuous, already open cross aisle.
                for (int i = 0; i < length; i++)
                    if (!p.Dig.Contains(Shift(Along(origin, face, i), face))) return null;
                for (int side = 0; side < 2; side++)
                    for (int offset = 0; offset <= depth; offset++)
                    {
                        int i = side == 0 ? -1 - offset : length + offset;
                        if (!Add(i, -depth, out bool floor) || !floor) return null;
                        for (int d = Math.Max(0, offset - 1); d < depth; d++)
                            if (!Add(i, -d, out _)) return null;
                    }
            }
            return p;

            bool Join(int from)
            {
                for (int d = 0; d > -depth; d--)
                {
                    bool reached = true;
                    for (int i = from; i < from + width; i++)
                    {
                        if (!Add(i, d, out bool floor)) return false;
                        reached &= floor;
                    }
                    if (reached) return true;
                }
                return false;
            }

            bool Add(int i, int d, out bool floor)
            {
                var t = Shift(Along(origin, face, i), face, d);
                floor = open.Contains(t) && ctx.Steps.ContainsKey(t);
                if (!open.Contains(t))
                {
                    if (!wall.Contains(t) || userWall.Contains(t) || !AIBasePlanMap.IsMaterial(g.At(t.x, t.y))) return false;
                    foreach (char dir in "NSEW")
                    {
                        var n = Shift(t, dir);
                        if (!g.InPlan(n.x, n.y) || "D?x".IndexOf(g.At(n.x, n.y)) >= 0) return false;
                    }
                    p.Dig.Add(t);
                }
                p.Aisle.Add(t);
                return true;
            }
        }

        // Sweep a square cross-section from the open side of a wall to another open space.
        // Both ends are original floor. Only an actual connection or shortcut is worth digging.
        void Corridors()
        {
            if (count > AIBasePlanRules.MaxRowTiles) return;
            int span = Math.Max(10, count);
            foreach (var start in Ranked(open.Where(t => ctx.Steps.ContainsKey(t)), t => (ctx.Steps[t], t.x, t.y)))
                for (int width = 1; width <= 3; width++)
                {
                    if (!Strip(start, width, true)) continue;
                    foreach (char dir in "NSEW")
                    {
                        var first = Shift(start, dir);
                        if (!Strip(first, width, false) || Strip(first, width, true)) continue;
                        for (int n = 1; n <= span; n++)
                        {
                            var bend = Shift(start, dir, n);
                            if (!Strip(bend, width, false)) break;
                            foreach (char turn in BasePlanRow.Dx(dir) == 0 ? "EW" : "NS")
                                for (int m = 1; m <= span - n; m++)
                                {
                                    var end = Shift(bend, turn, m);
                                    if (!Strip(end, width, false)) break;
                                    if (!Strip(end, width, true)) continue;
                                    Link(start, end, dir, n, turn, m, width);
                                    break;
                                }
                            if (!Strip(bend, width, true)) continue;
                            Link(start, bend, dir, n, dir, 0, width);
                            break;
                        }
                    }
                }
            var sorted = Ranked(links, p => (p.User > 0, -p.Near, -p.Supplied, -p.Width,
                p.Before < 0 ? -int.MaxValue : p.Steps - p.Before, p.Dig.Count, p.Steps, p.Start, p.End)).ToList();
            links.Clear();
            links.AddRange(sorted);

            bool Strip((int x, int y) t, int w, bool floorOnly)
            {
                for (int x = t.x; x < t.x + w; x++)
                    for (int y = t.y; y < t.y + w; y++)
                        if (!open.Contains((x, y)) && (floorOnly || !wall.Contains((x, y)))) return false;
                return true;
            }
        }

        void Link((int x, int y) start, (int x, int y) end, char dir, int n, char turn, int m, int width)
        {
            if (n + m < count) return;
            int before = ctx.StepOf(end.x, end.y), steps = ctx.StepOf(start.x, start.y) + n + m;
            if (before >= 0 && before <= steps) return;
            var p = new Piece { Start = start, End = end, Length = n + m, Width = width, Steps = steps, Before = before };
            for (int i = 0; i <= n + m; i++)
            {
                var t = Shift(Shift(start, dir, Math.Min(n, i)), turn, Math.Max(0, i - n));
                for (int x = t.x; x < t.x + width; x++)
                    for (int y = t.y; y < t.y + width; y++)
                    {
                        p.Aisle.Add((x, y));
                        if (wall.Contains((x, y))) p.Dig.Add((x, y));
                    }
            }
            p.User = p.Dig.Count(userWall.Contains);
            var a = Supply(start, group);
            var b = Supply(end, group);
            p.Near = group == "" ? p.Aisle.Count(activity.Contains) : Math.Min(a.matches, b.matches);
            p.Supplied = Math.Min(a.real, b.real);
            links.Add(p);
        }

        bool CheckAisle(Piece p, AIBasePlanAccess access)
        {
            var before = access.Indoors;
            if (!before.ContainsKey((g.A.baseX, g.A.baseY))) return true;
            var after = AIBasePlanSpace.Steps(g, (x, y) => before.ContainsKey((x, y)) && !p.Work.Contains((x, y)));
            if (!p.Aisle.All(after.ContainsKey)) return false;
            p.Walk = p.Aisle.Average(t => after[t]);
            foreach (var t in activity)
                if (!p.Work.Contains(t) && before.TryGetValue(t, out int old))
                    p.Detour = Math.Max(p.Detour, after.TryGetValue(t, out int now) ? now - old : int.MaxValue);
            return true;
        }

        void Current(Site site, bool show = true)
        {
            string raw = "{\"zones\":[],\"rows\":[],\"digs\":[]," + AIBasePlanPerimeter.Fields(site) + "}";
            var v = AIBasePlanRules.Check(g, raw, ctx.CloneAsk());
            var access = AIBasePlanAccess.CheckBoundary(g, v, null);
            if (!ValidBoundary(v, site, access)) return;
            if (home == null) { home = access; homeSite = site; }
            if (!pathOnly && count <= AIBasePlanRules.MaxRowTiles && (target > 0 || explicitRoom))
            {
                var floor = new BasePlanGrid { In = g.In, Main = g.Main, Band = g.Band, HasBand = g.HasBand, Sym = (char[])g.Sym.Clone() };
                foreach (var o in g.ObjAt) floor.ObjAt[o.Key] = o.Value;
                foreach (var w in site.WallTiles) floor.Sym[g.Idx(w.x, w.y)] = 'B';
                foreach (var d in site.Doors) floor.Sym[g.Idx(d.x, d.y)] = 'D';
                var rows = AIBasePlanSpace.FindRowCandidates(floor, count, true, true, Preferred(primary), primary, 0);
                var available = new List<Piece>();
                foreach (var row in rows)
                {
                    foreach (int width in new[] { 1, 2, 3 })
                    {
                        bool pair = width > 1;
                        int want = pair && primary == secondary ? (target + 1) / 2 : Wanted(primary);
                        int length = Math.Min(row.Len, Math.Max(count, want));
                        int dx = Math.Sign(row.X1 - row.X0), dy = Math.Sign(row.Y1 - row.Y0);
                        var p = new Piece
                        {
                            Start = (row.X0, row.Y0), End = (row.X0 + dx * (length - 1), row.Y0 + dy * (length - 1)),
                            Width = width, Length = length, Extended = row.Kind == "extend" ? 1 : 0
                        };
                        p.AddRow(p.Start, p.End, primary, row.Front);
                        foreach (var t in p.Work)
                            for (int d = 1; d <= width; d++) p.Aisle.Add(Shift(t, row.Front, d));
                        if (pair) p.AddRow(Shift(p.Start, row.Front, width + 1), Shift(p.End, row.Front, width + 1),
                            secondary, Opposite(row.Front));
                        if (!p.Work.IsSubsetOf(free) || !p.Work.IsSubsetOf(access.Inside) ||
                            !p.Aisle.IsSubsetOf(open) || !p.Aisle.IsSubsetOf(access.Inside) ||
                            !p.Aisle.All(access.Indoors.ContainsKey)) continue;
                        Measure(p, access.Indoors);
                        if (p.Zone == "store" || p.Supplied > 0) available.Add(p);
                    }
                }
                var shortlist = available.OrderByDescending(p => p.Zone == "store" || p.Supplied == p.Work.Count)
                    .ThenByDescending(p => p.Demand).ThenByDescending(p => (double)p.Near / p.Work.Count)
                    .ThenBy(p => p.Walk).ThenBy(p => p.Start).ThenBy(p => p.End).Take(32);
                var ordered = shortlist.Where(p => CheckAisle(p, access))
                    .OrderByDescending(p => p.Zone == "store" || p.Supplied == p.Work.Count)
                    .ThenBy(p => p.Detour == int.MaxValue)
                    .ThenByDescending(p => p.Demand)
                    .ThenByDescending(p => (double)p.Near / p.Work.Count)
                    .ThenBy(p => p.Detour).ThenBy(p => p.Work.Count).ThenBy(p => p.Walk)
                    .ThenByDescending(p => p.Through).ThenByDescending(p => (double)p.Supplies / p.Work.Count)
                    .ThenBy(p => p.Start).ThenBy(p => p.End).ThenBy(p => p.Rows[0].Front);
                foreach (var p in ordered.Take(6))
                    if (Finish(p, p.Fields(userWall), site, show))
                    {
                        if (site == homeSite) basis = p;
                        return;
                    }
            }
            if (show && used.Add(AIBasePlanPerimeter.Fields(site)))
                results.Add("현 지형 · 굴착 0칸" +
                    (pathOnly || target == 0 && !explicitRoom ? "" : $" · [{primary}] {count}칸 {(primary == "chest" ? "" : "실상자 연동 ")}줄 미확인") +
                    "\n" + Heading(site) + "\n" + raw + "\n" + Entry(access));
        }

        // If the aisle reaches an existing proposed doorway, the shorter row can trade its
        // side entrance for a seat and leave its farthest end unexcavated. Recheck the door.
        IEnumerable<Piece> EndEntry(Piece p)
        {
            if (!p.Supplement && p.Rows.Count == 2 && homeSite != null && p.Near < p.Work.Count)
            {
                var shorter = p.Rows.Find(r => r.Tiles().Count == p.Length - 1);
                if (shorter != null && homeSite.Doors.Exists(door => "NSEW".Any(d => p.Aisle.Contains(Shift(door, d)))))
                {
                    var start = (shorter.X0, shorter.Y0);
                    var end = (shorter.X1, shorter.Y1);
                    bool atStart = p.Aisle.Contains(Along(start, shorter.Front, -1));
                    int shift = atStart ? -1 : 1;
                    var opening = Along(atStart ? start : end, shorter.Front, shift);
                    var tip = atStart ? end : start;
                    if (p.Aisle.Contains(opening) && p.Dig.Contains(tip))
                    {
                        var alt = new Piece { Start = p.Start, End = p.End, Width = p.Width, Length = p.Length,
                            Steps = p.Steps, Existing = p.Existing, Outside = p.Outside };
                        foreach (var r in p.Rows)
                        {
                            int offset = r == shorter ? shift : 0;
                            alt.AddRow(Along((r.X0, r.Y0), r.Front, offset), Along((r.X1, r.Y1), r.Front, offset), r.Kind, r.Front);
                        }
                        alt.Aisle.UnionWith(p.Aisle);
                        alt.Aisle.Remove(opening);
                        alt.Dig.UnionWith(p.Dig);
                        alt.Dig.Remove(tip);
                        Measure(alt, home.Indoors);
                        if (alt.Near > p.Near && alt.Supplied >= p.Supplied) yield return alt;
                    }
                }
            }
            yield return p;
        }

        void TryPieces(IEnumerable<Piece> pieces, int limit, int maxSites)
        {
            if (results.Count >= limit) return;
            int attempts = 0;
            foreach (var p in pieces.SelectMany(EndEntry))
            {
                if (boundaries >= Math.Max(5, limit + 2) || trials >= Math.Max(20, 4 * limit) ||
                    attempts >= 6 || maxSites == 0) return;
                if (!used.Add(Rects(p.Dig))) continue;
                attempts++;
                trials++;
                string fields = p.Fields(userWall);
                var ask = ctx.CloneAsk();
                if (ask.DigFilter == null) ask.DigFilter = AIBaseDigRules.Filter(digContext);
                var terrain = AIBasePlanRules.Check(g, "{" + fields + "}", ask);
                if (!Exact(p, terrain)) continue;
                if (!p.Corridor && p.Outside == 0 && homeSite != null && Finish(p, fields, homeSite))
                {
                    chosen.Add(p);
                    return;
                }
                boundaries++;
                maxSites--;
                var sites = AIBasePlanPerimeter.Options(ctx, terrain, 1, align: p.Around != null);
                if (sites.Count == 0)
                {
                    problem = Point(p.Start) + " 굴착 뒤 쓸 수 있는 경계·입구 미확인";
                    continue;
                }
                if (Finish(p, fields, sites[0])) { chosen.Add(p); return; }
            }
        }

        bool Exact(Piece p, BasePlanVerdict v)
        {
            if (v.Result != BasePlanVerdict.Kind.Accept) { problem = v.Error; return false; }
            if (v.DigSkips.Count > 0) { Problem(v.DigSkips[0]); return false; }
            if (v.Cuts.Count > 0)
            {
                var cut = v.Cuts[0];
                problem = $"[{cut.x},{cut.y}] {cut.why}";
                return false;
            }
            if (v.WorkIssues.Count > 0) { problem = v.WorkIssues[0]; return false; }
            if (v.DigTiles == p.Dig.Count && p.Dig.SetEquals(v.Digs.SelectMany(d => d.tiles)) &&
                v.ZoneTiles.TryGetValue("path", out var aisle) && p.Aisle.SetEquals(aisle) &&
                (p.Corridor || v.ZoneTiles.TryGetValue(p.Zone, out var work) && p.Work.SetEquals(work)) &&
                v.Rows.Count == p.Rows.Count && p.Work.SetEquals(v.Slots.Where(s => s.By != "seen").Select(s => (s.X, s.Y)))) return true;
            problem = Point(p.Start) + " 구역·줄 또는 굴착 일부가 검사에서 제외됨";
            return false;
        }

        bool ValidBoundary(BasePlanVerdict v, Site site, AIBasePlanAccess access)
        {
            if (v.Result == BasePlanVerdict.Kind.Accept && access.Ok && v.BoundaryClosed && v.OutsideZoneTiles == 0 &&
                v.DoorErrors == 0 && new HashSet<Tile>(v.Walls).SetEquals(site.WallTiles) &&
                new HashSet<Tile>(v.Doors).SetEquals(site.Doors)) return true;
            problem = access.Issues.FirstOrDefault() ?? "요청한 경계·입구가 그대로 성립하지 않음";
            return false;
        }

        bool Finish(Piece p, string fields, Site site, bool show = true)
        {
            string boundary = AIBasePlanPerimeter.Fields(site);
            string raw = "{" + fields + "," + boundary + "}";
            var v = AIBasePlanRules.Check(g, raw, ctx.CloneAsk());
            if (!Exact(p, v)) return false;
            var access = AIBasePlanAccess.CheckBoundary(g, v, null);
            if (!ValidBoundary(v, site, access)) return false;
            // Reused boundaries have not yet been tested with the proposed rows.
            if (!p.Corridor && p.Zone != "store" && p.Dig.Count == 0 &&
                !v.TenTilesInfo.Stations.Any(s => !s.Old && s.NearRealCount > 0 && p.Work.Contains((s.X, s.Y)))) return false;
            if (p.Dig.Count == 0 || site == homeSite)
                foreach (var o in g.A.objects)
                    if (AIBasePlanAccess.Facility(o) && AIBasePlanPerimeter.CanUse(o, access.CurrentSteps) &&
                        !AIBasePlanPerimeter.CanUse(o, access.Inside.Overlaps(o.tiles) ? access.Indoors : access.Steps))
                    {
                        problem = Point(o.tiles[0]) + " 기존 " + o.id + " 접근 차단";
                        return false;
                    }
            foreach (var t in p.Aisle)
                if (!access.Inside.Contains(t) || !access.Indoors.ContainsKey(t))
                {
                    problem = Point(t) + " 완공 뒤 실내 통행 불가";
                    return false;
                }
            if (!show) return true;
            if (site == homeSite && p.Dig.Count != 0)
            {
                var expanded = new Site { Mode = site.Mode, Box = AIBasePlanMap.Box(access.Inside) };
                expanded.WallSegments.AddRange(site.WallSegments);
                expanded.WallTiles.AddRange(site.WallTiles);
                expanded.Doors.AddRange(site.Doors);
                site = expanded;
            }
            string header = Heading(site);
            string shape;
            if (p.Around != null)
            {
                int sides = 0, newSides = 0;
                var tiles = new HashSet<Tile>();
                var newTiles = new HashSet<Tile>();
                foreach (var o in p.Around)
                {
                    var before = ReachableRim(o, access.CurrentSteps);
                    var after = ReachableRim(o, access.Indoors);
                    if (!before.tiles.IsProperSubsetOf(after.tiles)) return false;
                    sides += before.sides;
                    newSides += after.sides;
                    tiles.UnionWith(before.tiles);
                    newTiles.UnionWith(after.tiles);
                }
                string targets = string.Join("·", p.Around.Select(o => o.kind == "statue" ? "석상" : "코어").Distinct());
                string turns = p.CornerCuts > 0 ? $" · 양쪽 계단식 모서리(앞 회랑안보다 {p.CornerCuts}칸 더 캠)" : "";
                shape = $"{targets} {p.Around.Count}곳 뒤 회랑 폭 {p.Width}칸{turns} · 접근면 합계 {sides}→{newSides}면 · 둘레 보행 {tiles.Count}→{newTiles.Count}칸";
            }
            else if (p.Corridor)
            {
                bool reached = access.CurrentSteps.TryGetValue(p.End, out int old);
                if (reached && access.Indoors[p.End] >= old) return false;
                string before = reached ? old.ToString(CultureInfo.InvariantCulture) : "단절";
                shape = $"연결로 폭 {p.Width}칸 {Point(p.Start)}~{Point(p.End)} · 기지→끝 {before}→{access.Indoors[p.End]}걸음";
            }
            else
            {
                string kind = p.Supplement ? "현 지형 줄+보완" : p.Rows.Count == 2 ? "마주 보는 두 줄" :
                    p.Extended > 0 ? "기존 줄 연장" : "한 줄";
                int width = int.MaxValue;
                var walks = new List<int>();
                foreach (var r in p.Rows)
                    foreach (var t in r.Tiles())
                    {
                        walks.Add(access.Indoors[Shift(t, r.Front)]);
                        int span = 1;
                        while (span < width && access.Inside.Contains(Shift(t, r.Front, span + 1)) &&
                            access.Indoors.ContainsKey(Shift(t, r.Front, span + 1))) span++;
                        width = Math.Min(width, span);
                    }
                shape = (p.Dig.Count == 0 ? "현 지형 " : "") + $"{kind} · {Capacity(p)}" +
                    $" · 앞길 실폭 최소 {width}칸 · 자리 앞 {walks.Min()}~{walks.Max()}걸음";
                shape += Stock(p, v, access);
            }
            shape = (p.Direction ?? Direction(p)) + " · " + shape;
            string cost = $"굴착 {p.Dig.Count}칸";
            if (p.Dig.Count != 0)
            {
                int seats = p.Dig.Count(p.Work.Contains);
                cost += $"(자리 {seats}·통로 {p.Dig.Count - seats})";
                if (!p.Corridor) cost += $" · 기존 바닥 자리 {p.Work.Count - seats}";
                var materials = p.Dig.GroupBy(t => g.A.Tileset(t.x, t.y)).ToList();
                materials.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                cost += " · " + string.Join(", ", materials.Select(k => $"{k.Key} {k.Count()}"));
                if (ctx.Ask.DigFilter == null)
                    cost += " 모의 약 " + Math.Ceiling(digContext.Seconds).ToString(CultureInfo.InvariantCulture) + "초";
                if (v.UserWallTiles.Count > 0)
                {
                    var reasons = v.UserWallTiles.Select(t => AIBaseDigRules.Classify(digContext, t.x, t.y).Why)
                        .Distinct().ToList();
                    reasons.Sort(StringComparer.Ordinal);
                    cost += $" · 사람 벽 가능 {v.UserWallTiles.Count}칸({string.Join(", ", reasons)})";
                }
                var warning = v.Warnings.Find(s => s.StartsWith("digs: 캘 칸 ", StringComparison.Ordinal));
                if (warning != null) cost += " · " + warning;
            }
            var reference = ctx.NoDigReference?.Inside;
            if (reference != null)
            {
                int change = access.Inside.Count - reference.Count;
                cost += $" · 무굴착 기준 대비 실내 {(change > 0 ? "+" : "")}{change}칸";
            }
            results.Add($"{shape}\n{cost} · {header}\n{raw}\n{Entry(access)}");
            return true;
        }

        static (int sides, HashSet<Tile> tiles) ReachableRim(AreaObject o, Dictionary<Tile, int> steps)
        {
            var rim = new HashSet<Tile>();
            int sides = 0;
            foreach (char dir in "NSEW")
            {
                bool reached = false;
                foreach (var t in o.tiles)
                {
                    var n = Shift(t, dir);
                    if (o.tiles.Contains(n) || !steps.ContainsKey(n)) continue;
                    reached = true;
                    rim.Add(n);
                }
                if (reached) sides++;
            }
            return (sides, rim);
        }

        string Entry(AIBasePlanAccess access)
        {
            var outside = moveObjects.Where(m => m.Movable && !m.Outside && !access.Inside.Contains((m.X, m.Y)))
                .Select(m => m.N).ToList();
            return access.Summary().Trim() + (outside.Count == 0 ? "" :
                $" · 밖에 남는 설비 {string.Join(",", outside)}번은 전체안에서 moves로 이전 필요");
        }

        string Stock(Piece p, BasePlanVerdict v, AIBasePlanAccess access)
        {
            if (p.Zone == "store")
                return ctx.RealChests.Count == 0 ? " · 기존 실상자 없음" :
                    $" · 기존 상자 10칸 내 {p.Supplied}/{p.Work.Count}자리";
            var stations = v.TenTilesInfo.Stations.Where(s => !s.Old && p.Work.Contains((s.X, s.Y))).ToList();
            if (stations.Count == 0) return "";
            int supplied = stations.Count(s => s.NearRealCount > 0);
            string text = $" · 10칸 내 실상자 {supplied}/{p.Work.Count}자리";
            foreach (var links in v.TenTilesInfo.StockLinks.GroupBy(link => link.Use))
            {
                var counts = v.TenTilesInfo.StockCounts(links.Key);
                if (counts.known > 0) text += $" · {links.Key} 재고 {counts.linked}/{counts.known}";
                if (counts.unknown > 0) text += $" · {links.Key} 재고 미확인 {counts.unknown}";
                var missing = links.Where(l => l.Status != "unknown" && l.Status != "linked")
                    .Select(l => Point((l.X, l.Y))).ToList();
                if (missing.Count > 0)
                {
                    text += " 미연결 " + string.Join(" ", missing.Take(3));
                    if (missing.Count > 3) text += $" 외 {missing.Count - 3}칸";
                }
                var sample = Ranked(links.Where(l => l.Status == "linked" && access.Inside.Contains((l.ChestX, l.ChestY))),
                    l => (l.Distance, l.ChestX, l.ChestY)).FirstOrDefault();
                if (sample != null && ctx.ChestStockAt.TryGetValue((sample.ChestX, sample.ChestY), out var stock))
                    text += $"(예 {stock.Group}[{stock.X},{stock.Y}])";
            }
            if (stations.Any(s => s.Rank20Tie)) text += " · 상자 20위 동률";
            if (group != "") text += $" · {group} 재고 상자 10칸 내 추정 {p.Near}/{p.Work.Count}자리";
            return text;
        }
    }
}
