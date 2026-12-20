// Shared construction, closed-room and open-door analysis for offline base planning.
using System;
using System.Collections.Generic;

public sealed class AIBasePlanAccess
{
    public bool Ok => Issues.Count == 0;
    public readonly List<string> Issues = new List<string>();
    public readonly HashSet<(int x, int y)> Inside = new HashSet<(int x, int y)>();
    public Dictionary<(int x, int y), int> Steps { get; private set; } = new Dictionary<(int, int), int>();
    public int CoreOpenSides, CoreClearTiles;
    public int OutsideContacts { get; private set; }
    public readonly List<(int x, int y)> LostOutside = new List<(int, int)>();

    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };
    static readonly string[] Directions = { "동", "서", "북", "남" };
    static (int x, int y) Next((int x, int y) t, int k) => (t.x + Dx[k], t.y + Dy[k]);
    static string At((int x, int y) t) => $"({t.x},{t.y})";
    static int Compare((int x, int y) a, (int x, int y) b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x);

    readonly BasePlanGrid g;
    readonly BasePlanVerdict v;
    readonly HashSet<(int x, int y)> walls = new HashSet<(int, int)>(), doors = new HashSet<(int, int)>();
    readonly HashSet<(int x, int y)> excavated = new HashSet<(int, int)>(), extended = new HashSet<(int, int)>();
    readonly HashSet<(int x, int y)> oldSites, occupied, solid;
    readonly HashSet<(int x, int y)> extraSeen = new HashSet<(int, int)>();
    readonly HashSet<(int x, int y)> targets = new HashSet<(int, int)>();
    readonly HashSet<string> vacated = new HashSet<string>();
    readonly List<string> details = new List<string>();
    Dictionary<(int x, int y), int> before, indoors;
    internal Dictionary<(int x, int y), int> CurrentSteps => before ?? (before = Distances(Current));
    internal Dictionary<(int x, int y), int> Indoors => indoors;
    int pending, unknown, edge, outside;
    bool hasSeed;

    public static AIBasePlanAccess CheckBoundary(BasePlanGrid g, BasePlanVerdict v, HashSet<(int x, int y)> digTiles = null)
        => new AIBasePlanAccess(g, v, digTiles, false);

    public static AIBasePlanAccess Analyze(BasePlanGrid g, BasePlanVerdict v)
        => new AIBasePlanAccess(g, v, null, true);

    internal static void Footprints(BasePlanVerdict v, out HashSet<(int x, int y)> moved,
        out HashSet<(int x, int y)> taken, out HashSet<(int x, int y)> blocked)
    {
        moved = new HashSet<(int, int)>();
        taken = new HashSet<(int, int)>();
        blocked = new HashSet<(int, int)>();
        foreach (var m in v.Moves)
            for (int x = m.FromX; x < m.FromX + m.W; x++)
                for (int y = m.FromY; y < m.FromY + m.H; y++) moved.Add((x, y));
        foreach (var s in v.Slots)
        {
            bool seen = Existing(s);
            bool pass = AIFacilityRules.WalkablePowerByName(s.Item);
            for (int x = s.X; x < s.X + s.W; x++)
                for (int y = s.Y; y < s.Y + s.H; y++)
                {
                    if (seen && moved.Contains((x, y))) continue;
                    taken.Add((x, y));
                    if (!seen && !pass) blocked.Add((x, y));
                }
        }
    }

    static bool Existing(BasePlanSlot s) => s.By == "seen" || s.State == BasePlanSlot.Placed;

    internal static HashSet<(int x, int y)> PendingWalls(BasePlanGrid g)
    {
        var walls = new HashSet<(int x, int y)>();
        if (g.In.NoDig || g.In.Previous == null) return walls;
        foreach (var job in g.In.Previous.Digs)
            if (job.Open)
                foreach (var run in job.Todo)
                    for (int x = run.x0; x <= run.x1; x++)
                        if (g.InPlan(x, run.y) && AIBasePlanMap.IsWall(g.At(x, run.y))) walls.Add((x, run.y));
        return walls;
    }

    AIBasePlanAccess(BasePlanGrid grid, BasePlanVerdict plan, HashSet<(int x, int y)> digs, bool full)
    {
        g = grid;
        v = plan;
        if (g?.A == null || v == null || full && v.Result != BasePlanVerdict.Kind.Accept)
        {
            Issues.Add("검사할 지도 또는 채택된 계획 없음");
            return;
        }
        v.BoundaryClosed = false;
        v.BoundaryLeaks = v.OutsideZoneTiles = 0;
        v.DoorErrors = v.RejectedDoors;
        v.BoundaryLeakSamples.Clear();
        Issues.AddRange(v.WorkIssues);
        foreach (var skip in v.DigSkips) Issues.Add($"굴착 ({skip.X},{skip.Y}) {skip.Why}");

        Footprints(v, out oldSites, out occupied, out solid);
        walls.UnionWith(v.Walls);
        doors.UnionWith(v.Doors);
        foreach (var d in g.Doors) if (g.InPlan(d.x, d.y)) doors.Add(d);
        foreach (var s in v.Slots)
            if (Existing(s) && !AIFacilityRules.WalkablePowerByName(s.Item))
                for (int x = s.X; x < s.X + s.W; x++)
                    for (int y = s.Y; y < s.Y + s.H; y++)
                        if (!g.ObjAt.ContainsKey((x, y))) extraSeen.Add((x, y));

        extended.UnionWith(g.In.Dug);
        extended.UnionWith(AIBasePlanFlow.OpenDigTiles(!g.In.NoDig ? g.In.Previous : null));
        excavated.UnionWith(PendingWalls(g));
        pending = excavated.Count;
        if (digs != null)
            foreach (var t in digs)
                if (g.InPlan(t.x, t.y) && AIBasePlanMap.IsWall(g.At(t.x, t.y))) excavated.Add(t);
        foreach (var job in v.Digs) excavated.UnionWith(job.tiles);
        extended.UnionWith(excavated);
        if (full || walls.Count > 0 || doors.Count > 0) before = Distances(Current);
        CheckConstruction();
        Steps = Distances(Walk);
        CollectTargets();
        Separate();
        indoors = Distances((x, y) => (Inside.Contains((x, y)) || doors.Contains((x, y))) && Walk(x, y));
        CheckWallOrder();
        if (before != null) CheckOutsideContacts();
        CheckDoors();
        if (full) CheckLiving();
    }

    bool Current(int x, int y) => g.InPlan(x, y) && !extraSeen.Contains((x, y)) && g.Walkable(x, y, allowOutsideOpen: true);

    public bool Walk(int x, int y)
    {
        var t = (x, y);
        return g != null && g.InPlan(x, y) && !walls.Contains(t) && !solid.Contains(t)
            && (excavated.Contains(t) || oldSites.Contains(t) || Current(x, y));
    }

    bool InBase((int x, int y) t) => g.InRange(t.x, t.y) || extended.Contains(t);

    Dictionary<(int x, int y), int> Distances(Func<int, int, bool> walk, Func<int, int, bool> seed = null)
    {
        var steps = new Dictionary<(int x, int y), int>();
        var queue = new Queue<(int x, int y)>();
        AIBasePlanRules.SeedWalk(g, (x, y) =>
        {
            if (!walk(x, y) || seed != null && !seed(x, y) || steps.ContainsKey((x, y))) return false;
            steps[(x, y)] = 0;
            queue.Enqueue((x, y));
            return true;
        });
        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            int distance = steps[t] + 1;
            for (int k = 0; k < 4; k++)
            {
                var n = Next(t, k);
                if (steps.ContainsKey(n) || !walk(n.x, n.y)) continue;
                steps[n] = distance;
                queue.Enqueue(n);
            }
        }
        return steps;
    }

    internal static bool Facility(AreaObject o) => o.kind == "station" || o.kind == "chest" || o.kind == "pot"
        || o.kind == "core" || o.kind == "statue" || o.kind == "bed" || o.id == "TheCore" || o.id == "WayPoint";

    void CollectTargets()
    {
        foreach (var o in g.A.objects)
            if (Facility(o))
                foreach (var t in o.tiles)
                    if (g.InPlan(t.x, t.y) && !oldSites.Contains(t)) targets.Add(t);
        foreach (var t in occupied) targets.Add(t);
        foreach (var kv in g.In.Tiles)
            if (kv.Value.Crop || kv.Value.Tilled) targets.Add(kv.Key);
        foreach (var dev in g.In.Devices)
            if (dev.Active && !oldSites.Contains((dev.X, dev.Y))) targets.Add((dev.X, dev.Y));
        foreach (var z in v.Zones)
        {
            if (!v.ZoneTiles.TryGetValue(z.Id, out var tiles)) continue;
            if ((z.Kind == "store" || z.Kind == "craft") && tiles.Overlaps(oldSites) && !tiles.Overlaps(targets))
            {
                vacated.Add(z.Id);
                continue;
            }
            targets.UnionWith(tiles);
        }
    }

    // Furniture does not seal a room. Only terrain, walls and closed doors stop this flood.
    bool Barrier((int x, int y) t)
    {
        if (g.At(t.x, t.y) == 'D') doors.Add(t);
        if (walls.Contains(t) || doors.Contains(t)) return true;
        if (excavated.Contains(t)) return false;
        char c = g.At(t.x, t.y);
        if (c == 'x') c = g.A.At(t.x, t.y);
        return c == '~' || c == '^' || AIBasePlanMap.IsWall(c);
    }

    void Separate()
    {
        var visited = new HashSet<(int x, int y)>();
        var leaks = new HashSet<(int x, int y)>();
        var links = new Queue<(int x, int y)>();
        var starts = new List<(int x, int y)>();
        foreach (var pair in Steps)
            if (pair.Value == 0 && !Barrier(pair.Key) && InBase(pair.Key)) starts.Add(pair.Key);
        hasSeed = starts.Count > 0;
        if (!hasSeed)
        {
            Issues.Add($"기지 ({g.A.baseX},{g.A.baseY}) 실내 출발 칸 없음");
            return;
        }
        Flood(starts, true);
        while (links.Count > 0)
        {
            var t = links.Dequeue();
            if (!visited.Contains(t) && InBase(t)) Flood(new[] { t }, false);
        }
        v.BoundaryClosed = leaks.Count == 0;
        var frontier = new List<(int x, int y)>(leaks);
        frontier.Sort(Compare);
        foreach (var t in frontier)
        {
            if (!leaks.Remove(t)) continue;
            v.BoundaryLeaks++;
            if (v.BoundaryLeakSamples.Count < 6) v.BoundaryLeakSamples.Add(t);
            links.Enqueue(t);
            while (links.Count > 0)
            {
                var p = links.Dequeue();
                for (int k = 0; k < 4; k++)
                {
                    var n = Next(p, k);
                    if (leaks.Remove(n)) links.Enqueue(n);
                }
            }
        }
        var left = new HashSet<(int x, int y)>();
        foreach (var z in v.Zones)
        {
            if (vacated.Contains(z.Id) || !v.ZoneTiles.TryGetValue(z.Id, out var tiles)) continue;
            foreach (var t in tiles)
                if (!Inside.Contains(t) && !walls.Contains(t) && !doors.Contains(t)) left.Add(t);
        }
        foreach (var t in occupied)
            if (!Inside.Contains(t) && g.InPlan(t.x, t.y)) left.Add(t);
        v.OutsideZoneTiles = left.Count;
        if (left.Count > 0)
        {
            var sample = new List<(int x, int y)>(left);
            sample.Sort(Compare);
            details.Add($"실외 구역·자리 {left.Count}칸 예 {At(sample[0])}");
        }

        void Flood(IEnumerable<(int x, int y)> seeds, bool main)
        {
            var room = new HashSet<(int x, int y)>();
            var nextRooms = new List<(int x, int y)>();
            var queue = new Queue<(int x, int y)>();
            foreach (var t in seeds) if (visited.Add(t)) queue.Enqueue(t);
            bool open = false;
            while (queue.Count > 0)
            {
                var p = queue.Dequeue();
                room.Add(p);
                for (int k = 0; k < 4; k++)
                {
                    var n = Next(p, k);
                    if (visited.Contains(n)) continue;
                    if (!g.InPlan(n.x, n.y))
                    {
                        open = true;
                        if (main && leaks.Add(p)) edge++;
                        continue;
                    }
                    if (g.At(n.x, n.y) == '?')
                    {
                        open = true;
                        if (main && leaks.Add(p)) unknown++;
                        continue;
                    }
                    if (Barrier(n))
                    {
                        if (!doors.Contains(n) || !Steps.ContainsKey(n) || !Walk(p.x, p.y)) continue;
                        var other = Next(n, k);
                        if (Walk(other.x, other.y) && !Barrier(other)) nextRooms.Add(other);
                        continue;
                    }
                    if (!InBase(n))
                    {
                        open = true;
                        if (main && leaks.Add(n)) outside++;
                        continue;
                    }
                    visited.Add(n);
                    queue.Enqueue(n);
                }
            }
            if (!main && (open || !room.Overlaps(targets))) return;
            Inside.UnionWith(room);
            foreach (var t in nextRooms) links.Enqueue(t);
        }
    }

    bool AtEdge((int x, int y) t)
    {
        for (int k = 0; k < 4; k++)
        {
            var n = Next(t, k);
            if (!g.InPlan(n.x, n.y)) return true;
        }
        return false;
    }

    bool ReachesOutside(Dictionary<(int x, int y), int> steps, out (int x, int y) sample)
    {
        foreach (var t in steps.Keys)
            if (!InBase(t) || AtEdge(t)) { sample = t; return true; }
        sample = default;
        return false;
    }

    // Count reachable tiles just outside the original range, not the number of exits. A detour can preserve a contact.
    void CheckOutsideContacts()
    {
        foreach (var t in before.Keys)
        {
            if (InBase(t)) continue;
            for (int k = 0; k < 4; k++)
            {
                var neighbor = Next(t, k);
                if (!InBase(neighbor) || !before.ContainsKey(neighbor)) continue;
                OutsideContacts++;
                if (!Steps.ContainsKey(t)) LostOutside.Add(t);
                break;
            }
        }
        LostOutside.Sort(Compare);
    }

    void CheckDoors()
    {
        if (walls.Count > 0 && ReachesOutside(before, out var prior) && !ReachesOutside(Steps, out _))
            Issues.Add($"외벽이 기존 외부 통로 {At(prior)} 등 모든 출구를 차단");
        if (doors.Count == 0) return;
        if (before == null) before = Distances(Current);
        var ordered = new List<(int x, int y)>(doors);
        ordered.Sort(Compare);
        foreach (var door in ordered)
        {
            bool fresh = v.Doors.Contains(door);
            bool reached = Steps.ContainsKey(door);
            bool old = !fresh && before.ContainsKey(door);
            if (!fresh && !old && !reached) continue;
            int direction = -1, best = int.MaxValue;
            bool lostAxis = false;
            for (int k = 0; k < 4; k++)
            {
                var a = Next(door, k ^ 1);
                var b = Next(door, k);
                if (!Steps.ContainsKey(a) || !Steps.ContainsKey(b))
                {
                    if (old && before.ContainsKey(a) && before.ContainsKey(b)) lostAxis = true;
                    continue;
                }
                if (!Inside.Contains(a) || !indoors.TryGetValue(a, out int st))
                {
                    if (fresh) continue;
                    st = Steps[a] + g.Sym.Length;
                }
                if (st < best) { direction = k; best = st; }
            }
            string tag = $"{(fresh ? "새 문" : "기존 문")}{At(door)}";
            if (!reached || lostAxis || fresh && (direction < 0 || !AIBasePlanRules.ExitSpotOk(g, walls, door.x, door.y, excavated, oldSites, solid)))
            {
                v.DoorErrors++;
                string issue = tag + (!reached ? " 기지에서 접근 불가" : " 실내에서 양쪽 통과 불가");
                Issues.Add(issue);
                details.Add(issue);
                continue;
            }
            if (direction < 0)
            {
                details.Add(tag + " 접근 가능, 기존 앞뒤 통로 미확인");
                continue;
            }
            var from = Next(door, direction ^ 1);
            var to = Next(door, direction);
            int straight = 0;
            for (var p = to; Walk(p.x, p.y) && !doors.Contains(p); p = Next(p, direction)) straight++;
            bool bypass = ConnectedWithoutDoor(door, from, to);
            string destination = Inside.Contains(to) ? "중문·실내" : Beyond(door, to);
            details.Add($"{tag} {Directions[direction]} 통과→{destination}, 직선 {straight}칸, 우회{(bypass ? " 가능" : " 불가")}");
        }
    }

    bool ConnectedWithoutDoor((int x, int y) door, (int x, int y) from, (int x, int y) to)
    {
        var seen = new HashSet<(int x, int y)> { door, from };
        var queue = new Queue<(int x, int y)>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            for (int k = 0; k < 4; k++)
            {
                var n = Next(t, k);
                if (n == to) return true;
                if (Steps.ContainsKey(n) && seen.Add(n)) queue.Enqueue(n);
            }
        }
        return false;
    }

    string Beyond((int x, int y) door, (int x, int y) start)
    {
        var seen = new HashSet<(int x, int y)> { door, start };
        var queue = new Queue<(int x, int y)>();
        queue.Enqueue(start);
        string nearby = "", border = "";
        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            if (!InBase(t)) return "외부 통로" + At(t);
            if (doors.Contains(t)) { nearby = "다른 문" + At(t); continue; }
            for (int k = 0; k < 4; k++)
            {
                var n = Next(t, k);
                if (!g.InPlan(n.x, n.y)) { border = "관측 창 끝" + At(t); continue; }
                if (g.At(n.x, n.y) == '?') { if (border == "") border = "미관측" + At(n); continue; }
                if (nearby == "" && g.ObjAt.TryGetValue(n, out var o) && Facility(o) && !oldSites.Contains(n))
                    nearby = o.id + At(n);
                if (Steps.ContainsKey(n) && !Inside.Contains(n) && seen.Add(n)) queue.Enqueue(n);
            }
        }
        return border != "" ? border : nearby != "" ? nearby : $"막다른 공간 {seen.Count - 1}칸";
    }

    internal string OutsideSummary()
    {
        if (OutsideContacts == 0) return "";
        string line = $"기존 기지 밖 접점 {OutsideContacts - LostOutside.Count}/{OutsideContacts}칸 도달(우회 포함)";
        if (LostOutside.Count == 0) return line;
        var sample = LostOutside.GetRange(0, Math.Min(4, LostOutside.Count));
        return line + " · 막힌 칸 " + string.Join(" ", sample.ConvertAll(At)) +
            (sample.Count < LostOutside.Count ? $" 외 {LostOutside.Count - sample.Count}칸" : "");
    }

    public string Summary()
    {
        if (g?.A == null || v == null) return string.Join(" / ", Issues);
        string closed = !hasSeed ? "실내 미확인" : v.BoundaryClosed
            ? (v.Walls.Count == 0 && v.Doors.Count == 0 ? "자연 밀폐" : "밀폐")
            : $"미마감(범위 밖 {outside}·창 끝 {edge}·미관측 {unknown})";
        string line = $"{closed} 실내 {Inside.Count}칸, 굴착 기존 {g.In.Dug.Count}·보류 {pending}·신규 {v.DigTiles}, 벽 {walls.Count}·신설문 {v.Doors.Count}";
        if (OutsideContacts > 0) line += " / " + OutsideSummary();
        return details.Count == 0 ? line : line + " / " + string.Join(" / ", details);
    }

    internal static bool Side(int x, int y, int w, int h, Dictionary<(int x, int y), int> steps)
    {
        for (int i = x; i < x + w; i++)
            if (steps.ContainsKey((i, y - 1)) || steps.ContainsKey((i, y + h))) return true;
        for (int j = y; j < y + h; j++)
            if (steps.ContainsKey((x - 1, j)) || steps.ContainsKey((x + w, j))) return true;
        return false;
    }

    void CheckConstruction()
    {
        if (excavated.Count == 0 && v.Moves.Count == 0) return;
        var freed = new HashSet<(int x, int y)>();
        var placed = new HashSet<(int x, int y)>();
        bool Open(int x, int y) => !placed.Contains((x, y)) && (freed.Contains((x, y)) || excavated.Contains((x, y)) || Current(x, y));
        // The first tile is always current ground. Each dig in the BFS has an already reached neighbour.
        var reach = Distances(Open, Current);
        foreach (var t in excavated)
            if (!reach.ContainsKey(t))
            {
                Issues.Add($"굴착 {At(t)} 캐기 전부터 이어지는 작업 칸 없음");
                break;
            }

        var moves = new List<BasePlanMove>(v.Moves);
        while (moves.Count > 0)
        {
            BasePlanMove done = null;
            string blocked = null;
            foreach (var m in moves)
            {
                var slot = v.Slots.Find(s => s.Id == m.To && s.ForMove == m.Id && !Existing(s) && s.W >= m.W && s.H >= m.H);
                string where = $"이전 #{m.N} {m.Item} ({m.FromX},{m.FromY})";
                if (slot == null || m.To == "" || m.Id == "" || slot.Item != m.Item)
                {
                    blocked = blocked ?? where + " 예약 목표 불일치";
                    continue;
                }
                if (!Side(m.FromX, m.FromY, m.W, m.H, reach))
                {
                    blocked = blocked ?? where + " 꺼낼 곁칸 없음";
                    continue;
                }
                bool free = true;
                for (int x = slot.X; x < slot.X + slot.W; x++)
                    for (int y = slot.Y; y < slot.Y + slot.H; y++)
                        if (!Open(x, y) || g.ObjAt.ContainsKey((x, y)) || oldSites.Contains((x, y))) free = false;
                if (!free || !Side(slot.X, slot.Y, slot.W, slot.H, reach))
                {
                    blocked = blocked ?? $"{where}→({slot.X},{slot.Y}) " + (free ? "놓을 곁칸 없음" : "목표 점유");
                    continue;
                }
                for (int x = m.FromX; x < m.FromX + m.W; x++)
                    for (int y = m.FromY; y < m.FromY + m.H; y++) freed.Add((x, y));
                if (!AIFacilityRules.WalkablePowerByName(m.Item))
                    for (int x = slot.X; x < slot.X + slot.W; x++)
                        for (int y = slot.Y; y < slot.Y + slot.H; y++) placed.Add((x, y));
                done = m;
                break;
            }
            if (done == null) { Issues.Add(blocked); break; }
            moves.Remove(done);
            reach = Distances(Open);
        }
    }

    void CheckWallOrder()
    {
        if (walls.Count == 0) return;
        // Reverse the build: remove a wall only from a reachable side. Each removed tile then opens the way to earlier walls.
        var reachable = Distances((x, y) => Walk(x, y) || walls.Contains((x, y)), Walk);
        foreach (var t in v.Walls)
            if (!reachable.ContainsKey(t))
            {
                Issues.Add($"외벽 {At(t)} 설치할 곁칸 없음");
                break;
            }
    }

    void CheckLiving()
    {
        bool partitioned = walls.Count > 0 || v.Doors.Count > 0 || v.BoundaryClosed && !g.In.FirstDesign && g.In.OfflineAllMoves;
        var usable = partitioned ? indoors : Steps;
        var core = new HashSet<(int x, int y)>();
        if (g.A.hasCore)
        {
            core.Add((g.A.coreX, g.A.coreY));
            foreach (var o in g.A.objects)
                if ((o.kind == "core" || o.id == "TheCore") && o.tiles.Contains((g.A.coreX, g.A.coreY))) core.UnionWith(o.tiles);
            Protect("코어", core);
        }
        else core.Add((g.A.baseX, g.A.baseY));
        var clear = new HashSet<(int x, int y)>();
        for (int k = 0; k < 4; k++)
        {
            bool open = false;
            foreach (var t in core)
            {
                var n = Next(t, k);
                if (!core.Contains(n) && Walk(n.x, n.y)) { open = true; clear.Add(n); }
            }
            if (open) CoreOpenSides++;
        }
        CoreClearTiles = clear.Count;
        foreach (var o in g.A.objects)
        {
            if (!Facility(o) || o.kind == "core" || o.id == "TheCore" || o.tiles.Count == 0 || oldSites.Overlaps(o.tiles)) continue;
            if (o.tiles.Exists(t => g.InPlan(t.x, t.y))) Protect(o.id, new HashSet<(int x, int y)>(o.tiles));
        }
        foreach (var s in v.Slots)
        {
            if (Existing(s) || v.Keep && !g.InPlan(s.X, s.Y)) continue;
            if (!Side(s.X, s.Y, s.W, s.H, usable))
                Issues.Add($"자리 {s.Item} ({s.X},{s.Y}) " + (Side(s.X, s.Y, s.W, s.H, Steps) ? "외부 우회만 가능" : "설 곁칸 없음"));
        }
        foreach (var t in before.Keys)
        {
            char c = g.At(t.x, t.y);
            if ((c == 'p' || c == 'd') && !(InBase(t) ? usable : Steps).ContainsKey(t))
                Issues.Add($"기존 밭 {At(t)} " + (Steps.ContainsKey(t) ? "외부 우회만 가능" : "접근 차단"));
        }
        foreach (var z in v.Zones)
        {
            if (vacated.Contains(z.Id) || !v.ZoneTiles.TryGetValue(z.Id, out var tiles) || tiles.Count == 0) continue;
            bool reached = false;
            (int x, int y)? sample = null;
            foreach (var t in tiles)
            {
                if (v.Keep && !g.InPlan(t.x, t.y)) continue;
                sample = sample ?? t;
                if (usable.ContainsKey(t)) { reached = true; continue; }
                if (z.Kind == "path" || z.Kind == "farm")
                {
                    if (z.Kind == "farm" && (walls.Contains(t) || doors.Contains(t))) continue;
                    Issues.Add($"{z.Kind} {z.Id} {At(t)} " + (Steps.ContainsKey(t) ? "외부 우회만 가능" : "통행 불가"));
                    reached = true;
                    break;
                }
                if (occupied.Contains(t) && v.Slots.Exists(s => s.Covers(t.x, t.y) && Side(s.X, s.Y, s.W, s.H, usable)))
                    reached = true;
                if (!reached && g.ObjAt.TryGetValue(t, out var o) && Facility(o) && !oldSites.Contains(t))
                {
                    var box = AIBasePlanMap.Box(o.tiles);
                    reached = Side(box.x0, box.y0, box.x1 - box.x0 + 1, box.y1 - box.y0 + 1, usable);
                }
            }
            if (sample.HasValue && !reached) Issues.Add($"구역 {z.Id} {At(sample.Value)} 접근 가능한 칸·시설 곁칸 없음");
        }

        void Protect(string name, HashSet<(int x, int y)> footprint)
        {
            bool served = false, reachable = false, interior = false, local = false;
            (int x, int y) first = default;
            foreach (var t in footprint)
            {
                if (!g.InPlan(t.x, t.y)) continue;
                first = t;
                local |= InBase(t);
                for (int k = 0; k < 4; k++)
                {
                    var n = Next(t, k);
                    if (footprint.Contains(n)) continue;
                    served |= before.ContainsKey(n);
                    reachable |= Steps.ContainsKey(n);
                    interior |= usable.ContainsKey(n);
                }
            }
            if (!served) return;
            if (!reachable) Issues.Add($"기존 {name} {At(first)} 곁칸 접근 차단");
            else if (partitioned && local && (!interior || !Inside.Overlaps(footprint)))
                Issues.Add($"기존 {name} {At(first)} " + (interior ? "기지 밖으로 분리" : "외부 우회만 가능"));
        }
    }
}
