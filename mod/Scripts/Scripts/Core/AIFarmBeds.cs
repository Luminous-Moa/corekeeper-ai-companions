// AIFarmBeds — the farm_plan answer's beds (which farm zone tiles take which crop on which ground) read and checked against the
// zone and the blocks. Unity-free (core-tests FARMBEDS).
//   Read     beds:[{seed, ground, rects:[[x1,y1,x2,y2],…]}] — an item not an object, no seed, no rects, a rect not four whole
//            numbers: dropped (a warning); aligned neighbors merged before keeping the first MaxRects. No beds: none (the crops take the tiles of their
//            ground only)
//   Valid    the seed one of the accepted crops; the ground one of the seed's (hoeable) grounds; no ground: the seed's one ground,
//            or with several no ground (that bed takes tiles already of a ground of the seed only)
//   Check    the fit not known (or the zone not read whole): the crops as answered, no tile, no fix. Else in bed order:
//            a bed's tiles — its rects inside the farm zone, not a crop ('p'), not near rail or laid floor, not taken by a bed before;
//            a tile not of the bed's ground is a fix tile — none with the ground fix off or no ground, none next to water or on ground
//            the shovel cannot dig; over the crop's tiles: its fix tiles cut from the back first (then the rest); over MaxFixes fix
//            tiles in the answer: cut from the back; the blocks simulated in bed order (a fix takes one usable block of its ground
//            and gives one of the tile's ground back; none left: the tile dropped, counted short of blocks). Then each crop in the
//            answer's order takes the free tiles already of its ground up to its tiles; what is still short stays planned when
//            widening can bring its ground (digging on and the ground around the zones), else the crop is cut with a why line
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>One bed of the answer: a crop, the ground it is to grow on ("" none: tiles of the seed's grounds only), its rects.</summary>
public sealed class FarmBed
{
    public string Seed = "", Ground = "";
    public readonly List<(int x1, int y1, int x2, int y2)> Rects = new List<(int x1, int y1, int x2, int y2)>();
    public Dictionary<string, object> Extra;   // fields of a saved bed this code does not read (kept as they were)
}

/// <summary>The ground blocks by tileset: usable (base chests + joined members' bags, Ground…Block and Wall…Block together), the
/// host's bag (never used, words only), the item name the words give.</summary>
public sealed class FarmBedStock
{
    public readonly Dictionary<string, int> Usable = new Dictionary<string, int>(StringComparer.Ordinal);
    public readonly Dictionary<string, int> Host = new Dictionary<string, int>(StringComparer.Ordinal);
    public readonly Dictionary<string, string> Item = new Dictionary<string, string>(StringComparer.Ordinal);
    public int UsableOf(string ts) => ts != null && Usable.TryGetValue(ts, out int n) ? n : 0;
    public int HostOf(string ts) => ts != null && Host.TryGetValue(ts, out int n) ? n : 0;
    public string ItemOf(string ts) => ts != null && Item.TryGetValue(ts, out var s) && !string.IsNullOrEmpty(s) ? s : ts + " 블록";
}

/// <summary>A fix tile: (X, Y) of ground Was to become To, for Seed.</summary>
public struct FarmBedFix
{
    public int X, Y;
    public string Was, To, Seed;
    public FarmBedFix(int x, int y, string was, string to, string seed) { X = x; Y = y; Was = was; To = to; Seed = seed; }
}

/// <summary>The check's result: each crop's tiles (its patch: Taken, the fix tiles in it too), the fix tiles in bed order, the blocks
/// left after them by tileset, the why lines.</summary>
public sealed class FarmBedsResult
{
    public readonly List<FarmFitCrop> Crops = new List<FarmFitCrop>();
    public readonly List<FarmBedFix> Fixes = new List<FarmBedFix>();
    public readonly Dictionary<string, int> Spare = new Dictionary<string, int>(StringComparer.Ordinal);
    public readonly List<string> Warnings = new List<string>();
}

public static class AIFarmBeds
{
    public const int MaxRects = 16, MaxFixes = 40;

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static bool Num(object o, out int v) { v = 0; if (!(o is double d) || d != Math.Floor(d) || Math.Abs(d) > 1e9) return false; v = (int)d; return true; }

    /// <summary>The answer's beds as given (shape only).</summary>
    public static List<FarmBed> Read(Dictionary<string, object> answer, List<string> warn)
    {
        var l = new List<FarmBed>();
        if (answer == null || !answer.TryGetValue("beds", out var bv) || bv == null) return l;
        if (!(bv is List<object> bl)) { warn?.Add("beds 버림: 목록이 아님"); return l; }
        for (int i = 0; i < bl.Count; i++)
        {
            if (!(bl[i] is Dictionary<string, object> d)) { warn?.Add($"beds[{I(i)}] 버림: 객체가 아님"); continue; }
            var b = new FarmBed { Seed = ExpJson.GetS(d, "seed").Trim(), Ground = ExpJson.GetS(d, "ground").Trim() };
            if (b.Seed == "") { warn?.Add($"beds[{I(i)}] 버림: seed가 없음"); continue; }
            if (!(d.TryGetValue("rects", out var rv) && rv is List<object> rl) || rl.Count == 0) { warn?.Add($"beds[{I(i)}] {b.Seed} 버림: rects가 없음"); continue; }
            foreach (var r in rl)
            {
                if (!(r is List<object> p) || p.Count != 4 || !Num(p[0], out int a) || !Num(p[1], out int c) || !Num(p[2], out int e) || !Num(p[3], out int f))
                { warn?.Add($"beds[{I(i)}] {b.Seed}: 직사각형이 정수 네 개가 아님 — 그 직사각형 버림"); continue; }
                AddRect(b, (Math.Min(a, e), Math.Min(c, f), Math.Max(a, e), Math.Max(c, f)));
            }
            if (b.Rects.Count == 0) { warn?.Add($"beds[{I(i)}] {b.Seed} 버림: 쓸 직사각형이 없음"); continue; }
            if (b.Rects.Count > MaxRects)
            {
                warn?.Add($"beds[{I(i)}] {b.Seed}: 직사각형 {I(b.Rects.Count)}개 중 앞 {I(MaxRects)}개만 씀");
                b.Rects.RemoveRange(MaxRects, b.Rects.Count - MaxRects);
            }
            l.Add(b);
        }
        return l;
    }

    // Keep the earliest position. Each merge can make a previously unmatched edge line up.
    static void AddRect(FarmBed bed, (int x1, int y1, int x2, int y2) r)
    {
        var rects = bed.Rects;
        int at = rects.Count;
        for (int i = 0; i < rects.Count;)
        {
            var o = rects[i];
            bool vertical = r.x1 == o.x1 && r.x2 == o.x2 && r.y1 <= o.y2 + 1 && o.y1 <= r.y2 + 1;
            bool horizontal = r.y1 == o.y1 && r.y2 == o.y2 && r.x1 <= o.x2 + 1 && o.x1 <= r.x2 + 1;
            if (!vertical && !horizontal) { i++; continue; }
            r = (Math.Min(r.x1, o.x1), Math.Min(r.y1, o.y1), Math.Max(r.x2, o.x2), Math.Max(r.y2, o.y2));
            at = Math.Min(at, i);
            rects.RemoveAt(i);
            i = 0;
        }
        rects.Insert(at, r);
    }

    /// <summary>The beds of accepted crops on one of their grounds (the ground filled when the seed has one); the others dropped.</summary>
    public static List<FarmBed> Valid(IList<FarmBed> beds, FarmPlanVerdict v, FarmFit fit, List<string> warn)
    {
        var l = new List<FarmBed>();
        if (beds == null || v == null) return l;
        var crops = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in v.Crops) crops.Add(c.seed);
        foreach (var b in beds)
        {
            if (!crops.Contains(b.Seed)) { warn?.Add($"bed {b.Seed} 버림: crops에 없는 씨앗"); continue; }
            var g = fit != null ? fit.Grounds(b.Seed) : new List<string>();
            var nb = new FarmBed { Seed = b.Seed, Ground = b.Ground };
            nb.Rects.AddRange(b.Rects);
            if (nb.Ground == "") nb.Ground = g.Count == 1 ? g[0] : "";
            else if (!g.Contains(nb.Ground)) { warn?.Add($"bed {b.Seed} 버림: {b.Ground}는 그 씨앗을 심는 바닥이 아님"); continue; }
            l.Add(nb);
        }
        return l;
    }

    static bool Usable(char c) => c == '.' || c == 'd';   // a bed tile: untilled or tilled empty ground; ',' only as a fix tile

    /// <summary>The beds checked against the zone and the blocks, and each crop's tiles (beds: Valid's).</summary>
    public static FarmBedsResult Check(FarmPlanVerdict v, IList<FarmBed> beds, FarmFit fit, FarmBedStock stock)
    {
        var res = new FarmBedsResult();
        if (v == null) return res;
        if (fit == null || !fit.Known || !fit.ZoneKnown)
        {
            foreach (var c in v.Crops) res.Crops.Add(new FarmFitCrop { Seed = c.seed, Tiles = c.tiles, Why = c.why ?? "" });
            return res;
        }
        var at = new Dictionary<(int x, int y), int>();
        int zx1 = int.MaxValue, zy1 = int.MaxValue, zx2 = int.MinValue, zy2 = int.MinValue;
        for (int i = 0; i < fit.Zone.Count; i++)
        {
            var z = fit.Zone[i];
            at[(z.X, z.Y)] = i;
            zx1 = Math.Min(zx1, z.X); zy1 = Math.Min(zy1, z.Y); zx2 = Math.Max(zx2, z.X); zy2 = Math.Max(zy2, z.Y);
        }
        var tilesOf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in v.Crops) tilesOf[c.seed] = c.tiles;

        // the bed tiles, in bed order: (zone index, fix) per seed
        var taken = new bool[fit.Zone.Count];
        var picked = new List<(int i, bool fix, string seed, string to)>();
        var noDigSaid = new HashSet<string>(StringComparer.Ordinal);
        var ownBedTiles = new HashSet<(string seed, int x, int y)>();
        foreach (var b in beds ?? new List<FarmBed>())
        {
            if (fit.Unknown(b.Seed) || !tilesOf.ContainsKey(b.Seed)) continue;
            foreach (var r in b.Rects)
                for (int y = Math.Min(r.y2, zy2); y >= Math.Max(r.y1, zy1); y--)
                    for (int x = Math.Max(r.x1, zx1); x <= Math.Min(r.x2, zx2); x++)
                        if (at.ContainsKey((x, y))) ownBedTiles.Add((b.Seed, x, y));
        }
        foreach (var b in beds ?? new List<FarmBed>())
        {
            if (fit.Unknown(b.Seed) || !tilesOf.ContainsKey(b.Seed)) continue;
            var g = fit.Grounds(b.Seed);
            int water = 0, before = picked.Count;
            foreach (var r in b.Rects)
                for (int y = Math.Min(r.y2, zy2); y >= Math.Max(r.y1, zy1); y--)
                    for (int x = Math.Max(r.x1, zx1); x <= Math.Min(r.x2, zx2); x++)
                    {
                        if (!at.TryGetValue((x, y), out int i) || taken[i]) continue;
                        var z = fit.Zone[i];
                        if (z.NearRail || z.SprinklerCenter) continue;
                        bool right = b.Ground != "" ? z.Ground == b.Ground : g.Contains(z.Ground);
                        bool plantedOk = z.Code == 'p' && (string.IsNullOrEmpty(z.CropSeed) || z.CropSeed == b.Seed || !ownBedTiles.Contains((z.CropSeed, z.X, z.Y)));
                        if (right && (Usable(z.Code) || plantedOk)) { taken[i] = true; picked.Add((i, false, b.Seed, z.Ground)); continue; }
                        if (right || b.Ground == "" || !fit.GroundOn || string.IsNullOrEmpty(z.Ground)) continue;
                        bool plantedFixOk = z.Code == 'p' && !string.IsNullOrEmpty(z.CropSeed) && z.CropSeed != b.Seed && !ownBedTiles.Contains((z.CropSeed, z.X, z.Y));
                        if (z.Code != '.' && z.Code != 'd' && z.Code != ',' && !plantedFixOk) continue;
                        if (z.NearWater || z.NoDig) { water++; continue; }
                        taken[i] = true; picked.Add((i, true, b.Seed, b.Ground));
                    }
            if (water > 0 && noDigSaid.Add(b.Seed + "|" + b.Ground)) res.Warnings.Add($"{b.Seed}: bed의 {I(water)}칸은 물 옆·삽 불가라 못 팜");
            if (picked.Count == before) res.Warnings.Add($"bed {b.Seed} 버림: 밭 구역 안에 쓸 칸이 없음");
        }
        // over a crop's tiles: its fix tiles cut from the back first, then its other tiles from the back
        foreach (var c in v.Crops)
        {
            int n = 0;
            foreach (var p in picked) if (p.seed == c.seed) n++;
            int cut = 0;
            for (int pass = 0; pass < 2 && n > c.tiles; pass++)
                for (int k = picked.Count - 1; k >= 0 && n > c.tiles; k--)
                    if (picked[k].seed == c.seed && picked[k].fix == (pass == 0)) { taken[picked[k].i] = false; picked.RemoveAt(k); n--; cut++; }
            if (cut > 0) res.Warnings.Add($"{c.seed}: bed 칸이 {I(c.tiles)}칸보다 많아 {I(cut)}칸 뺌");
        }
        // over MaxFixes fix tiles in the answer: cut from the back
        int fixes = 0;
        foreach (var p in picked) if (p.fix) fixes++;
        if (fixes > MaxFixes)
        {
            int over = fixes - MaxFixes;
            for (int k = picked.Count - 1; k >= 0 && fixes > MaxFixes; k--)
                if (picked[k].fix) { taken[picked[k].i] = false; picked.RemoveAt(k); fixes--; }
            res.Warnings.Add($"바꿀 칸이 {I(MaxFixes)}칸을 넘어 뒤쪽 {I(over)}칸 뺌");
        }
        // the blocks simulated in bed order
        var left = new Dictionary<string, int>(stock?.Usable ?? new Dictionary<string, int>(), StringComparer.Ordinal);
        var need = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);   // seed → ground → tiles with no block
        for (int k = 0; k < picked.Count; k++)
        {
            var p = picked[k];
            if (!p.fix) continue;
            var z = fit.Zone[p.i];
            if (left.TryGetValue(p.to, out int b) && b > 0)
            {
                left[p.to] = b - 1;
                left[z.Ground] = (left.TryGetValue(z.Ground, out int w) ? w : 0) + 1;
                res.Fixes.Add(new FarmBedFix(z.X, z.Y, z.Ground, p.to, p.seed));
                continue;
            }
            if (!need.TryGetValue(p.seed, out var ns)) need[p.seed] = ns = new Dictionary<string, int>(StringComparer.Ordinal);
            ns[p.to] = (ns.TryGetValue(p.to, out int m) ? m : 0) + 1;
            taken[p.i] = false; picked.RemoveAt(k); k--;
        }
        foreach (var kv in left) res.Spare[kv.Key] = kv.Value;

        // each crop: its bed tiles, then the free tiles already of its ground; still short — widened, or cut
        foreach (var c in v.Crops)
        {
            if (fit.Unknown(c.seed)) { res.Crops.Add(new FarmFitCrop { Seed = c.seed, Tiles = c.tiles, Why = c.why ?? "" }); continue; }
            var g = fit.Grounds(c.seed);
            var fc = new FarmFitCrop { Seed = c.seed, Why = c.why ?? "" };
            if (fit.SeedItems.TryGetValue(c.seed, out var items)) fc.Ground.AddRange(items);
            int got = 0;
            foreach (var p in picked) if (p.seed == c.seed) { fc.Taken.Add((fit.Zone[p.i].X, fit.Zone[p.i].Y)); got++; }
            for (int i = 0; i < fit.Zone.Count && got < c.tiles; i++)
            {
                var z = fit.Zone[i];
                if (z.NearRail || z.SprinklerCenter) continue;
                bool plantedOk = z.Code == 'p' && (string.IsNullOrEmpty(z.CropSeed) || z.CropSeed == c.seed || !ownBedTiles.Contains((z.CropSeed, z.X, z.Y)));
                if (!taken[i] && (Usable(z.Code) || plantedOk) && g.Contains(z.Ground)) { taken[i] = true; got++; fc.Taken.Add((z.X, z.Y)); }
            }
            int shortBy = c.tiles - got;
            bool widen = false;
            if (shortBy > 0 && fit.DigOn) foreach (var t in g) if (fit.Region.Contains(t)) { widen = true; break; }
            need.TryGetValue(c.seed, out var ns);
            if (shortBy > 0 && !widen)
            {
                fc.Tiles = got; fc.Short = shortBy;
                string where = $"{I(got)}칸만({I(c.tiles)}칸 중, 심는 바닥 {string.Join("·", g)})";
                if (g.Count == 0) fc.Warning = $"{c.seed}: 괭이로 일굴 수 있는 바닥 없음 — 0칸";
                else if (ns != null)
                {
                    int spare = 0;
                    foreach (var t in g) spare += left.TryGetValue(t, out int s) ? s : 0;
                    fc.Blocks = spare;
                    fc.Need = NeedText(c.seed, ns, stock);
                    fc.Warning = $"{c.seed}: 바닥 블록이 모자라 {where} — {fc.Need}";
                }
                else if (!fit.GroundOn) fc.Warning = $"{c.seed}: 바닥 고르기가 꺼져 있어(baseplan-ground.off) {where}";
                else fc.Warning = $"{c.seed}: 밭 구역에 그 바닥도 바꿀 칸도 모자라 {where}";
            }
            else fc.Tiles = c.tiles;
            res.Crops.Add(fc);
        }
        return res;
    }

    /// <summary>"WallStoneBlock 3개 더 있으면 CarrockSeed 3칸(호스트 가방에 5)" — each ground the crop was short of blocks for.</summary>
    public static string NeedText(string seed, IDictionary<string, int> need, FarmBedStock stock)
    {
        var parts = new List<string>();
        if (need == null) return "";
        foreach (var kv in need)
        {
            var sb = new StringBuilder();
            string item = stock != null ? stock.ItemOf(kv.Key) : kv.Key + " 블록";
            sb.Append(item).Append(' ').Append(I(kv.Value)).Append("개 더 있으면 ").Append(seed).Append(' ').Append(I(kv.Value)).Append('칸');
            int host = stock?.HostOf(kv.Key) ?? 0;
            if (host > 0) sb.Append("(호스트 가방에 ").Append(I(host)).Append(')');
            parts.Add(sb.ToString());
        }
        return string.Join(", ", parts);
    }

    // ---- the fit's blocks, the blocks to spare, the judge's text

    public const int MapMax = 48, MapPad = 12;

    /// <summary>Computes an FNV-1a 64-bit hash over the sorted unique (x, y) land coordinates of fit.Zone, ignoring tilesets and crop state.</summary>
    public static string ComputeZoneCoordHash(FarmFit fit, out int tileCount)
    {
        tileCount = 0;
        if (fit == null || !fit.ZoneKnown || fit.Zone.Count == 0) return "";
        var seen = new HashSet<(int x, int y)>();
        var coords = new List<(int x, int y)>(fit.Zone.Count);
        foreach (var z in fit.Zone)
            if (seen.Add((z.X, z.Y))) coords.Add((z.X, z.Y));
        if (coords.Count == 0) return "";
        coords.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
        tileCount = coords.Count;
        ulong h = 14695981039346656037UL;
        foreach (var t in coords)
        {
            string s = I(t.x) + "," + I(t.y);
            foreach (char c in s) { h ^= c; h *= 1099511628211UL; }
            h ^= 0xff; h *= 1099511628211UL;
        }
        return h.ToString("x16", CultureInfo.InvariantCulture);
    }

    /// <summary>The check's stock from the fit: its usable blocks, the host's bag, the item the words name.</summary>
    public static FarmBedStock StockOf(FarmFit fit)
    {
        var s = new FarmBedStock();
        if (fit == null) return s;
        foreach (var kv in fit.Blocks) s.Usable[kv.Key] = kv.Value;
        foreach (var kv in fit.HostBlocks) s.Host[kv.Key] = kv.Value;
        foreach (var kv in fit.BlockItems) s.Item[kv.Key] = kv.Value;
        return s;
    }

    /// <summary>The usable blocks to spare by tileset: the stock now less the blocks of it the fix tiles still to do take when simulated in
    /// order (a fix takes one of its target and gives back one of the tile's ground for the fixes after it).</summary>
    public static Dictionary<string, int> Spare(IEnumerable<FarmBedFix> remaining, IDictionary<string, int> usable)
    {
        var start = new Dictionary<string, int>(StringComparer.Ordinal);
        if (usable != null) foreach (var kv in usable) start[kv.Key] = Math.Max(0, kv.Value);
        var left = new Dictionary<string, int>(start, StringComparer.Ordinal);
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        if (remaining != null)
            foreach (var f in remaining)
            {
                if (string.IsNullOrEmpty(f.To) || !left.TryGetValue(f.To, out int b) || b <= 0) continue;
                left[f.To] = b - 1; used[f.To] = (used.TryGetValue(f.To, out int u) ? u : 0) + 1;
                if (!string.IsNullOrEmpty(f.Was)) left[f.Was] = (left.TryGetValue(f.Was, out int w) ? w : 0) + 1;
            }
        var res = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in start) res[kv.Key] = Math.Max(0, kv.Value - (used.TryGetValue(kv.Key, out int n) ? n : 0));
        return res;
    }

    // the tilesets the judge's text names: the zone's grounds first (its order), then the seeds' grounds
    static List<string> TilesetsOf(FarmFit fit)
    {
        var l = new List<string>();
        foreach (var z in fit.Zone) if (!string.IsNullOrEmpty(z.Ground) && !l.Contains(z.Ground)) l.Add(z.Ground);
        foreach (var kv in fit.SeedGrounds) if (kv.Value != null) foreach (var g in kv.Value) if (!string.IsNullOrEmpty(g) && !l.Contains(g)) l.Add(g);
        return l;
    }

    /// <summary>"[바닥 블록] Stone: GroundStoneBlock 0, WallStoneBlock 4(상자 3, 멤버 가방 1; 호스트 가방 5는 못 씀) · …" — each tileset's
    /// blocks by item: the usable ones (chests, members' bags) and the host's bag apart.</summary>
    public static string BlockLine(FarmFit fit)
    {
        var parts = new List<string>();
        if (fit == null) return "[바닥 블록] 모름";
        foreach (var ts in TilesetsOf(fit))
        {
            var items = new List<FarmBlockPart>();
            foreach (var p in fit.BlockParts) if (p.Tileset == ts && p.Ground) items.Add(p);
            foreach (var p in fit.BlockParts) if (p.Tileset == ts && !p.Ground) items.Add(p);
            if (items.Count == 0) { parts.Add($"{ts}: 블록 없음"); continue; }
            var words = new List<string>();
            foreach (var p in items)
            {
                var sb = new StringBuilder();
                sb.Append(p.Item).Append(' ').Append(I(p.Chest + p.Bag));
                var why = new List<string>();
                if (p.Chest > 0) why.Add($"상자 {I(p.Chest)}");
                if (p.Bag > 0) why.Add($"멤버 가방 {I(p.Bag)}");
                string host = p.Host > 0 ? $"호스트 가방 {I(p.Host)}는 못 씀" : "";
                if (why.Count > 0 || host != "") sb.Append('(').Append(string.Join(", ", why)).Append(why.Count > 0 && host != "" ? "; " : "").Append(host).Append(')');
                words.Add(sb.ToString());
            }
            parts.Add($"{ts}: {string.Join(", ", words)}");
        }
        return "[바닥 블록] " + (parts.Count > 0 ? string.Join(" · ", parts) : "없음");
    }

    // a letter a tileset (its name's letters first, then a..z), the zone's tilesets in order
    static Dictionary<string, char> Letters(IList<string> tilesets)
    {
        var res = new Dictionary<string, char>(StringComparer.Ordinal);
        var used = new HashSet<char>();
        foreach (var ts in tilesets)
        {
            char got = '\0';
            foreach (char ch in ts.ToLowerInvariant()) if (ch >= 'a' && ch <= 'z' && !used.Contains(ch)) { got = ch; break; }
            if (got == '\0') for (char ch = 'a'; ch <= 'z'; ch++) if (!used.Contains(ch)) { got = ch; break; }
            if (got == '\0') got = '?';
            used.Add(got); res[ts] = got;
        }
        return res;
    }

    /// <summary>The farm zone's ground map for the judge: a letter a tileset (lower case untilled, upper case tilled and empty), '@' a crop,
    /// '#' near rail or laid floor, '.' not a zone tile; a head naming the x and y ranges (world coordinates, the rects' too), row heads y, a
    /// line of the x's last digits over their columns; the tiles a fix cannot dig (next
    /// to water, ground the shovel cannot dig) as runs. Over MapMax: the window round the previous beds (MapPad around), else the
    /// zone's top left, and the rest counted by tileset. The zone not read whole: one line '모름'.</summary>
    public static string MapText(FarmFit fit, IList<FarmBed> previous)
    {
        if (fit == null || !fit.ZoneKnown || !fit.Known) return "밭 구역 바닥: 모름";
        if (fit.Zone.Count == 0) return "밭 구역 바닥: 없음";
        var ts = new List<string>();
        foreach (var z in fit.Zone) if (!string.IsNullOrEmpty(z.Ground) && !ts.Contains(z.Ground)) ts.Add(z.Ground);
        var letter = Letters(ts);
        var noHoe = new HashSet<string>(StringComparer.Ordinal);
        foreach (var z in fit.Zone) if (z.Code == ',' && !string.IsNullOrEmpty(z.Ground)) noHoe.Add(z.Ground);
        int zx1 = int.MaxValue, zy1 = int.MaxValue, zx2 = int.MinValue, zy2 = int.MinValue;
        var at = new Dictionary<(int x, int y), FarmZoneTile>();
        foreach (var z in fit.Zone) { at[(z.X, z.Y)] = z; zx1 = Math.Min(zx1, z.X); zy1 = Math.Min(zy1, z.Y); zx2 = Math.Max(zx2, z.X); zy2 = Math.Max(zy2, z.Y); }
        int wx1 = zx1, wy2 = zy2, wx2 = Math.Min(zx2, zx1 + MapMax - 1), wy1 = Math.Max(zy1, zy2 - MapMax + 1);
        if ((zx2 - zx1 >= MapMax || zy2 - zy1 >= MapMax) && previous != null && previous.Count > 0)
        {
            int bx1 = int.MaxValue, by1 = int.MaxValue, bx2 = int.MinValue, by2 = int.MinValue;
            foreach (var b in previous) foreach (var r in b.Rects) { bx1 = Math.Min(bx1, r.x1); by1 = Math.Min(by1, r.y1); bx2 = Math.Max(bx2, r.x2); by2 = Math.Max(by2, r.y2); }
            if (bx1 != int.MaxValue)
            {
                int ax1 = Math.Max(zx1, bx1 - MapPad), ay2 = Math.Min(zy2, by2 + MapPad);
                int ax2 = Math.Min(Math.Min(zx2, bx2 + MapPad), ax1 + MapMax - 1), ay1 = Math.Max(Math.Max(zy1, by1 - MapPad), ay2 - MapMax + 1);
                if (ax1 <= ax2 && ay1 <= ay2) { wx1 = ax1; wx2 = ax2; wy1 = ay1; wy2 = ay2; }   // beds round no zone tile: the top left window
            }
        }
        var sb = new StringBuilder();
        var legend = new List<string>();
        foreach (var t in ts) legend.Add($"{letter[t]} {t}{(noHoe.Contains(t) ? "(괭이 불가)" : "")}");
        sb.Append($"[밭 구역] x={I(wx1)}..{I(wx2)}, y={I(wy1)}..{I(wy2)} (윗줄이 큰 y, 줄 앞 숫자 = y, 맨 윗줄 숫자 = x의 끝자리. x는 x={I(wx1)}부터 한 칸에 1씩 센다. rects는 이 월드 좌표 그대로)\n");
        sb.Append("범례: ").Append(string.Join(" · ", legend)).Append(" · 대문자 = 일군 빈 칸 · @ 작물 · # 쓸 수 없음(레일·깐 바닥 2칸 안) · . 밭 구역 아님\n");
        sb.Append(new string(' ', 7));   // the row heads' width (6 + 1), so each digit stands over its column
        for (int x = wx1; x <= wx2; x++) sb.Append((char)('0' + Math.Abs(x) % 10));
        sb.Append('\n');
        for (int y = wy2; y >= wy1; y--)
        {
            sb.Append(I(y).PadLeft(6)).Append(' ');
            for (int x = wx1; x <= wx2; x++)
            {
                if (!at.TryGetValue((x, y), out var z)) { sb.Append('.'); continue; }
                char lc = '?';
                bool known = !string.IsNullOrEmpty(z.Ground) && letter.TryGetValue(z.Ground, out lc);
                sb.Append(z.Code == 'p' ? '@' : z.NearRail ? '#' : !known ? '?' : z.Code == 'd' ? char.ToUpperInvariant(lc) : lc);
            }
            sb.Append('\n');
        }
        var outside = new Dictionary<string, int>(StringComparer.Ordinal);
        var cant = new List<(int x, int y)>();
        foreach (var z in fit.Zone)
        {
            bool inWin = z.X >= wx1 && z.X <= wx2 && z.Y >= wy1 && z.Y <= wy2;
            if (!inWin) { string g = string.IsNullOrEmpty(z.Ground) ? "?" : z.Ground; outside[g] = (outside.TryGetValue(g, out int n) ? n : 0) + 1; }
            if (z.NearWater || z.NoDig) cant.Add((z.X, z.Y));
        }
        if (outside.Count > 0)
        {
            var o = new List<string>();
            foreach (var kv in outside) o.Add($"{kv.Key} {I(kv.Value)}칸");
            sb.Append("지도 밖 밭 구역: ").Append(string.Join(" · ", o)).Append('\n');
        }
        if (cant.Count > 0)
        {
            var runs = new List<string>();
            foreach (var r in AIFarmPlanFacts.Runs(cant)) runs.Add(r.x0 == r.x1 ? $"({I(r.x0)},{I(r.y)})" : $"({I(r.x0)}..{I(r.x1)},{I(r.y)})");
            sb.Append("못 바꿈(물 옆·삽 불가): ").Append(string.Join(" ", runs)).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>A bed that holds a zone tile of the fit now (a previous bed outside the zone now is not shown again).</summary>
    public static bool InZone(FarmFit fit, FarmBed b)
    {
        if (fit == null || b == null) return false;
        foreach (var z in fit.Zone) foreach (var r in b.Rects) if (z.X >= r.x1 && z.X <= r.x2 && z.Y >= r.y1 && z.Y <= r.y2) return true;
        return false;
    }

    /// <summary>"앞 beds: CarrockSeed Stone [[2,-26,5,-25]] (바꾼 칸 4)" — a previous bed and the fix tiles done in it.</summary>
    public static string PrevLine(FarmBed b, int done)
    {
        var rects = new List<string>();
        foreach (var r in b.Rects) rects.Add($"[{I(r.x1)},{I(r.y1)},{I(r.x2)},{I(r.y2)}]");
        return $"앞 beds: {b.Seed} {(b.Ground == "" ? "(바닥 안 바꿈)" : b.Ground)} [{string.Join(",", rects)}] (바꾼 칸 {I(done)})";
    }
}
