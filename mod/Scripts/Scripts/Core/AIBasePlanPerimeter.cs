// A cut suggests where to build. Only the post-construction boundary check can certify it.
using System;
using System.Collections.Generic;
using Site = AIBasePlanTools.BoundarySiteCandidate;
using Tiles = System.Collections.Generic.HashSet<(int x, int y)>;

public static class AIBasePlanPerimeter
{
    public static List<Site> Options(BasePlanContext ctx, BasePlanVerdict terrain, int limit)
        => Options(ctx, terrain, limit, false);

    public static List<Site> Options(BasePlanContext ctx, BasePlanVerdict terrain, int limit, bool align)
    {
        if (ctx?.Grid?.A == null || limit <= 0) return new List<Site>();
        return new Search(ctx, terrain).Run(limit, align);
    }

    public static string Fields(Site site)
        => "\"walls\":" + AIBasePlanMap.Rects(site.WallSegments) + ",\"doors\":[" +
           string.Join(",", site.Doors.ConvertAll(p => $"[{p.x},{p.y}]")) + "]";

    public static string Describe(Site site)
    {
        var b = site.Box;
        return $"mode={site.Mode} · 실내 범위=[{b.x0},{b.y0},{b.x1},{b.y1}] · 외벽 {site.WallTiles.Count}칸 · 출입문 {site.Doors.Count}개 {Fields(site)}";
    }

    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };

    public static bool CanUse(AreaObject o, Dictionary<(int x, int y), int> steps)
    {
        foreach (var t in o.tiles)
            for (int k = 0; k < 4; k++)
            {
                var p = (t.x + Dx[k], t.y + Dy[k]);
                if (steps.ContainsKey(p) && !o.tiles.Contains(p)) return true;
            }
        return false;
    }

    sealed class Search
    {
        readonly BasePlanContext ctx;
        readonly BasePlanGrid g;
        readonly BasePlanVerdict plan = new BasePlanVerdict();
        readonly Tiles opened = new Tiles(), vacated, occupied, solid;
        readonly Tiles keep = new Tiles(), annex = new Tiles(), aisles = new Tiles();
        readonly List<AreaObject> reachable = new List<AreaObject>();
        readonly AIBasePlanAccess before;
        readonly bool hasDoor;
        readonly EdgeGrid edge;
        readonly List<(Site site, Tiles inside, int steps)> choices = new List<(Site, Tiles, int)>();
        readonly HashSet<string> tried = new HashSet<string>(StringComparer.Ordinal);

        public Search(BasePlanContext context, BasePlanVerdict terrain)
        {
            ctx = context;
            g = ctx.Grid;
            if (terrain != null)
            {
                plan.Zones.AddRange(terrain.Zones);
                foreach (var z in terrain.ZoneTiles) plan.ZoneTiles.Add(z.Key, z.Value);
                plan.Digs.AddRange(terrain.Digs);
                plan.Rows.AddRange(terrain.Rows);
                plan.Slots.AddRange(terrain.Slots);
                plan.Moves.AddRange(terrain.Moves);
            }
            // The scratch verdict owns all counters and proposed construction. The input draft stays unchanged.
            foreach (var d in plan.Digs) opened.UnionWith(d.tiles);
            opened.UnionWith(AIBasePlanAccess.PendingWalls(g));
            AIBasePlanAccess.Footprints(plan, out vacated, out occupied, out solid);
            before = AIBasePlanAccess.CheckBoundary(g, plan);
            foreach (var p in before.Steps.Keys)
                if (g.At(p.x, p.y) == 'D' || g.Doors.Contains(p)) { hasDoor = true; break; }
            KeepWorkAreas();
            edge = EdgeMap();
        }

        void KeepWorkAreas()
        {
            var a = g.A;
            keep.Add((a.baseX, a.baseY));
            if (a.hasCore && g.InPlan(a.coreX, a.coreY)) keep.Add((a.coreX, a.coreY));
            foreach (var z in plan.ZoneTiles)
            {
                bool passage = plan.Zones.Exists(zone => zone.Id == z.Key && (zone.Kind == "path" || zone.Kind == "farm"));
                if (passage) aisles.UnionWith(z.Value);
                foreach (var t in z.Value) if (!vacated.Contains(t)) keep.Add(t);
            }
            keep.UnionWith(occupied);
            foreach (var row in plan.Rows)
                foreach (var t in row.Tiles())
                    if (occupied.Contains(t))
                        aisles.Add((t.x + BasePlanRow.Dx(row.Front), t.y + BasePlanRow.Dy(row.Front)));
            keep.UnionWith(aisles);
            foreach (var t in before.Inside)
                if (g.At(t.x, t.y) == 'd' || g.At(t.x, t.y) == 'p') keep.Add(t);
            foreach (var d in g.In.Devices)
                if (d.Active && before.Inside.Contains((d.X, d.Y)) && !vacated.Contains((d.X, d.Y))) keep.Add((d.X, d.Y));

            var movable = new HashSet<AreaObject>();
            if (g.In.Move)
                foreach (var m in AIBasePlanMove.Objects(g)) if (m.Movable) movable.Add(m.Obj);
            foreach (var o in a.objects)
            {
                if (o.tiles.Count == 0 || vacated.Contains(o.tiles[0])) continue;
                if (!AIBasePlanAccess.Facility(o) && !g.In.Devices.Exists(d => d.Active && o.tiles.Contains((d.X, d.Y)))) continue;
                if (CanUse(o, before.CurrentSteps) || CanUse(o, before.Steps)) reachable.Add(o);
                var t = o.tiles[0];
                bool detached = movable.Contains(o) && Math.Abs(t.x - a.baseX) + Math.Abs(t.y - a.baseY) > 12 &&
                    !ctx.RealChests.Exists(c => !vacated.Contains((c.x, c.y)) &&
                        (c.x - t.x) * (c.x - t.x) + (c.y - t.y) * (c.y - t.y) <= 16);
                foreach (var p in o.tiles)
                    if (before.Inside.Contains(p)) (detached ? annex : keep).Add(p);
            }
            annex.ExceptWith(keep);
        }

        bool Buildable((int x, int y) t)
            => !keep.Contains(t) && !g.In.Rail(t.x, t.y) && !g.HasPowerTile(t.x, t.y)
               && AIBasePlanRules.CanBuildBoundary(g, t.x, t.y, opened, vacated, occupied);

        // Flood treats furniture as space and a closed door as a barrier. The separate walk map does the opposite.
        EdgeGrid EdgeMap()
        {
            var b = AIBasePlanSpace.Box(g);
            int n = Math.Max(b.x1 - b.x0, b.y1 - b.y0) + 1;
            var e = new EdgeGrid
            {
                n = n, loX = b.x0, loY = b.y0, seedX = g.A.baseX, seedY = g.A.baseY,
                known = new bool[n * n], pass = new bool[n * n], noPlace = new bool[n * n], wall = new bool[n * n]
            };
            for (int x = b.x0; x <= b.x1; x++)
                for (int y = b.y0; y <= b.y1; y++)
                {
                    if (!g.InPlan(x, y)) continue;
                    int i = e.Idx(x, y);
                    char c = opened.Contains((x, y)) ? 'g' : g.At(x, y);
                    if (c == 'x') c = g.A.At(x, y);
                    if (c == '?') continue;
                    e.wall[i] = AIBasePlanMap.IsWall(c);
                    bool closed = e.wall[i] || c == 'D' || g.Doors.Contains((x, y)) || c == '~' || c == '^';
                    e.known[i] = closed || g.InRange(x, y) || before.Inside.Contains((x, y)) || opened.Contains((x, y));
                    e.pass[i] = e.known[i] && !closed;
                    e.noPlace[i] = !e.pass[i] || !Buildable((x, y));
                }
            return e;
        }

        public List<Site> Run(int limit, bool align)
        {
            bool natural = plan.BoundaryClosed;
            if (natural) Offer(new Tiles(), new Tiles(), "natural", before);
            // A closed rectangular room has no natural necks. Keep its floor, with one outside
            // aisle around the optional built perimeter, instead of boxing in just the furniture.
            if ((choices.Count == 0 || limit > 1) && !(natural && RoomBox()))
            {
                Probe(keep, 1, limit == 1);
                if (choices.Count == 0) Probe(keep, 0, limit == 1);
                if (limit > 1 && annex.Count > 0)
                {
                    var both = new Tiles(keep);
                    both.UnionWith(annex);
                    Probe(both, 1, false);
                }
                if (limit > 1 && choices.Count < limit) Probe(keep, 3, false);
                if (choices.Count < limit || natural || !choices.Exists(c => c.site.Doors.Count > 0))
                    Box();
            }

            choices.Sort((a, b) =>
            {
                int c = Cost(a.site).CompareTo(Cost(b.site));
                if (c == 0) c = b.site.Doors.Count.CompareTo(a.site.Doors.Count);
                if (c == 0) c = a.steps.CompareTo(b.steps);
                return c != 0 ? c : string.CompareOrdinal(Fields(a.site), Fields(b.site));
            });
            var result = new List<Site>();
            if (choices.Count == 0) return result;
            if ((align || limit >= 3) && choices[0].site.Mode == "cave_seal" && AlignEntrance(choices[0].site, choices[0].inside))
            {
                var aligned = choices[choices.Count - 1];
                choices.RemoveAt(choices.Count - 1);
                choices.Insert(align ? 0 : 1, aligned);
            }
            result.Add(choices[0].site);
            // Reserve a slot for a different footprint instead of several shifts of the same doorway.
            if (limit > 1 && choices.Count > 1)
            {
                int different = 1;
                for (int i = 2; i < choices.Count; i++)
                    if (Math.Abs(choices[i].inside.Count - choices[0].inside.Count) >
                        Math.Abs(choices[different].inside.Count - choices[0].inside.Count))
                        different = i;
                result.Add(choices[different].site);
                choices.RemoveAt(different);
            }
            for (int i = 1; i < choices.Count && result.Count < limit; i++) result.Add(choices[i].site);
            return result;
        }

        static int Cost(Site site) => site.WallTiles.Count + site.Doors.Count;

        // Compare the deepest tunnel with a shorter entrance at the end of the occupied room.
        // The new cross-section may cover several openings between existing lengths of wall.
        bool AlignEntrance(Site site, Tiles inside)
        {
            int direction = -1, edgeOfRoom = 0, depth = 1;
            int Project((int x, int y) p, int k) => p.x * Dx[k] + p.y * Dy[k];
            for (int k = 0; k < 4; k++)
            {
                int end = int.MinValue;
                foreach (var t in keep) end = Math.Max(end, Project(t, k));
                foreach (var d in site.Doors)
                    if (Project(d, k) - end - 1 > depth)
                    {
                        depth = Project(d, k) - end - 1;
                        direction = k;
                        edgeOfRoom = end;
                    }
            }
            if (direction < 0) return false;
            for (int offset = 1; offset <= 2; offset++)
            {
                int face = edgeOfRoom + offset;
                var line = new Tiles();
                foreach (var t in inside) if (Project(t, direction) == face) line.Add(t);
                if (line.Count == 0 || line.Count > AIBaseEdgeCore.MaxBatch || !line.IsSubsetOf(before.Inside)) continue;
                var walls = new Tiles(site.WallTiles);
                var doors = new Tiles(site.Doors);
                walls.RemoveWhere(t => Project(t, direction) > face);
                doors.RemoveWhere(t => Project(t, direction) > face);
                foreach (var t in line) if (Buildable(t)) walls.Add(t);
                if (!line.IsSubsetOf(walls) || !HangDoor(walls, doors, Sorted(line))) continue;
                if (Offer(walls, doors, site.Mode)) return true;
            }
            return false;
        }

        void Probe(Tiles anchors, int padding, bool single)
        {
            var dist = AIBaseEdgeCore.Dist(edge, new List<(int x, int y)>(anchors));
            var hold = new List<(int x, int y)>();
            var rim = new Tiles();
            for (int i = 0; i < dist.Length; i++)
            {
                if (dist[i] < 0 || dist[i] > padding) continue;
                int x = edge.loX + i / edge.n, y = edge.loY + i % edge.n;
                hold.Add((x, y));
                // At an irregular S4 edge the only buildable closing tile may be the first outside floor.
                // Treat that tile as closed for this cut only and include it in the actual works.
                for (int k = 0; k < 4; k++)
                {
                    var p = (x: x + Dx[k], y: y + Dy[k]);
                    if (edge.In(p.x, p.y) && !edge.known[edge.Idx(p.x, p.y)] && Buildable(p)) rim.Add(p);
                }
            }
            if (hold.Count == 0 || rim.Count > AIBaseEdgeCore.MaxBlocksOffered) return;
            foreach (var p in rim) edge.known[edge.Idx(p.x, p.y)] = true;
            if (single)
                Fit(AIBaseEdgeCore.CutAt(edge, dist, padding, 0, out _), rim, dist);
            else
            {
                var around = AIBaseEdgeCore.Around(edge, hold);
                var sourceDist = AIBaseEdgeCore.Dist(edge, hold);
                foreach (var cut in around.list) Fit(cut, rim, sourceDist);
            }
            foreach (var p in rim) edge.known[edge.Idx(p.x, p.y)] = false;
        }

        void Fit(EdgeOption cut, Tiles rim, int[] dist)
        {
            if (cut == null || cut.Blocks + rim.Count == 0) return;
            var walls = new Tiles(rim);
            foreach (var gap in cut.gaps) walls.UnionWith(gap.tiles);
            var doors = new Tiles();
            var shift = new List<int>();
            foreach (var gap in cut.gaps)
            {
                if (AtMouth(walls, doors, gap.tiles)) continue;
                // A diagonal minimum cut seals the cave but cannot support a door. Exclude the nearest
                // tile of each such gap and solve once more with the same interior and outside frontier.
                var p = gap.tiles[0];
                foreach (var t in gap.tiles)
                    if (Steps(t) < Steps(p)) p = t;
                shift.Add(edge.Idx(p.x, p.y));
            }
            if (rim.Count > 0)
                foreach (var gap in AIBaseEdgeCore.Group(edge, Sorted(rim))) HangDoor(walls, doors, gap.tiles);
            if (shift.Count > 0)
            {
                foreach (int i in shift) edge.noPlace[i] = true;
                var straight = AIBaseEdgeCore.CutAt(edge, dist, cut.d, cut.margin, out _);
                foreach (int i in shift) edge.noPlace[i] = false;
                if (straight != null && straight.Blocks <= cut.Blocks + 1)
                {
                    var line = new Tiles(rim);
                    foreach (var gap in straight.gaps) line.UnionWith(gap.tiles);
                    var exits = new Tiles();
                    foreach (var gap in straight.gaps) AtMouth(line, exits, gap.tiles);
                    if (rim.Count > 0)
                        foreach (var gap in AIBaseEdgeCore.Group(edge, Sorted(rim))) HangDoor(line, exits, gap.tiles);
                    if (exits.Count > doors.Count && Offer(line, exits, "cave_seal") && straight.Blocks <= cut.Blocks) return;
                }
            }
            Offer(walls, doors, "cave_seal");
        }

        int Steps((int x, int y) p) => before.Steps.TryGetValue(p, out int d) ? d : int.MaxValue;

        // A corridor can start on the very first outside tile. Its last in-range floor belongs
        // to the wider room and may have no walls on either side to support a door.
        bool AtMouth(Tiles walls, Tiles doors, List<(int x, int y)> gap)
        {
            if (HangDoor(walls, doors, gap)) return true;
            var outer = new Tiles();
            foreach (var p in gap)
            {
                bool touches = false;
                for (int k = 0; k < 4; k++)
                {
                    var q = (x: p.x + Dx[k], y: p.y + Dy[k]);
                    if (!edge.In(q.x, q.y) || edge.known[edge.Idx(q.x, q.y)]) continue;
                    if (!Buildable(q) || walls.Contains(q) || doors.Contains(q)) return false;
                    outer.Add(q);
                    touches = true;
                }
                if (!touches) return false;
            }
            if (outer.Count > gap.Count) return false;
            walls.ExceptWith(gap);
            walls.UnionWith(outer);
            if (HangDoor(walls, doors, Sorted(outer))) return true;
            walls.ExceptWith(outer);
            walls.UnionWith(gap);
            return false;
        }

        bool HangDoor(Tiles walls, Tiles doors, List<(int x, int y)> gap)
        {
            int best = -1, bestRun = 0;
            for (int i = 0; i < gap.Count; i++)
            {
                var p = gap[i];
                if (Steps(p) == int.MaxValue || !walls.Remove(p)) continue;
                bool fits = AIBasePlanRules.ExitSpotOk(g, walls, p.x, p.y, opened, vacated, solid);
                walls.Add(p);
                if (!fits) continue;
                // Prefer a straight approach on both sides. A short exit remains a valid alternative.
                int run = 0;
                for (int k = 0; k < 4; k++)
                    for (int n = 1; n <= 4; n++)
                    {
                        var q = (x: p.x + n * Dx[k], y: p.y + n * Dy[k]);
                        if (walls.Contains(q) || !before.Walk(q.x, q.y)) break;
                        run++;
                    }
                if (best < 0 || run > bestRun || run == bestRun && Steps(p) < Steps(gap[best]))
                { best = i; bestRun = run; }
            }
            if (best < 0) return false;
            walls.Remove(gap[best]);
            doors.Add(gap[best]);
            return true;
        }

        bool RoomBox()
        {
            var r = AIBasePlanMap.Box(before.Inside);
            int width = r.x1 - r.x0 + 1, height = r.y1 - r.y0 + 1;
            return width >= 5 && height >= 5 && before.Inside.Count == width * height &&
                TryBox(r.x0 + 1, r.y0 + 1, r.x1 - 1, r.y1 - 1);
        }

        // Where there is no narrow neck, compare a straight perimeter with an aisle around the kept area.
        void Box()
        {
            var b = AIBasePlanMap.Box(keep);
            for (int pad = 2; pad <= 4; pad++)
            {
                int x0 = Math.Min(b.x0 - pad, g.A.baseX - 5), x1 = Math.Max(b.x1 + pad, g.A.baseX + 5);
                int y0 = Math.Min(b.y0 - pad, g.A.baseY - 5), y1 = Math.Max(b.y1 + pad, g.A.baseY + 5);
                if (TryBox(x0, y0, x1, y1)) return;
            }
        }

        bool TryBox(int x0, int y0, int x1, int y1)
        {
            var walls = new Tiles();
            var sides = new List<List<(int x, int y)>>();
            for (int k = 0; k < 4; k++)
            {
                var side = new List<(int x, int y)>();
                for (int j = k < 2 ? y0 : x0; j <= (k < 2 ? y1 : x1); j++)
                {
                    var p = (x: k == 0 ? x0 : k == 1 ? x1 : j, y: k == 2 ? y0 : k == 3 ? y1 : j);
                    if (before.Inside.Contains(p) && Buildable(p) && walls.Add(p)) side.Add(p);
                }
                sides.Add(side);
            }
            var doors = new Tiles();
            foreach (var side in sides) HangDoor(walls, doors, side);
            return doors.Count > 0 && Offer(walls, doors, "perimeter_box");
        }

        static List<(int x, int y)> Sorted(Tiles points)
        {
            var list = new List<(int x, int y)>(points);
            list.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
            return list;
        }

        bool Offer(Tiles walls, Tiles doors, string mode, AIBasePlanAccess access = null)
        {
            if (walls.Count != 0 && doors.Count == 0 && !hasDoor) return false;
            foreach (var p in walls) if (!before.Steps.ContainsKey(p)) return false;
            var site = new Site { Mode = mode };
            site.WallTiles.AddRange(Sorted(walls));
            site.Doors.AddRange(Sorted(doors));
            site.WallSegments.AddRange(AIBasePlanRules.ToRectangles(site.WallTiles));
            if (!tried.Add(Fields(site))) return false;
            if (access == null)
            {
                plan.Walls.Clear();
                plan.Doors.Clear();
                plan.Walls.AddRange(site.WallTiles);
                plan.Doors.AddRange(site.Doors);
                access = AIBasePlanAccess.CheckBoundary(g, plan);
            }
            if (!access.Ok || !plan.BoundaryClosed || plan.BoundaryLeaks != 0 || plan.DoorErrors != 0 ||
                plan.OutsideZoneTiles != 0 || access.Inside.Count == 0) return false;
            foreach (var p in keep)
            {
                if (!access.Inside.Contains(p) && g.At(p.x, p.y) != 'D') return false;
                if ((aisles.Contains(p) || before.Steps.ContainsKey(p) || before.CurrentSteps.ContainsKey(p) && !solid.Contains(p)) &&
                    !access.Indoors.ContainsKey(p)) return false;
            }
            foreach (var o in reachable)
                if (!CanUse(o, o.tiles.Exists(t => keep.Contains(t)) ? access.Indoors : access.Steps)) return false;
            foreach (var s in plan.Slots)
                if (s.By != "seen" && !AIBasePlanAccess.Side(s.X, s.Y, s.W, s.H, access.Indoors)) return false;
            int steps = 0;
            foreach (var p in doors)
            {
                if (!access.Steps.TryGetValue(p, out int d)) return false;
                steps += d;
            }
            site.Box = AIBasePlanMap.Box(access.Inside);
            site.Inside = access.Inside;
            site.Closed = true;
            choices.Add((site, access.Inside, steps));
            return true;
        }
    }
}
