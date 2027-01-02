using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

// Detached counts and descriptions. No tile or entity references survive the report.
public sealed class GoalGroundFacts
{
    public readonly long Tiles, InView, OutOfView, Unloaded;
    public readonly string Ground, Farm, SeedFit, Objects;

    internal GoalGroundFacts(long tiles, long outside, long seen, string ground, string farm, string fit, string objects)
    {
        Tiles = tiles; OutOfView = outside; InView = seen; Unloaded = tiles - outside - seen;
        Ground = ground; Farm = farm; SeedFit = fit; Objects = objects;
    }

    public static GoalGroundFacts CloneOf(GoalGroundFacts f) => f == null ? null :
        new GoalGroundFacts(f.Tiles, f.OutOfView, f.InView, f.Ground, f.Farm, f.SeedFit, f.Objects);
}

public static class AIReportGoalGround
{
    public sealed class Spec
    {
        internal PlaceRef Area;
        internal Dictionary<(int x, int y), byte> Region;
        public string Verb;
    }

    public static Spec TryResolveSpec(string verb, string where, Func<string, BasePlanSlot> slot = null)
    {
        if (verb != "farm" && verb != "place" && verb != "goto" && verb != "clear_floor") return null;
        if (verb == "farm" && where != null && where.StartsWith("region:", StringComparison.Ordinal))
        {
            var points = new Dictionary<(int, int), byte>();
            foreach (var part in where.Substring(7).Split(';'))
                if (AIPlaces.Read("tile:" + part, out var p, out _)) points[(p.X, p.Y)] = 0;
            return points.Count == 0 ? null : new Spec { Verb = verb, Region = points };
        }
        if (!AIPlaces.Read(where, out var r, out _)) return null;
        if (verb == "farm" && r.Kind != "tile" && r.Kind != "rect") return null;
        if (verb == "clear_floor" && r.Kind != "tile" && r.Kind != "rect" && r.Kind != "line") return null;
        if (verb == "goto" && !r.HasTile) return null;
        if (verb == "place" && r.Kind == "plan")
        {
            var b = slot?.Invoke(r.Item);
            if (b == null) return null;
            r = new PlaceRef { Kind = "rect", X = b.X, Y = b.Y,
                X2 = (int)Math.Min(int.MaxValue, (long)b.X + Math.Max(1, b.W) - 1),
                Y2 = (int)Math.Min(int.MaxValue, (long)b.Y + Math.Max(1, b.H) - 1) };
        }
        if ((!r.HasTile && !r.IsShape) || (verb == "place" && r.Kind == "boss")) return null;
        return new Spec { Verb = verb, Area = r };
    }

    public static List<(int x, int y)> CollectVisibleTargetTiles(Spec spec, int vx1, int vy1, int vx2, int vy2,
        out long totalTiles, out long outOfView)
    {
        var result = new List<(int, int)>();
        var r = spec.Area;
        if (spec.Region != null)
        {
            totalTiles = spec.Region.Count;
            for (long x = vx1; x <= vx2; x++)
                for (long y = vy1; y <= vy2; y++)
                    if (spec.Region.ContainsKey(((int)x, (int)y))) result.Add(((int)x, (int)y));
        }
        else
        {
            totalTiles = r.IsShape ? AIPlaces.ShapeCount(r) : 1;
            int x2 = r.IsShape ? r.X2 : r.X, y2 = r.IsShape ? r.Y2 : r.Y;
            int hiX = Math.Min(vx2, Math.Max(r.X, x2)), hiY = Math.Min(vy2, Math.Max(r.Y, y2));
            for (long x = Math.Max(vx1, Math.Min(r.X, x2)); x <= hiX; x++)
                for (long y = Math.Max(vy1, Math.Min(r.Y, y2)); y <= hiY; y++)
                    result.Add(((int)x, (int)y));
        }
        outOfView = totalTiles - result.Count;
        return result;
    }

    public sealed class Tile
    {
        public string Ground, Wall, Crop, Cover;
        public bool? Hoeable, InPlan, Fits;
        public bool Dug, Wet, Ripe, Root, Field, Water, Lava, Pit, Bridge, Ore, Fence, Immune, Pad;
        public readonly HashSet<string> Objects = new HashSet<string>();
        public bool Occupied => Root || Crop != null || Objects.Count > 0 || Wall != null || Fence || Bridge || Water || Lava || Immune;
    }

    // Offset and size already include the object's direction. Count each occupied target tile once per kind.
    public static IEnumerable<(int x, int y)> Footprint(int x, int y, int dx, int dy, int w, int h)
    {
        x += dx;
        y += dy;
        for (int i = 0; i < w; i++)
            for (int j = 0; j < h; j++) yield return (x + i, y + j);
    }

    public static bool CheckSeed(string verb, string mode, Func<bool> actualSeed)
        => verb == "farm" && mode == "plant" && actualSeed();

    static string Counted(string name, int n, bool single, string detail = null)
        => name + (single && n == 1 ? "" : $" {n}칸") + (string.IsNullOrEmpty(detail) ? "" : "(" + detail + ")");

    static string Terrain(Tile t)
    {
        var parts = new List<string>();
        if (t.Ground != null) parts.Add(t.Ground);
        if (t.Cover != null) parts.Add("덮개 " + t.Cover);
        if (t.Wall != null) parts.Add("벽 " + t.Wall);
        if (t.Ore) parts.Add("광석");
        if (t.Water) parts.Add("물");
        if (t.Lava) parts.Add("용암");
        if (t.Pit) parts.Add("구덩이");
        if (t.Bridge) parts.Add("다리");
        if (t.Fence) parts.Add("울타리");
        return parts.Count == 0 ? "바닥 미확인" : string.Join("·", parts);
    }

    static string FarmState(Tile t)
    {
        if (t.Crop != null) return t.Crop + (t.Ripe ? " 익음" : " 자라는 중") + (t.Root ? "·큰뿌리" : "");
        if (t.Root) return "큰뿌리";
        return !t.Dug ? "밭 아님" : t.Occupied ? "점유된 밭" : "일군 빈 밭";
    }

    public static GoalGroundFacts Summarize(long total, long outside, IEnumerable<Tile> observed, string verb, string seed)
    {
        var tiles = new List<Tile>(observed);
        if (tiles.Count == 0) return new GoalGroundFacts(total, outside, 0, null, null, null, null);
        bool single = total == 1 && tiles.Count == 1;
        var terrain = tiles.GroupBy(t => (Name: Terrain(t), Hoe: t.Hoeable))
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Name, StringComparer.Ordinal)
            .Select(g => Counted(g.Key.Name, g.Count(), single, g.Key.Hoe == null ? null : g.Key.Hoe.Value ? "일굴 수 있음" : "일굴 수 없음"));
        string farm = null;
        if (verb == "farm" || tiles.Any(t => t.Dug || t.Root || t.Crop != null || t.InPlan == true || t.Field))
        {
            farm = string.Join(", ", tiles.GroupBy(t => (Name: FarmState(t), Water: t.Dug ? (t.Wet ? "물 줌" : "마름") : null))
                .OrderByDescending(g => g.Key.Water != null).ThenBy(g => g.Key.Name, StringComparer.Ordinal)
                .Select(g => Counted(g.Key.Name, g.Count(), single, g.Key.Water)));
            bool plan = tiles[0].InPlan.HasValue;
            int inside = tiles.Count(t => plan ? t.InPlan == true : t.Field);
            string scope = plan ? "밭 계획" : "담당 밭";
            farm += " · " + scope + (single ? (inside == 1 ? " 안" : " 밖")
                : $" 안 {inside}칸 / 밖 {tiles.Count - inside}칸");
        }

        string fit = null;
        if (verb == "farm" && !string.IsNullOrEmpty(seed) && tiles.Any(t => t.Fits.HasValue))
        {
            var labels = new[] { "심기 가능 빈 밭", "미경작 적합", "점유 적합", "부적합" };
            var rows = new List<string>();
            for (int i = 0; i < labels.Length; i++)
            {
                var group = tiles.Where(t => t.Fits.HasValue && (!t.Fits.Value ? 3 : t.Occupied ? 2 : t.Dug ? 0 : 1) == i).ToList();
                if (i != 0 && group.Count == 0) continue;
                var names = group.Select(t => t.Ground).Where(n => n != null).Distinct().OrderBy(n => n, StringComparer.Ordinal);
                rows.Add(Counted(labels[i], group.Count, single, i == 0 ? null : string.Join("·", names)));
            }
            fit = seed + " " + string.Join(", ", rows);
        }

        var objects = new List<string>();
        if (verb == "place")
        {
            int pad = tiles.Count(t => t.Pad), immune = tiles.Count(t => !t.Pad && t.Immune);
            if (pad > 0) objects.Add(Counted("놓기 불가(코어 받침)", pad, single));
            if (immune > 0) objects.Add(Counted("놓기 불가(보호구역)", immune, single));
        }
        var kinds = tiles.SelectMany(t => t.Objects).GroupBy(id => id)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        foreach (var g in kinds.Take(8)) objects.Add(Counted(g.Key, g.Count(), single));
        if (kinds.Count > 8) objects.Add($"외 {kinds.Count - 8}종");
        return new GoalGroundFacts(total, outside, tiles.Count, string.Join(", ", terrain), farm, fit, string.Join(", ", objects));
    }

    public static string RenderJson(GoalGroundFacts f, Func<string, string> esc)
    {
        var b = new StringBuilder("{\"tiles\":").Append(f.Tiles).Append(",\"in_view\":").Append(f.InView);
        if (f.OutOfView > 0) b.Append(",\"out_of_view\":").Append(f.OutOfView);
        if (f.Unloaded > 0) b.Append(",\"unloaded\":").Append(f.Unloaded);
        void Field(string key, string value)
        {
            if (!string.IsNullOrEmpty(value)) b.Append(",\"").Append(key).Append("\":\"").Append(esc == null ? value : esc(value)).Append('"');
        }
        if (f.InView == 0)
            Field("note", f.Unloaded == 0 ? "화면 밖(미확인)" : f.OutOfView == 0 ? "청크 미로드(미확인)" : "화면 밖·미로드(미확인)");
        else
        {
            Field("ground", f.Ground); Field("farm", f.Farm); Field("seed_fit", f.SeedFit); Field("objects", f.Objects);
        }
        return b.Append('}').ToString();
    }
}
