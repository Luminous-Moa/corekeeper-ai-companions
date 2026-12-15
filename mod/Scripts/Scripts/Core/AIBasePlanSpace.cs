// AIBasePlanSpace — 기지 비전 설계 시뮬(2026-11-22 줄설계 재설계서 3.1; 기지 설계 3판 3.1 · 5절: the base_plan prompt's [공간 표]): the
// base plan window read into a few labelled spaces so the judge takes exact coordinates from a short table instead of counting
// characters on a 64×64 map:
//   R*  open spaces   — the walkable tiles of the window (in the range) that hang together 4-way, with their largest free rectangle
//   L*  wall lines    — straight runs (3+) of free tiles with a wall at their back and a walkable tile in front (a row of stations
//                       or chests set with no gap, its front an aisle)
//   F*  farm flats    — the largest rectangles of hoe ground ('.' 'd' 'g' 'p'), 2 tiles off rail · laid floor (3판 3.4: no door
//                       share — no reason was recorded for it) and objects
// Unity-free (core-tests, Tools/vision-sim). AIBasePlanMap.Prompt puts Table() at the end of the turn-1 text (3판 3.1-7).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class PlanSpaceRoom { public string Id = ""; public int Tiles, X0, Y0, X1, Y1, Steps = -1, BX0, BY0, BX1, BY1; }
public sealed class PlanSpaceLine { public string Id = ""; public int X0, Y0, X1, Y1, Len, Steps = -1; public char Front, Back; }
public sealed class PlanSpaceFarm { public string Id = ""; public int X0, Y0, X1, Y1; public string Grow = ""; }

public sealed class PlanSpace
{
    public readonly List<PlanSpaceRoom> Rooms = new List<PlanSpaceRoom>();
    public readonly List<PlanSpaceLine> Lines = new List<PlanSpaceLine>();
    public readonly List<PlanSpaceFarm> Farms = new List<PlanSpaceFarm>();
    public (int x0, int y0, int x1, int y1) Box;

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string Dir(char d) => d == 'N' ? "북" : d == 'S' ? "남" : d == 'E' ? "동" : "서";

    /// <summary>The table the judge reads (the picture's labels with their world coordinates).</summary>
    public string Table()
    {
        var sb = new StringBuilder();
        sb.Append("[공간 표] 좌표는 월드 칸 좌표다.\n");   // 3판: the text prompt's words (VisionSim TableMin)
        sb.Append("열린 공간(R):\n");
        if (Rooms.Count == 0) sb.Append("  없음\n");
        foreach (var r in Rooms)
            sb.Append($"  {r.Id} 걸을 수 있는 칸 {I(r.Tiles)}개 · 전체 범위 [{I(r.BX0)},{I(r.BY0)},{I(r.BX1)},{I(r.BY1)}] · 안의 가장 큰 빈 직사각 [{I(r.X0)},{I(r.Y0)},{I(r.X1)},{I(r.Y1)}] {I(r.X1 - r.X0 + 1)}×{I(r.Y1 - r.Y0 + 1)} · 기지 지점에서 {(r.Steps < 0 ? "못 감" : I(r.Steps) + "걸음")}\n");
        sb.Append("벽면 줄(L, 등 뒤가 벽이고 앞이 열린 곧은 칸 줄):\n");
        if (Lines.Count == 0) sb.Append("  없음\n");
        foreach (var l in Lines)
            sb.Append($"  {l.Id} from [{I(l.X0)},{I(l.Y0)}] to [{I(l.X1)},{I(l.Y1)}] 길이 {I(l.Len)} · 벽은 {Dir(l.Back)}쪽 · front \"{l.Front}\" · 기지 지점에서 {(l.Steps < 0 ? "못 감" : I(l.Steps) + "걸음")}\n");
        sb.Append("밭 후보(F, 괭이질할 수 있는 땅의 직사각):\n");
        if (Farms.Count == 0) sb.Append("  없음\n");
        foreach (var f in Farms)
            sb.Append($"  {f.Id} [{I(f.X0)},{I(f.Y0)},{I(f.X1)},{I(f.Y1)}] {I(f.X1 - f.X0 + 1)}×{I(f.Y1 - f.Y0 + 1)} ({I((f.X1 - f.X0 + 1) * (f.Y1 - f.Y0 + 1))}칸) · 더 넓힐 수 있는 쪽: {(f.Grow == "" ? "없음" : f.Grow)}\n");
        return sb.ToString();
    }

    public string Json()
    {
        var sb = new StringBuilder("{\"rooms\":[");
        for (int i = 0; i < Rooms.Count; i++) { var r = Rooms[i]; sb.Append(i > 0 ? "," : "").Append($"{{\"id\":\"{r.Id}\",\"tiles\":{I(r.Tiles)},\"rect\":[{I(r.X0)},{I(r.Y0)},{I(r.X1)},{I(r.Y1)}],\"steps\":{I(r.Steps)}}}"); }
        sb.Append("],\"lines\":[");
        for (int i = 0; i < Lines.Count; i++) { var l = Lines[i]; sb.Append(i > 0 ? "," : "").Append($"{{\"id\":\"{l.Id}\",\"from\":[{I(l.X0)},{I(l.Y0)}],\"to\":[{I(l.X1)},{I(l.Y1)}],\"len\":{I(l.Len)},\"front\":\"{l.Front}\",\"steps\":{I(l.Steps)}}}"); }
        sb.Append("],\"farms\":[");
        for (int i = 0; i < Farms.Count; i++) { var f = Farms[i]; sb.Append(i > 0 ? "," : "").Append($"{{\"id\":\"{f.Id}\",\"rect\":[{I(f.X0)},{I(f.Y0)},{I(f.X1)},{I(f.Y1)}]}}"); }
        sb.Append($"],\"box\":[{I(Box.x0)},{I(Box.y0)},{I(Box.x1)},{I(Box.y1)}]}}");
        return sb.ToString();
    }
}

public static class AIBasePlanSpace
{
    public const int MaxRooms = 6, MaxLines = 16, MaxFarms = 3, MinLine = 3, MinRoom = 6, MinFarm = 9, FarmGap = 2;

    public static bool Floor(char c) => c == '.' || c == ',' || c == 'd' || c == 'p' || c == 'g' || c == '=';
    public static bool HoeGround(char c) => c == '.' || c == 'd' || c == 'g' || c == 'p';

    /// <summary>The box the picture and the spaces cover: the main window and the band.</summary>
    public static (int x0, int y0, int x1, int y1) Box(BasePlanGrid g)
    {
        var b = g.Main;
        if (g.HasBand) b = (Math.Min(b.x0, g.Band.x0), Math.Min(b.y0, g.Band.y0), Math.Max(b.x1, g.Band.x1), Math.Max(b.y1, g.Band.y1));
        return b;
    }

    static bool IsWayPoint(BasePlanGrid g, int x, int y) => g.ObjAt.TryGetValue((x, y), out var o) && o.id == "WayPoint";

    /// <summary>Walked on: ground · floor · rail · pads · a door (whoever hung it) · the WayPoint.</summary>
    public static bool Walkable(BasePlanGrid g, int x, int y)
    {
        char c = g.At(x, y);
        return Floor(c) || c == 'r' || c == 'N' || c == 'D' || c == '*' && IsWayPoint(g, x, y);
    }

    /// <summary>A tile a station or a chest may stand on (3판 C5: the slot rule's ground part, AIBasePlanRules.Filler.SlotTile):
    /// ground · laid floor (. , = g — not tilled ground), not the base point and its 4 sides, in the plan and the range (3판: a door's
    /// ring no longer — C5c is gone).</summary>
    public static bool Free(BasePlanGrid g, int x, int y)
    {
        char c = g.At(x, y);
        if (".,=g".IndexOf(c) < 0 || c == '\0' || !g.InPlan(x, y) || !g.InRange(x, y)) return false;
        var a = g.A;
        return Math.Abs(x - a.baseX) + Math.Abs(y - a.baseY) > 1;
    }

    static readonly int[] DX = { 0, 0, 1, -1 }, DY = { 1, -1, 0, 0 };
    static readonly char[] DN = { 'N', 'S', 'E', 'W' };

    /// <summary>Steps from the base point over walkable tiles (-1: not reached).</summary>
    public static Dictionary<(int x, int y), int> Steps(BasePlanGrid g, Func<int, int, bool> walk)
    {
        var d = new Dictionary<(int x, int y), int>();
        var a = g.A; var q = new Queue<(int x, int y)>();
        d[(a.baseX, a.baseY)] = 0; q.Enqueue((a.baseX, a.baseY));
        while (q.Count > 0)
        {
            var t = q.Dequeue();
            for (int k = 0; k < 4; k++)
            {
                var n = (x: t.x + DX[k], y: t.y + DY[k]);
                if (d.ContainsKey(n) || !a.In(n.x, n.y) || !walk(n.x, n.y)) continue;
                d[n] = d[t] + 1; q.Enqueue(n);
            }
        }
        return d;
    }

    public static PlanSpace Read(BasePlanGrid g)
    {
        var s = new PlanSpace { Box = Box(g) };
        var b = s.Box;
        bool InBox(int x, int y) => x >= b.x0 && x <= b.x1 && y >= b.y0 && y <= b.y1;
        bool Open(int x, int y) => InBox(x, y) && g.InPlan(x, y) && g.InRange(x, y) && Walkable(g, x, y);
        var steps = Steps(g, (x, y) => Walkable(g, x, y));
        int StepOf(int x, int y) => steps.TryGetValue((x, y), out int v) ? v : -1;

        // R: the open spaces
        var seen = new HashSet<(int x, int y)>();
        var rooms = new List<(List<(int x, int y)> tiles, int steps)>();
        for (int y = b.y0; y <= b.y1; y++)
            for (int x = b.x0; x <= b.x1; x++)
            {
                if (seen.Contains((x, y)) || !Open(x, y)) continue;
                var comp = new List<(int x, int y)>(); var q = new Queue<(int x, int y)>();
                q.Enqueue((x, y)); seen.Add((x, y));
                int best = -1;
                while (q.Count > 0)
                {
                    var t = q.Dequeue(); comp.Add(t);
                    int st = StepOf(t.x, t.y); if (st >= 0 && (best < 0 || st < best)) best = st;
                    for (int k = 0; k < 4; k++) { var n = (t.x + DX[k], t.y + DY[k]); if (!seen.Contains(n) && Open(n.Item1, n.Item2)) { seen.Add(n); q.Enqueue(n); } }
                }
                if (comp.Count >= MinRoom) rooms.Add((comp, best));
            }
        rooms.Sort((p, q) => p.steps != q.steps ? (p.steps < 0 ? 1 : q.steps < 0 ? -1 : p.steps.CompareTo(q.steps)) : q.tiles.Count.CompareTo(p.tiles.Count));
        foreach (var r in rooms)
        {
            if (s.Rooms.Count >= MaxRooms) break;
            var set = new HashSet<(int x, int y)>(r.tiles);
            var rect = Largest(b, (x, y) => set.Contains((x, y)) && Free(g, x, y));
            if (rect.area <= 0) rect = Largest(b, (x, y) => set.Contains((x, y)));
            var bb = AIBasePlanMap.Box(r.tiles);
            s.Rooms.Add(new PlanSpaceRoom { Id = "R" + (s.Rooms.Count + 1).ToString(CultureInfo.InvariantCulture), Tiles = r.tiles.Count, X0 = rect.x0, Y0 = rect.y0, X1 = rect.x1, Y1 = rect.y1, Steps = r.steps, BX0 = bb.x0, BY0 = bb.y0, BX1 = bb.x1, BY1 = bb.y1 });
        }

        // L: wall lines — a free tile whose back (k) is a wall and whose front (the other way) is walkable in the plan
        var lines = new List<PlanSpaceLine>();
        for (int k = 0; k < 4; k++)
        {
            int fk = k ^ 1;   // N<->S, E<->W
            bool Cand(int x, int y) => InBox(x, y) && Free(g, x, y) && AIBasePlanMap.IsWall(g.At(x + DX[k], y + DY[k])) && Open(x + DX[fk], y + DY[fk]);
            bool horiz = DY[k] != 0;
            if (horiz)
                for (int y = b.y0; y <= b.y1; y++)
                    for (int x = b.x0; x <= b.x1; x++)
                    {
                        if (!Cand(x, y) || Cand(x - 1, y)) continue;
                        int e = x; while (Cand(e + 1, y)) e++;
                        if (e - x + 1 >= MinLine) lines.Add(new PlanSpaceLine { X0 = x, Y0 = y, X1 = e, Y1 = y, Len = e - x + 1, Back = DN[k], Front = DN[fk] });
                    }
            else
                for (int x = b.x0; x <= b.x1; x++)
                    for (int y = b.y1; y >= b.y0; y--)
                    {
                        if (!Cand(x, y) || Cand(x, y + 1)) continue;
                        int e = y; while (Cand(x, e - 1)) e--;
                        if (y - e + 1 >= MinLine) lines.Add(new PlanSpaceLine { X0 = x, Y0 = y, X1 = x, Y1 = e, Len = y - e + 1, Back = DN[k], Front = DN[fk] });
                    }
        }
        foreach (var l in lines)
        {
            int best = -1;
            int fk = Array.IndexOf(DN, l.Front);
            int n = l.Len;
            for (int i = 0; i < n; i++)
            {
                int x = l.X0 + (l.X1 > l.X0 ? i : 0), y = l.Y0 - (l.Y0 > l.Y1 ? i : 0);
                int st = StepOf(x + DX[fk], y + DY[fk]); if (st >= 0 && (best < 0 || st < best)) best = st;
            }
            l.Steps = best;
        }
        lines.Sort((p, q) => p.Steps != q.Steps ? (p.Steps < 0 ? 1 : q.Steps < 0 ? -1 : p.Steps.CompareTo(q.Steps)) : q.Len.CompareTo(p.Len));
        foreach (var l in lines) { if (s.Lines.Count >= MaxLines) break; l.Id = "L" + (s.Lines.Count + 1).ToString(CultureInfo.InvariantCulture); s.Lines.Add(l); }

        // F: farm flats
        var used = new HashSet<(int x, int y)>();
        bool Near(int x, int y)
        {
            for (int dx = -FarmGap; dx <= FarmGap; dx++)
                for (int dy = -FarmGap; dy <= FarmGap; dy++) { char c = g.At(x + dx, y + dy); if (c == 'r' || c == '=') return true; }
            return false;
        }
        bool FarmOk(int x, int y) => InBox(x, y) && g.InPlan(x, y) && g.InRange(x, y) && HoeGround(g.At(x, y)) && !Near(x, y) && Math.Abs(x - g.A.baseX) + Math.Abs(y - g.A.baseY) > 1;
        for (int i = 0; i < MaxFarms; i++)
        {
            var r = Largest(b, (x, y) => FarmOk(x, y) && !used.Contains((x, y)));
            if (r.area < MinFarm) break;
            for (int x = r.x0; x <= r.x1; x++) for (int y = r.y0; y <= r.y1; y++) used.Add((x, y));
            var grow = new List<string>();
            bool Row(int y0, int x0, int x1) { for (int x = x0; x <= x1; x++) if (!FarmOk(x, y0) || used.Contains((x, y0))) return false; return true; }
            bool Col(int x0, int y0, int y1) { for (int y = y0; y <= y1; y++) if (!FarmOk(x0, y) || used.Contains((x0, y))) return false; return true; }
            if (Row(r.y1 + 1, r.x0, r.x1)) grow.Add("북");
            if (Row(r.y0 - 1, r.x0, r.x1)) grow.Add("남");
            if (Col(r.x1 + 1, r.y0, r.y1)) grow.Add("동");
            if (Col(r.x0 - 1, r.y0, r.y1)) grow.Add("서");
            s.Farms.Add(new PlanSpaceFarm { Id = "F" + (i + 1).ToString(CultureInfo.InvariantCulture), X0 = r.x0, Y0 = r.y0, X1 = r.x1, Y1 = r.y1, Grow = string.Join("·", grow) });
        }
        return s;
    }

    /// <summary>The largest rectangle of tiles that pass ok in the box (histogram method).</summary>
    public static (int x0, int y0, int x1, int y1, int area) Largest((int x0, int y0, int x1, int y1) b, Func<int, int, bool> ok)
    {
        (int, int, int, int, int) best = (0, 0, -1, -1, 0);
        int w = b.x1 - b.x0 + 1;
        if (w <= 0 || b.y1 < b.y0) return best;   // an empty box has no rectangle
        var h = new int[w];
        for (int y = b.y1; y >= b.y0; y--)   // from the top row down: h = height of the run ending at this row going up
        {
            for (int i = 0; i < w; i++) h[i] = ok(b.x0 + i, y) ? h[i] + 1 : 0;
            var st = new Stack<int>();
            for (int i = 0; i <= w; i++)
            {
                int cur = i < w ? h[i] : 0;
                while (st.Count > 0 && h[st.Peek()] >= cur)
                {
                    int top = st.Pop(); int height = h[top]; if (height == 0) continue;
                    int left = st.Count > 0 ? st.Peek() + 1 : 0; int width = i - left;
                    int area = height * width;
                    if (area > best.Item5) best = (b.x0 + left, y, b.x0 + i - 1, y + height - 1, area);
                }
                st.Push(i);
            }
        }
        return best;
    }
}
