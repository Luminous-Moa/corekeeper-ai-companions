// AIBaseAreaRules — 호스트 기지 범위 LLM 판단 S1 (설계 2026-11-14-기지범위LLM design.md 3.4 · 3.5 · 7장): the judge's answer read
// and checked, the range made of the zones chosen, the stand-in range when judging fails, and base-areas.json v1.
// Unity-free: core-tests BaseAreaTests. Nothing in the mod calls this yet (S4 wires it; no behaviour changes in S1).
//   Check     the answer {"base":["A","C"],"unsure":["F"],"why":"…"} (one whole JSON object in the text): unknown ids dropped
//             (none left: failure), the base point's zone put in when left out (a warning), a wide zone marked (a warning; at
//             the window's edge: ask once more with the wider window), unsure kept apart (not in the range)
//   Decide    accept / ask again with the error / ask again with the wider window / fall back (설계 7장)
//   Range     inside = the zones' tiles + the doors joining two chosen zones; edge = the walls, fences and doors next to
//             the inside (lava, the unloaded and the window's outside are not edge); doors = the doors on the edge
//   Fallback  the base point's zone + the zones a door joins to it where a person was (placed objects of a person's kind or
//             laid floor), not a wide one; no zone at the base point, or a wide one → null (the radius rule of now,
//             AIShareRules.BaseChestRadius)
//   ToBaseShape / PlanParts   the range as AIBaseGuard.BaseShape or sorted (inside, edge) coordinate lists
//   Moat      기지범위 S4 해자 (사용자 결정 2026-11-15: 기지 둘레 바깥 해자는 "기지로 침"): the water round a range, laid on after
//             the range is settled — a fixed rule, no LLM; the judge's map and prompt are not touched (Covers reads it, 범위 밖)
//   AIBaseAreaSet / AIBaseAreaStore   AIPlayers/<world>/base-areas.json v1 (bases.json is not touched): read, write
//             (path.tmp then File.Replace, as AIBase.SaveBases), a file that does not read is not written over
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class AreaVerdict
{
    public bool Ok;
    public string Error = "";                        // why the answer is not used (Ok false)
    public readonly List<string> Base = new List<string>();     // the zones in the base (checked)
    public readonly List<string> Unsure = new List<string>();
    public readonly List<string> Unknown = new List<string>();  // ids the map has not (dropped)
    public readonly List<string> Wide = new List<string>();     // chosen zones that are wide (AreaZone.Wide; a warning, not refused)
    public readonly List<string> Warnings = new List<string>();
    public bool AddedBase;                           // the base point's zone (map version 3, the core room) was not in the answer and the code put it in
    public bool AskWider;                            // wide zones chosen at the window's edge while the window is under AIBaseAreaMap.AreaMaxR
    public bool Empty;                               // 기지범위 v2 (5장): base [] — no zone is a base (an answer: the core room or the disk of 20 then)
    public bool Local;                               // map version 3: the code's verdict (no trace: the core room), no call made
    // 기지범위 v2 (4장, '끝없이 넓음'): a chosen zone at the edge of the last window (kind "edge") or touching tiles not seen yet with more
    // than EdgeWideTiles tiles (kind "unseen") — the host is told (AIBaseAreaAsk, why "endless")
    public readonly List<(string id, string kind)> Endless = new List<(string id, string kind)>();
    public string Why = "";
}

public sealed class AreaRange
{
    public string Source = "llm";                    // llm | fallback | host
    public readonly List<string> Zones = new List<string>();
    public readonly HashSet<(int x, int y)> Inside = new HashSet<(int x, int y)>();
    public readonly List<(int x, int y)> Edge = new List<(int x, int y)>();
    public readonly List<(int x, int y)> Doors = new List<(int x, int y)>();
    public int Unloaded;                             // 검수 반영 낮음 2: '?' tiles next to the inside (not edge: a hole the record warns of)
    public string Why = "";                          // a stand-in range's reason
    public bool IsDisk;                              // 기지범위 v2 (5장): no zone chosen — the disk of 20 round the base point (AIBaseAreaRules.Disk)
    public bool IsInside(int x, int y) => Inside.Contains((x, y));
    public bool IsEdge(int x, int y) => _edge != null ? _edge.Contains((x, y)) : (_edge = new HashSet<(int x, int y)>(Edge)).Contains((x, y));
    HashSet<(int x, int y)> _edge;
    internal void Changed() => _edge = null;
    /// <summary>C8 검수 M2: a copy to change (AIBaseArea.Pin) — the range handed to other threads (ShareSnap) stays as it was.</summary>
    public AreaRange Copy()
    {
        var c = new AreaRange { Source = Source, Why = Why, Unloaded = Unloaded, IsDisk = IsDisk };
        c.Zones.AddRange(Zones); c.Inside.UnionWith(Inside); c.Edge.AddRange(Edge); c.Doors.AddRange(Doors);
        return c;
    }

    // the range as AIBaseGuard's remembered base (inside, edge; no gap / door side: those are an AI's own plan)
    public BaseShape ToBaseShape()
    {
        var s = new BaseShape();
        foreach (var t in Inside) s.inside.Add(EdgeGrid.Key(t.x, t.y));
        foreach (var t in Edge) if (s.edgeSet.Add(EdgeGrid.Key(t.x, t.y))) s.edge.Add(t);
        s.edge.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));
        return s;
    }
    // Returns sorted inside and edge tile lists for this range.
    public (List<(int x, int y)> inside, List<(int x, int y)> edge) PlanParts()
    {
        var i = new List<(int x, int y)>(Inside);
        i.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
        return (i, new List<(int x, int y)>(Edge));
    }
}

// 기지범위 S4 해자 (사용자 결정 2026-11-15): the water tiles laid on round a range (AIBaseAreaRules.Moat) — not saved: counted again
// from the range and the judged map each time the range changes (AIBaseArea, Rev)
public sealed class AreaMoat
{
    public readonly HashSet<(int x, int y)> Tiles = new HashSet<(int x, int y)>();
    public int Pieces;     // pieces of MoatMin tiles or more (moat)
    public int Small;      // band water tiles in smaller pieces (left out)
    public int Band;       // water tiles in the band (outside the range, near it)
    public bool Contains(int x, int y) => Tiles.Contains((x, y));
}

public static class AIBaseAreaRules
{
    public const int AskMax = 2;                 // 설계 7장: a bad answer is asked once more with the error, then the stand-in
    public const string UnloadedWarn = "범위 둘레에 로드 안 된 칸";   // C3 검수 L3: the record's warning the watch (e) reads — one constant
    public static float RadiusRule => AIShareRules.BaseChestRadius;   // no range at all: the radius rule of now (basewall)
    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };

    // the answer text checked against the map. 검수 반영 낮음 1: the text must hold exactly one whole JSON object (words or a code
    // fence round it are fine); two objects (an answer corrected half way) or a broken one (a comma left out) are a bad answer
    public static AreaVerdict Check(AreaMap m, string raw)
    {
        var v = new AreaVerdict();
        if (m == null) { v.Error = "지도 없음"; return v; }
        v.Warnings.AddRange(m.Warnings);
        var d = Object(raw, out string bad);
        if (d == null) { v.Error = bad; return v; }
        if (!(d.TryGetValue("base", out var bv) && bv is List<object> bl)) { v.Error = "base 칸(구역 이름 목록)이 없음"; return v; }
        v.Why = ExpJson.GetS(d, "why");
        var dropped = new List<string>(); var numbers = new List<string>();
        foreach (var o in bl)
        {
            string id = Id(o, dropped, numbers);
            if (id == "") continue;
            if (!m.ById.ContainsKey(id)) { if (!v.Unknown.Contains(id)) v.Unknown.Add(id); continue; }
            if (!v.Base.Contains(id)) v.Base.Add(id);
        }
        if (d.TryGetValue("unsure", out var uv) && uv is List<object> ul)
            foreach (var o in ul)
            {
                string id = Id(o, dropped, numbers);
                if (id == "") continue;
                if (!m.ById.ContainsKey(id)) { if (!v.Unknown.Contains(id)) v.Unknown.Add(id); continue; }
                if (!v.Base.Contains(id) && !v.Unsure.Contains(id)) v.Unsure.Add(id);
            }
        if (numbers.Count > 0) v.Warnings.Add("숫자로 온 구역 이름을 글자로 읽음: " + string.Join(",", numbers));
        if (dropped.Count > 0) v.Warnings.Add("구역 이름이 아닌 원소 버림: " + string.Join(", ", dropped));
        if (v.Unknown.Count > 0) v.Warnings.Add("모르는 구역 이름 버림: " + string.Join(",", v.Unknown));
        // An empty base [] is accepted as no chosen zone (disk of 20) when no core room exists, or as the core room alone when
        // AlwaysBase exists; unknown-only ids are still rejected before inserting the core room.
        if (v.Base.Count == 0 && v.Unknown.Count > 0) { v.Error = $"아는 구역 이름이 없음(모르는 이름 {string.Join(",", v.Unknown)})"; return v; }
        PutBase(m, v);
        if (v.Base.Count == 0)
        {
            v.Empty = true; v.Ok = true;
            return v;
        }
        // 검수 반영 중간 2 (HEAD 결정): a wide zone chosen is not refused — a warning; only one at the window's edge asks the
        // wider window (a wider window cannot make a closed big zone smaller)
        // the wider window is asked by every tile (EdgeWide) of a chosen zone that is wide or holds dug tiles — a zone the dug tiles
        // keep from being wide still asks it, with no wide warning
        bool edgeWide = false;
        foreach (var id in v.Base) { var z = m.ById[id]; if (z.Wide) v.Wide.Add(id); if (z.EdgeWide && (z.Wide || z.pinned > 0)) edgeWide = true; }
        v.AskWider = edgeWide && m.Input.Radius < AIBaseAreaMap.AreaMaxR;   // 기지범위 v2 (M6): asked wider step by step up to 128
        if (v.Wide.Count > 0)
        {
            var l = new List<string>(); foreach (var id in v.Wide) l.Add($"{id} {m.ById[id].Area}칸" + (m.ById[id].edge ? " 창 끝" : ""));
            v.Warnings.Add("넓음(넓은 구역을 고름): " + string.Join(", ", l));
        }
        // 기지범위 v2 (4장): '끝없이 넓음' — (가) at the edge of the last window, (나) touching tiles not seen yet and big
        // map version 3: (가) the traces still go on past the last window (the enclosure asks a wider one at 128) and the zone reaches the
        // window's edge or the enclosure wall
        foreach (var id in v.Base)
        {
            var z = m.ById[id];
            if (v.AddedBase && z == m.Base) continue;   // the core room the code put in is no 'endless' choice
            bool last = m.Input.Radius >= AIBaseAreaMap.AreaMaxR;
            if (m.Encl != null ? last && m.Encl.Wider && (z.edge || z.ring) : z.edge && last) v.Endless.Add((id, "edge"));
            else if (z.unloadedEdge && z.Area > AIBaseAreaMap.EdgeWideTiles) v.Endless.Add((id, "unseen"));
        }
        if (v.Endless.Count > 0)
        {
            var l = new List<string>(); foreach (var e in v.Endless) l.Add($"{e.id} {m.ById[e.id].Area}칸 r={m.Input.Radius} " + (e.kind == "edge" ? "창 끝" : "못 본 칸에 닿음"));
            v.Warnings.Add(EndlessWarn + ": " + string.Join(", ", l));
        }
        v.Ok = true;
        return v;
    }
    public const string EndlessWarn = "끝없이 넓음";

    // 검수 2 반영 (HEAD 결정): one element of base / unsure as an id — a string (trimmed), a whole JSON number as its digits
    // ("3": the digit ids); anything else (true, an object, a list, null, 1.5) is dropped and said, never silently ("": skip)
    static string Id(object o, List<string> dropped, List<string> numbers)
    {
        if (o is string s) return s.Trim();
        if (o is double d && d == Math.Floor(d) && Math.Abs(d) < 1e9) { string n = ((long)d).ToString(CultureInfo.InvariantCulture); numbers.Add(n); return n; }
        string what = o == null ? "null" : o is bool b ? (b ? "true" : "false") : o is double x ? x.ToString(CultureInfo.InvariantCulture) : o is List<object> ? "[목록]" : o is Dictionary<string, object> ? "{객체}" : o.GetType().Name;
        dropped.Add(what);
        return "";
    }

    // the line added to the prompt when it is asked again after a bad answer
    public static string RetryNote(AreaVerdict v) => $"[앞 답을 쓰지 못함: {v?.Error}] 구역 이름은 지도의 [구역] 줄에 있는 것만 쓴다. 답은 JSON 하나만.";

    public enum Next { Accept, AskAgain, AskWider, Fallback }
    // asked: how many times this map was asked (this answer included); widerTried: this answer is to the wider window.
    // 검수 반영 낮음 4: only for an answer that came back (null = an answer with no text). A failed call (bridge off, a time-out,
    // busy) is not a bad answer: S4 tries the call again on its own clock (설계 7장: 1 · 5 · 15분) and does not call Decide for it.
    public static Next Decide(AreaVerdict v, int asked, bool widerTried)
    {
        if (v == null || !v.Ok) return asked < AskMax ? Next.AskAgain : Next.Fallback;
        return v.AskWider && !widerTried ? Next.AskWider : Next.Accept;
    }

    public static AreaRange Range(AreaMap m, IEnumerable<string> ids, string source = "llm")
    {
        var r = new AreaRange { Source = source };
        var zs = new HashSet<int>();
        if (ids != null)
            foreach (var id in ids)
                if (id != null && m.ById.TryGetValue(id, out var z) && zs.Add(z.index)) r.Zones.Add(id);
        return Make(m, zs, r);
    }

    static AreaRange Make(AreaMap m, HashSet<int> zs, AreaRange r)
    {
        var a = m.Input;
        foreach (int zi in zs) foreach (var t in m.Zones[zi].tiles) r.Inside.Add(t);
        foreach (var d in m.Doors)
        {
            if (d.zones.Count < 2) continue;
            bool all = true; foreach (int zi in d.zones) if (!zs.Contains(zi)) { all = false; break; }
            if (all) foreach (var t in d.tiles) r.Inside.Add(t);
        }
        // 가상 벽 (design-gapwall.md 4장): a gap that touches a chosen zone is the range's too (its edge: the fence's missing tiles)
        foreach (var g in m.Gaps)
        {
            bool touch = false; foreach (int zi in g.zones) if (zs.Contains(zi)) { touch = true; break; }
            if (touch) foreach (var t in g.tiles) r.Inside.Add(t);
        }
        // map version 3: a neck between chosen zones only is the range's whatever its length (a corridor of the base); one that also
        // touches a zone not chosen (or the enclosure wall) only when short (a door frame: GapMax × GapDepthMax tiles at most) — a long one
        // going out is the border. The enclosure wall's tiles are never taken
        foreach (var g in m.Necks)
        {
            bool touch = false, all = g.zones.Count > 0, ring = false;
            foreach (int zi in g.zones) { if (zs.Contains(zi)) touch = true; else all = false; }
            if (!touch) continue;
            foreach (var t in g.tiles) for (int k = 0; k < 4 && !ring; k++) ring = m.IsRing(t.x + Dx[k], t.y + Dy[k]);
            if (all && !ring || g.tiles.Count <= AIBaseAreaMap.GapMax * AIBaseAreaMap.GapDepthMax) foreach (var t in g.tiles) r.Inside.Add(t);
        }
        var seen = new HashSet<(int, int)>();
        foreach (var t in r.Inside)
            for (int k = 0; k < 4; k++)
            {
                int x = t.x + Dx[k], y = t.y + Dy[k];
                if (r.Inside.Contains((x, y))) continue;
                char c = a.At(x, y);
                if (c == '?') { if (seen.Add((x, y))) r.Unloaded++; continue; }   // 검수 반영 낮음 2: counted (a warning), not edge
                if (!(AIBaseAreaMap.IsWall(c) || c == 'D') || !seen.Add((x, y))) continue;
                r.Edge.Add((x, y));
                if (c == 'D') r.Doors.Add((x, y));
            }
        r.Edge.Sort((p, q) => p.x != q.x ? p.x.CompareTo(q.x) : p.y.CompareTo(q.y));
        r.Doors.Sort((p, q) => p.x != q.x ? p.x.CompareTo(q.x) : p.y.CompareTo(q.y));
        r.Changed();
        return r;
    }

    // 기지범위 v2 (사용자 결정 2026-11-26, design-v2.md 3장 · 5장): the base point's zone stand-in range (Fallback) is gone — no zone is a
    // range because the scan started in it. A range with no zone chosen (an empty answer, a failed call with no record before) is the
    // disk of DiskR (20) round the base point: every tile with (x - bx)^2 + (y - by)^2 <= r^2 (AIShareRules.InRadius), its edge the walls
    // and doors next to it by codeAt (null: none). The radius rule of before, as a range every 'inside the base' test reads the same.
    public static AreaRange Disk(int bx, int by, int r = AIBaseAreaMap.DiskR, string source = "llm", Func<int, int, char> codeAt = null)
    {
        var d = new AreaRange { Source = source, IsDisk = true };
        for (int y = by - r; y <= by + r; y++)
            for (int x = bx - r; x <= bx + r; x++)
                if ((long)(x - bx) * (x - bx) + (long)(y - by) * (y - by) <= (long)r * r) d.Inside.Add((x, y));
        if (codeAt != null) Edges(d, codeAt); else d.Changed();
        return d;
    }

    // ------------------------------------------------------------------ S4 C2: the host's pins and the dug tiles laid over a range

    /// <summary>
    /// 설계 6.5 · 6.6 (재검수 N4): the pins laid over a judged (or stand-in) range, in this order —
    ///   1. the range's zones; 2. the host's add, by zone: a zone more than half of whose tiles are add tiles (not a wide one: a
    ///   warning instead); 3. the host's drop, by zone: a zone more than half of whose tiles are drop tiles — never the core room
    ///   (AIBaseAreaMap.AlwaysBase), which is always the base; 4. the dug tiles (add_tiles, tile by tile) but those in a dropped zone or
    ///   on a drop tile — the host's drop wins (a drop tile in the core room is not one); 5. edge and doors again (codeAt: the tile codes
    ///   to use — the live ones for dug tiles; null: the map's).
    /// No pins: r itself. The source stays (llm / fallback / host).
    /// </summary>
    public static AreaRange ApplyPins(AreaMap m, AreaRange r, AreaPins p, List<string> warnings, Func<int, int, char> codeAt = null)
    {
        if (m == null || r == null || p == null || p.Empty) return r;
        var addT = AreaTileRuns.Tiles(p.Add); var dropT = AreaTileRuns.Tiles(p.Drop);
        var core = AIBaseAreaMap.AlwaysBase(m);
        if (core != null) dropT.ExceptWith(core.tiles);
        var zs = new HashSet<int>();
        foreach (var id in r.Zones) if (id != null && m.ById.TryGetValue(id, out var z0)) zs.Add(z0.index);
        var dropped = new HashSet<int>();
        foreach (var z in m.Zones)
        {
            int a = 0, d = 0;
            foreach (var t in z.tiles) { if (addT.Contains(t)) a++; if (dropT.Contains(t)) d++; }
            // 재검수 N4: a wide zone takes no add at all (a pinned room joined to a big cave through a hole: a warning, not put in)
            if (a > 0 && z.Wide) warnings?.Add($"호스트가 넣은 곳이 넓은 구역과 붙음: {z.id} {z.Area}칸 (넣지 않음)");
            else if (2 * a > z.OwnArea) zs.Add(z.index);   // the majority of its own tiles (the dug ones not counted)
            else if (a > 0 && !zs.Contains(z.index)) warnings?.Add($"호스트가 넣은 곳이 더 큰 구역과 붙음: {z.id} {z.Area}칸 가운데 고정 {a}칸 (넣지 않음)");
            if (2 * d > z.OwnArea) { zs.Remove(z.index); dropped.Add(z.index); }   // the core room's drop tiles are gone from dropT above
        }
        AreaRange nr;
        if (r.IsDisk)
        {
            // 기지범위 v2 (M3; 검수 중요 2, HEAD 결정): no zone chosen — the disk stays the range, a zone the host added lies over it (its
            // tiles and doors put in, IsDisk kept: one fact 'the disk is the range'); a drop tile or a dropped zone's tile out of it
            nr = r.Copy(); nr.Zones.Clear();
            if (zs.Count > 0)
            {
                var zr = Make(m, zs, new AreaRange { Source = r.Source, Why = r.Why });
                foreach (var z in m.Zones) if (zs.Contains(z.index)) nr.Zones.Add(z.id);
                foreach (var t in zr.Inside) nr.Inside.Add(t);
            }
            nr.Inside.RemoveWhere(t => { if (dropT.Contains(t)) return true; var z = m.ZoneAt(t.x, t.y); return z != null && dropped.Contains(z.index); });
            nr.IsDisk = true;
            if (zs.Count > 0) Edges(nr, codeAt ?? m.Input.At); else nr.Changed();
        }
        else
        {
            nr = new AreaRange { Source = r.Source, Why = r.Why };
            foreach (var z in m.Zones) if (zs.Contains(z.index)) nr.Zones.Add(z.id);
            nr = Make(m, zs, nr);
        }
        int dug = 0;
        foreach (var g in p.AddTiles)
            foreach (var t in AreaTileRuns.Tiles(g.Runs))
            {
                if (dropT.Contains(t)) continue;
                var z = m.ZoneAt(t.x, t.y);
                if (z != null && dropped.Contains(z.index)) continue;
                if (nr.Inside.Add(t)) dug++;
            }
        if (dug > 0 || codeAt != null) Edges(nr, codeAt ?? m.Input.At);
        return nr;
    }

    /// <summary>
    /// C5b 검수 L2 (설계 6.6 4): what the host's drop keeps out of the range — a drop tile, or a tile of a zone more than half of whose
    /// tiles are drop tiles, ApplyPins' rule 3 · 4; the core room's tiles never (AIBaseAreaMap.AlwaysBase). m null: the drop tiles alone.
    /// </summary>
    public static Func<int, int, bool> Dropped(AreaMap m, AreaPins p)
    {
        if (p == null || p.Drop.Count == 0) return (x, y) => false;
        var dropT = AreaTileRuns.Tiles(p.Drop);
        var core = AIBaseAreaMap.AlwaysBase(m);
        if (core != null) dropT.ExceptWith(core.tiles);
        var zones = new HashSet<int>();
        if (m != null)
            foreach (var z in m.Zones)
            {
                int d = 0; foreach (var t in z.tiles) if (dropT.Contains(t)) d++;
                if (2 * d > z.OwnArea) zones.Add(z.index);
            }
        return (x, y) => { if (dropT.Contains((x, y))) return true; var z = zones.Count > 0 ? m.ZoneAt(x, y) : null; return z != null && zones.Contains(z.index); };
    }

    /// <summary>설계 6.6: tiles put into a range at once (the dug ones), the edge counted again round them (codeAt: the live codes).</summary>
    public static AreaRange AddTiles(AreaRange r, IEnumerable<(int y, int x0, int x1)> runs, Func<int, int, char> codeAt)
    {
        if (r == null) return null;
        bool any = false;
        foreach (var t in AreaTileRuns.Tiles(runs)) any |= r.Inside.Add(t);
        if (any) Edges(r, codeAt);
        return r;
    }

    /// <summary>
    /// S4 C5b (설계 6.6): the dug tiles put into the shared range at once (AIBaseArea.PinTiles), the edge counted again — the added
    /// tiles and their 4 neighbours by their live codes (live: the game's tile read; a dug tile was '#' in the judged map), a door of
    /// the range before stays a door (a door is an object: the live tile read does not see it), every other tile keeps what the range
    /// had (an edge stays an edge; no edge stays none) — so a range with no judged map at hand (its file not read again) is widened
    /// the same. A tile outside the judged window goes in too (6.9). Returns how many tiles were new.
    /// </summary>
    public static int AddLive(AreaRange r, IEnumerable<(int y, int x0, int x1)> runs, Func<int, int, char> live)
    {
        if (r == null || live == null) return 0;
        var add = new List<(int x, int y)>();
        foreach (var t in AreaTileRuns.Tiles(runs)) if (!r.Inside.Contains(t)) add.Add(t);
        if (add.Count == 0) return 0;
        var near = new HashSet<(int x, int y)>();
        foreach (var t in add) { near.Add(t); for (int k = 0; k < 4; k++) near.Add((t.x + Dx[k], t.y + Dy[k])); }
        var oldEdge = new HashSet<(int x, int y)>(r.Edge); var oldDoors = new HashSet<(int x, int y)>(r.Doors);
        AddTiles(r, AreaTileRuns.Of(add), (x, y) => oldDoors.Contains((x, y)) ? 'D' : near.Contains((x, y)) ? live(x, y) : oldEdge.Contains((x, y)) ? '#' : '.');
        return add.Count;
    }

    /// <summary>
    /// 기지 넓히기 1차 X3 (plan-6 3.3 '막은 뒤 S4'): the walls a seal placed counted into the edge — the tiles and their 4 neighbours by their live
    /// codes, a door of the range before stays a door, every other tile keeps what the range had (AddLive's rule, no tile added). Returns how many
    /// edge tiles it has now.
    /// </summary>
    public static int Reedge(AreaRange r, IEnumerable<(int x, int y)> tiles, Func<int, int, char> live)
    {
        if (r == null || tiles == null || live == null) return 0;
        var near = new HashSet<(int x, int y)>();
        foreach (var t in tiles) { near.Add(t); for (int k = 0; k < 4; k++) near.Add((t.x + Dx[k], t.y + Dy[k])); }
        if (near.Count == 0) return r.Edge.Count;
        var oldEdge = new HashSet<(int x, int y)>(r.Edge); var oldDoors = new HashSet<(int x, int y)>(r.Doors);
        Edges(r, (x, y) => oldDoors.Contains((x, y)) ? 'D' : near.Contains((x, y)) ? live(x, y) : oldEdge.Contains((x, y)) ? '#' : '.');
        return r.Edge.Count;
    }

    /// <summary>The edge, the doors and the unloaded count of a range again from its inside, with the S1 rule (Make) and codeAt.</summary>
    public static void Edges(AreaRange r, Func<int, int, char> codeAt)
    {
        r.Edge.Clear(); r.Doors.Clear(); r.Unloaded = 0;
        var seen = new HashSet<(int, int)>();
        foreach (var t in r.Inside)
            for (int k = 0; k < 4; k++)
            {
                int x = t.x + Dx[k], y = t.y + Dy[k];
                if (r.Inside.Contains((x, y))) continue;
                char c = codeAt == null ? '\0' : codeAt(x, y);
                if (c == '?') { if (seen.Add((x, y))) r.Unloaded++; continue; }
                if (!(AIBaseAreaMap.IsWall(c) || c == 'D') || !seen.Add((x, y))) continue;
                r.Edge.Add((x, y));
                if (c == 'D') r.Doors.Add((x, y));
            }
        r.Edge.Sort((p, q) => p.x != q.x ? p.x.CompareTo(q.x) : p.y.CompareTo(q.y));
        r.Doors.Sort((p, q) => p.x != q.x ? p.x.CompareTo(q.x) : p.y.CompareTo(q.y));
        r.Changed();
    }

    // ------------------------------------------------------------------ 기지범위 S4 해자 (사용자 결정 2026-11-15: "기지로 침")

    public const int MoatReach = 3;   // the band: water this near (Chebyshev) the outer face of the wall round the range — 3 tiles out past the wall (2026-11-15: "기지 벽 바깥 몇 칸(예 3칸)"); where no wall stands, this near the inside
    public const int MoatWall = 3;    // the wall round the range: wall tiles walked 8 ways (wall tiles only) from those touching the inside (8 ways), this many layers thick at most
    public const int MoatMin = 8;     // a piece of the band's water (4 ways, inside the band only) this big or bigger is moat

    // a wall tile for the moat: any tile not open (AIBaseAreaMap.IsOpen) — '#' 'B' 'S' 'f', lava / pit '^' and a door 'D' (a door stands in
    // the wall between zones, as the range's edge takes it: Range puts a 'D' in Edge and Doors); not '?' (not loaded) nor past the window
    static bool MoatWallCode(char c) => c != '\0' && c != '?' && !AIBaseAreaMap.IsOpen(c);

    /// <summary>
    /// The moat of a range (사용자 결정 2026-11-15: the moat round the base is the base's — "기지 벽 바깥 몇 칸(예 3칸) 안에서 둘레를 따라 이어진 물"): the
    /// wall round it is the wall tiles (MoatWallCode, not inside) touching an inside tile (8 ways) and those joined to them 8 ways over wall
    /// tiles, MoatWall layers deep at most; its outer face is those of them touching (8 ways) an open tile outside the range. A wall
    /// thicker than MoatWall has no outer face within reach (rock, not a wall a moat runs round): nothing past it. Of the water tiles
    /// ('~') outside the range (not inside; a '~' is open, so the water past the wall is another zone's), those within MoatReach
    /// (Chebyshev) of the outer face — or of an inside tile, where the range meets the water with no wall — make the band; the band's
    /// water joined 4 ways — inside the band only — in pieces of MoatMin tiles or more is moat. A big pond going on past the band gives
    /// its band part only; a pool under MoatMin, water further out, and the ground (a bridge, the ground before a door) are not moat —
    /// the ground cuts a moat into pieces, each counted alone. skip: tiles kept out (the host's drop, Dropped). The tile codes are the
    /// judged map's (a: the window; outside it nothing is water nor wall). Neither the range nor the map is changed: the judge's map
    /// text and prompt are as they were. Null range or map, or no inside: an empty moat.
    /// </summary>
    public static AreaMoat Moat(AreaRange r, AreaInput a, Func<int, int, bool> skip = null)
    {
        var res = new AreaMoat();
        if (r == null || a == null || a.n <= 0 || r.Inside.Count == 0) return res;
        int n = a.n, R = MoatReach, m = n + 2 * R, ox = a.loX - R, oy = a.loY - R;
        // the inside on a grid of the window widened by R (an inside tile past the window still reaches into it: dug tiles, 6.9)
        var ins = new bool[m * m];
        foreach (var t in r.Inside) { int gx = t.x - ox, gy = t.y - oy; if (gx >= 0 && gy >= 0 && gx < m && gy < m) ins[gy * m + gx] = true; }
        char Code(int x, int y) => x < 0 || y < 0 || x >= n || y >= n ? '\0' : a.rows[n - 1 - y][x];   // x, y: window index
        bool In(int x, int y) => ins[(y + R) * m + x + R];                                              // x, y: window index, -1..n
        // the wall round the range: layer 1 touches the inside (8 ways), then 8 ways over wall tiles, MoatWall layers at most (4 ways, the
        // corner of a wall 3 thick would be 5 steps out and the water off it short of 3)
        var layer = new int[n * n]; var walk = new Queue<int>();
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                if (!MoatWallCode(Code(x, y)) || In(x, y)) continue;
                bool touch = false;
                for (int dy = -1; dy <= 1 && !touch; dy++) for (int dx = -1; dx <= 1 && !touch; dx++) touch = In(x + dx, y + dy);
                if (touch) { layer[y * n + x] = 1; walk.Enqueue(y * n + x); }
            }
        while (walk.Count > 0)
        {
            int i = walk.Dequeue(), x = i % n, y = i / n;
            if (layer[i] >= MoatWall) continue;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= n || ny >= n) continue;
                    int j = ny * n + nx;
                    if (layer[j] != 0 || !MoatWallCode(Code(nx, ny)) || In(nx, ny)) continue;
                    layer[j] = layer[i] + 1; walk.Enqueue(j);
                }
        }
        // what the band is measured from: the inside, and the wall's outer face (a wall tile of it touching an open tile outside the range)
        var from = (bool[])ins.Clone();
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                if (layer[y * n + x] == 0) continue;
                bool face = false;
                for (int dy = -1; dy <= 1 && !face; dy++) for (int dx = -1; dx <= 1 && !face; dx++) face = AIBaseAreaMap.IsOpen(Code(x + dx, y + dy)) && !In(x + dx, y + dy);
                if (face) from[(y + R) * m + x + R] = true;
            }
        // near (Chebyshev ≤ R) by two sliding passes: along x, then along y
        var row = new bool[m * m];
        for (int gy = 0; gy < m; gy++)
        {
            int c = 0;
            for (int gx = 0; gx < R && gx < m; gx++) if (from[gy * m + gx]) c++;
            for (int gx = 0; gx < m; gx++)
            {
                int add = gx + R, drop = gx - R - 1;
                if (add < m && from[gy * m + add]) c++;
                if (drop >= 0 && from[gy * m + drop]) c--;
                row[gy * m + gx] = c > 0;
            }
        }
        // the band: water, near, outside the range, not kept out (window tiles only: index (y - loY) * n + (x - loX))
        var band = new bool[n * n];
        for (int y = 0; y < n; y++)
        {
            string line = a.rows[n - 1 - y];
            for (int x = 0; x < n; x++)
            {
                if (line[x] != '~') continue;
                int gx = x + R, gy = y + R; bool near = false;
                for (int k = gy - R; k <= gy + R && !near; k++) near = row[k * m + gx];
                if (!near) continue;
                int wx = a.loX + x, wy = a.loY + y;
                if (r.Inside.Contains((wx, wy)) || skip != null && skip(wx, wy)) continue;
                band[y * n + x] = true; res.Band++;
            }
        }
        // the pieces (4 ways inside the band)
        var seen = new bool[n * n]; var q = new Queue<int>(); var piece = new List<int>();
        for (int s = 0; s < n * n; s++)
        {
            if (!band[s] || seen[s]) continue;
            piece.Clear(); seen[s] = true; q.Enqueue(s);
            while (q.Count > 0)
            {
                int i = q.Dequeue(); piece.Add(i);
                int x = i % n, y = i / n;
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + Dx[k], ny = y + Dy[k];
                    if (nx < 0 || ny < 0 || nx >= n || ny >= n) continue;
                    int j = ny * n + nx;
                    if (band[j] && !seen[j]) { seen[j] = true; q.Enqueue(j); }
                }
            }
            if (piece.Count < MoatMin) { res.Small += piece.Count; continue; }
            res.Pieces++;
            foreach (int i in piece) res.Tiles.Add((a.loX + i % n, a.loY + i / n));
        }
        return res;
    }

    /// <summary>A range covers a tile: inside, edge, or (when given) its moat — AIBaseArea.Covers · CoversAny, and (기지범위-판정-통일
    /// 2026-11-26, 사용자 결정 "기지설계쪽에서 만든 클로드가 인식하는 기지범위로 봐야 해") the shared side's InBase (AIBaseArea.ShareArea):
    /// the one test of a tile in a base's judged range.</summary>
    public static bool Covers(AreaRange r, AreaMoat moat, int x, int y) => r != null && (r.IsInside(x, y) || r.IsEdge(x, y) || moat != null && moat.Contains(x, y));

    /// <summary>True when (x, y) is covered by the range (inside, edge, or moat) or lies within Euclidean marginTiles of any covered tile.</summary>
    public static bool CoversWithin(AreaRange r, AreaMoat moat, int x, int y, int marginTiles, (int x0, int y0, int x1, int y1)? box = null)
    {
        if (r == null) return false;
        if (Covers(r, moat, x, y)) return true;
        if (marginTiles <= 0) return false;
        if (!box.HasValue) box = ShareBox(r, moat);
        if (!box.HasValue) return false;
        var b = box.Value;
        if (x < b.x0 - marginTiles || x > b.x1 + marginTiles || y < b.y0 - marginTiles || y > b.y1 + marginTiles) return false;
        long m2 = (long)marginTiles * marginTiles;
        foreach (var t in r.Inside)
        {
            long dx = x - t.x, dy = y - t.y;
            if (dx * dx + dy * dy <= m2) return true;
        }
        foreach (var t in r.Edge)
        {
            long dx = x - t.x, dy = y - t.y;
            if (dx * dx + dy * dy <= m2) return true;
        }
        if (moat != null)
            foreach (var t in moat.Tiles)
            {
                long dx = x - t.x, dy = y - t.y;
                if (dx * dx + dy * dy <= m2) return true;
            }
        return false;
    }

    /// <summary>True when (x, y) is inside or on the outer wall of a non-disk judged base range.</summary>
    public static bool IsProtectedGatherWall(AreaRange r, int x, int y) => r != null && !r.IsDisk && (r.IsInside(x, y) || r.IsEdge(x, y));

    // 기지범위 C8 12장 7의 ShareUses · WideIds · WideWarn(넓음 미수락 범위는 공용 쪽에서 반경)은 기지범위-판정-통일(2026-11-26, 사용자 결정)
    // 뒤 게임에서 부르는 곳이 없어 지움 — 공용 판정은 넓음 범위도 범위로 씀(AIBaseArea.ShareArea = Covers)
    /// <summary>기지범위 C8 + basestock (12장 알릴 것 3): the bounding box of the tiles Covers answers yes to — inside, edge and (기지범위-판정-통일
    /// 2026-11-26) the moat when given; null: no range or no tile.</summary>
    public static (int x0, int y0, int x1, int y1)? ShareBox(AreaRange r, AreaMoat moat = null)
    {
        if (r == null) return null;
        bool any = false; int x0 = 0, y0 = 0, x1 = 0, y1 = 0;
        void Add((int x, int y) t) { if (!any) { x0 = x1 = t.x; y0 = y1 = t.y; any = true; return; } if (t.x < x0) x0 = t.x; if (t.x > x1) x1 = t.x; if (t.y < y0) y0 = t.y; if (t.y > y1) y1 = t.y; }
        foreach (var t in r.Inside) Add(t);
        foreach (var t in r.Edge) Add(t);
        if (moat != null) foreach (var t in moat.Tiles) Add(t);
        return any ? (x0, y0, x1, y1) : ((int, int, int, int)?)null;
    }

    /// <summary>Map version 3: the linked strong objects and laid floor tiles of the enclosure lying outside inside (the record's and the
    /// watch's case t count them the same way).</summary>
    public static (int strong, int floor) LinkedOut(AreaMap m, HashSet<(int x, int y)> inside)
    {
        if (m?.Encl == null) return (0, 0);
        int s = 0, f = 0;
        foreach (var t in m.Encl.LinkedStrong) if (inside == null || !inside.Contains(t)) s++;
        foreach (var t in m.Encl.LinkedFloor) if (inside == null || !inside.Contains(t)) f++;
        return (s, f);
    }
    /// <summary>
    /// Map version 3 (사용자 결정 2026-11-29 ①, 재검수 N3): the base point's zone with the enclosure (the core room) as a range — null when
    /// the map has no enclosure, the base point is in no zone, or the zone is over WideTiles (then the disk of 20, as before).
    /// </summary>
    public static AreaRange CoreRoom(AreaMap m, string source)
    {
        var z = m?.Encl != null ? m.Base : null;
        if (z == null || z.OwnArea > AIBaseAreaMap.WideTiles) return null;
        return Range(m, new[] { z.id }, source);
    }

    /// <summary>
    /// The range of an accepted answer (llm) with the host's pins laid over it (ApplyPins): no zone chosen — the core room, else the
    /// disk of 20 (emptyCore: the core room stood in); a range the pins leave with no tile — the disk of 20 with the pins laid over it
    /// (WithPins).
    /// </summary>
    public static AreaRange Accepted(AreaMap m, AreaVerdict v, AreaPins pins, List<string> warnings, Func<int, int, char> codeAt, out bool emptyCore)
    {
        var a = m.Input;
        var range = v.Empty ? CoreRoom(m, "llm") ?? Disk(a.baseX, a.baseY, AIBaseAreaMap.DiskR, "llm", a.At) : Range(m, v.Base);
        emptyCore = v.Empty && !range.IsDisk;   // before the pins (a zone the host added over the disk is no core room)
        range = WithPins(m, range, pins, warnings, codeAt);
        if (emptyCore && range.IsDisk) emptyCore = false;   // the pins left nothing: the disk stands in
        return range;
    }

    /// <summary>
    /// A range with the host's pins laid over it (ApplyPins); a zone range the pins leave with no tile (the host dropped every zone
    /// chosen — the core room never goes, so only a base with no core room) — the disk of 20 round the base point with the pins laid
    /// over it, a warning. The judged answer (Accepted) and the host's '/ai base 범위 여기' both lay pins this way.
    /// </summary>
    public static AreaRange WithPins(AreaMap m, AreaRange baseRange, AreaPins pins, List<string> warnings, Func<int, int, char> codeAt)
    {
        var range = ApplyPins(m, baseRange, pins, warnings, codeAt);
        if (m == null || range == null || range.Inside.Count > 0 || range.IsDisk) return range;
        var a = m.Input;
        warnings?.Add("범위가 0칸(호스트가 빼 둔 곳과 겹침) — 기지점 둘레 " + AIBaseAreaMap.DiskR + "칸으로 봄");
        return ApplyPins(m, Disk(a.baseX, a.baseY, AIBaseAreaMap.DiskR, baseRange.Source, a.At), pins, warnings, codeAt);
    }

    /// <summary>
    /// The base point's zone of the enclosure (map version 3: the core room, WideTiles at most) is always the base — an answer that
    /// left it out (including an empty base [] with no unknown id) gets it put in by the code (out of unsure too; AddedBase, a
    /// warning). The host's drop does not take it out (ApplyPins).
    /// </summary>
    static void PutBase(AreaMap m, AreaVerdict v)
    {
        var z = AIBaseAreaMap.AlwaysBase(m);
        if (z == null || v.Base.Contains(z.id)) return;
        v.Base.Insert(0, z.id); v.Unsure.Remove(z.id); v.AddedBase = true;
        v.Warnings.Add($"기지점 구역 {z.id}는 늘 기지라 코드가 넣음");
    }

    // a record of a range for base-areas.json (검수 반영 낮음 5: a stand-in range keeps its reason in why; the map's warnings and
    // the unloaded tiles round the range are kept in the warnings)
    public static AreaRecord Record(AreaMap m, AreaRange r, AreaVerdict v, string member, string model, long unix)
    {
        var a = m.Input;
        var rec = new AreaRecord
        {
            Id = a.baseId, X = a.baseX, Y = a.baseY, Unix = unix, Source = r.Source, Member = member ?? "", Model = model ?? "",
            PromptRev = AIBaseAreaMap.PromptRev, MapHash = AIBaseAreaMap.MapHash(a), LoX = a.loX, LoY = a.loY, N = a.n,
            MapVer = m.Ver,   // 가상 벽 검수 중요 4: the map it was judged on (3: with the enclosure)
            Why = v != null && r.Source != "fallback" ? v.Why ?? "" : r.Why ?? "",
        };
        // 기지범위 v2 (5장, M3; 검수 중요 2): a disk range keeps only what is past the disk in the file (ToRange makes the disk again,
        // with the dug tiles) — the disk flag, edge, doors and zones written by the one SetRange
        rec.SetRange(r);
        if (v != null) { rec.Unsure.AddRange(v.Unsure); rec.Warnings.AddRange(v.Warnings); }
        else rec.Warnings.AddRange(m.Warnings);
        if (r.Unloaded > 0) rec.Warnings.Add($"{UnloadedWarn} {r.Unloaded}개(edge에 들지 않음)");
        // map version 3: the enclosure's box and the linked traces outside the inside (the watch's case t compares them)
        if (m.Encl != null)
        {
            var inside = rec.InsideTiles();
            rec.EnclSet = true; rec.EnclX0 = m.Encl.X0; rec.EnclY0 = m.Encl.Y0; rec.EnclX1 = m.Encl.X1; rec.EnclY1 = m.Encl.Y1;
            var lo = LinkedOut(m, inside); rec.OutStrong = lo.strong; rec.OutFloor = lo.floor;
        }
        // S4 C2 (설계 8.2): the window r, the doors inside, the zones' summaries (chosen · unsure), the map file and its hash
        rec.R = a.Radius;
        foreach (var t in rec.InsideTiles()) if (a.In(t.x, t.y) && a.At(t.x, t.y) == 'D') rec.InnerDoors.Add(t);
        rec.InnerDoors.Sort((p, q) => p.x != q.x ? p.x.CompareTo(q.x) : p.y.CompareTo(q.y));
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in r.Zones) if (id != "*" && named.Add(id) && m.ById.TryGetValue(id, out var z)) rec.Zones.Add(AreaZoneSum.Of(z, "base"));
        if (v != null) foreach (var id in v.Unsure) if (named.Add(id) && m.ById.TryGetValue(id, out var z)) rec.Zones.Add(AreaZoneSum.Of(z, "unsure"));
        // C3 검수 H1 (설계 8.2 state out): the zones of a person's trace next to the range (by a door or one wall) that the judge left out —
        // the watch then knows them as judged (not a new room)
        var chosen = new HashSet<int>(); foreach (var id in r.Zones) if (m.ById.TryGetValue(id, out var cz)) chosen.Add(cz.index);
        foreach (var z in m.Zones)
        {
            if (z.id == "*" || named.Contains(z.id) || !z.HumanNoRail || z.Wide) continue;
            bool next = false; foreach (int o in z.byDoor) next |= chosen.Contains(o); foreach (int o in z.byWall) next |= chosen.Contains(o);
            if (next && named.Add(z.id)) rec.Zones.Add(AreaZoneSum.Of(z, "out"));
        }
        rec.InputFile = AreaRecord.InputFileOf(a.baseId); rec.InputHash = rec.MapHash;
        // 기지범위 v2 (2-2 5, B2): partial — a chosen zone or a base clue zone (the scan's start zone, a person's) touches tiles not seen
        // yet: those '?' tiles kept (row runs, UnseenMax at most) so the watch judges again once they are seen (case p)
        var unseen = new HashSet<(int x, int y)>();
        foreach (var z in m.Zones)
        {
            if (!z.unloadedEdge || !(chosen.Contains(z.index) || z.hasBase || z.HumanNoRail)) continue;
            foreach (var t in z.tiles)
                for (int k = 0; k < 4 && unseen.Count < UnseenMax; k++)
                {
                    int x = t.x + Dx[k], y = t.y + Dy[k];
                    if (a.At(x, y) == '?') unseen.Add((x, y));
                }
        }
        if (unseen.Count > 0) { rec.Partial = true; rec.Unseen.AddRange(AreaTileRuns.Of(unseen)); }
        // 기지범위 v2 (9장 q): a disk range (no zone chosen) — the strong things and the laid floor (no rails) in the disk now, the watch's
        // measure of 'the host built a base here'
        if (r.IsDisk) { var ds = DiskSeen(a, rec.X, rec.Y); rec.DiskStrong = ds.strong; rec.DiskFloor = ds.floor; rec.DiskSeenSet = true; }
        return rec;
    }
    public const int UnseenMax = 512;   // 2-2 5: the '?' tiles a partial record keeps at most

    /// <summary>기지범위 v2 (9장 q): the strong things (AIBaseAreaMap.StrongKinds, not scene) and the laid floor tiles (rails not) of the map
    /// inside the disk of DiskR round (bx, by) — what the watch compares an empty record with.</summary>
    public static (int strong, int floor) DiskSeen(AreaInput a, int bx, int by, int r = AIBaseAreaMap.DiskR)
    {
        if (a == null) return (0, 0);
        bool In(int x, int y) => (long)(x - bx) * (x - bx) + (long)(y - by) * (y - by) <= (long)r * r;
        int strong = 0, floor = 0;
        foreach (var o in a.objects)
        {
            if (o.scene || !AIBaseAreaMap.StrongKinds.Contains(o.kind)) continue;
            foreach (var t in o.tiles) if (In(t.x, t.y)) { strong++; break; }
        }
        for (int y = by - r; y <= by + r; y++)
            for (int x = bx - r; x <= bx + r; x++)
                if (In(x, y) && a.At(x, y) == '=' && !a.rails.Contains((x, y))) floor++;
        return (strong, floor);
    }

    // 검수 반영 낮음 1: the one whole JSON object in the answer text (null: none — bad says why)
    internal static Dictionary<string, object> Object(string raw, out string bad)
    {
        bad = "";
        if (string.IsNullOrWhiteSpace(raw)) { bad = "빈 답"; return null; }
        string found = null; int whole = 0; bool broken = false;
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '{') continue;
            int end = Balanced(raw, i);
            if (end < 0) continue;
            string s = raw.Substring(i, end - i + 1);
            int p = 0;
            if (WellFormed(s, ref p) && Skip(s, ref p) == s.Length) { whole++; found = s; i = end; }
            else broken = true;
        }
        if (whole > 1) { bad = "JSON 객체가 둘 이상"; return null; }
        if (whole == 0) { bad = broken ? "JSON 문법이 틀림" : "JSON 객체가 아님"; return null; }
        // S3 검수 낮음 2(Core, S4 C1): the shape check passed but ExpJson could not read it ("\u12") — said, not "" (RetryNote)
        var d = ExpJson.Parse(found) as Dictionary<string, object>;
        if (d == null) bad = "JSON을 읽지 못함";
        return d;
    }
    // the index of the '}' closing the '{' at i (strings skipped), -1: none
    static int Balanced(string t, int i)
    {
        int depth = 0; bool str = false;
        for (int j = i; j < t.Length; j++)
        {
            char c = t[j];
            if (str) { if (c == '\\') j++; else if (c == '"') str = false; continue; }
            if (c == '"') str = true;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return j;
        }
        return -1;
    }
    static int Skip(string t, ref int p) { while (p < t.Length && char.IsWhiteSpace(t[p])) p++; return p; }
    // a strict JSON value from p (the RFC 8259 shape; ExpJson.Parse reads leniently, so the shape is checked first)
    static bool WellFormed(string t, ref int p)
    {
        Skip(t, ref p);
        if (p >= t.Length) return false;
        char c = t[p];
        if (c == '{' || c == '[')
        {
            char close = c == '{' ? '}' : ']'; p++;
            Skip(t, ref p);
            if (p < t.Length && t[p] == close) { p++; return true; }
            while (true)
            {
                if (c == '{')
                {
                    Skip(t, ref p);
                    if (p >= t.Length || t[p] != '"' || !Str(t, ref p)) return false;
                    Skip(t, ref p);
                    if (p >= t.Length || t[p] != ':') return false;
                    p++;
                }
                if (!WellFormed(t, ref p)) return false;
                Skip(t, ref p);
                if (p >= t.Length) return false;
                if (t[p] == ',') { p++; continue; }
                if (t[p] == close) { p++; return true; }
                return false;
            }
        }
        if (c == '"') return Str(t, ref p);
        foreach (var w in new[] { "true", "false", "null" })
            if (string.CompareOrdinal(t, p, w, 0, w.Length) == 0) { p += w.Length; return true; }
        int s = p;
        if (p < t.Length && t[p] == '-') p++;
        while (p < t.Length && (char.IsDigit(t[p]) || t[p] == '.' || t[p] == 'e' || t[p] == 'E' || t[p] == '+' || t[p] == '-')) p++;
        return p > s && char.IsDigit(t[p - 1]);
    }
    static bool Str(string t, ref int p)
    {
        p++;
        while (p < t.Length)
        {
            char c = t[p];
            if (c == '\\') { p += 2; continue; }
            if (c == '"') { p++; return true; }
            if (c < 0x20 && c != '\t') return false;
            p++;
        }
        return false;
    }
}

// ---------------------------------------------------------------------- base-areas.json v1

public sealed class AreaNote { public long Unix; public string By = "", Text = ""; }
public sealed class AreaOpening { public int X, Y; public long Unix; public string By = "", Why = "", After = "", State = ""; }

public sealed class AreaRecord
{
    public string Id = "base", Source = "llm", Member = "", Model = "", MapHash = "", Why = "";
    public int X, Y, PromptRev, LoX, LoY, N;
    public long Unix;
    public readonly List<(int y, int x0, int x1)> Inside = new List<(int y, int x0, int x1)>();   // runs by row
    public readonly List<(int x, int y)> Edge = new List<(int x, int y)>(), Doors = new List<(int x, int y)>();
    public readonly List<string> ZonesChosen = new List<string>(), Unsure = new List<string>(), Warnings = new List<string>();
    public readonly List<AreaNote> Notes = new List<AreaNote>();
    public readonly List<AreaOpening> Openings = new List<AreaOpening>();
    // S4 C2 (설계 8.2, all optional — an old file reads as before; one of them out of shape is dropped alone with a warning, 검수 M6)
    public int R;                                                        // the judged window's r (0: not known — an old record)
    public readonly List<(int x, int y)> InnerDoors = new List<(int x, int y)>();   // the doors inside the range (joining two chosen zones)
    public readonly List<AreaZoneSum> Zones = new List<AreaZoneSum>();  // the chosen and the unsure zones' summaries
    public readonly List<AreaAsk> Asks = new List<AreaAsk>();          // the questions to the host (9장): one entry a place
    public AreaPins Pins = new AreaPins();                               // the host's pins and the dug tiles (6.5 · 6.6)
    public string InputFile = "", InputHash = "";                        // the judged map file (8.1) and its map_hash
    public static string InputFileOf(string baseId) => "base-area-input-" + (baseId ?? "base") + ".json";
    // 기지범위 v2 (design-v2.md 2-2 5 · 9장, all optional): partial — a chosen / clue zone touched tiles not seen yet (unseen: those tiles);
    // disk_seen — an empty record's strong things and laid floor in the disk of 20 when it was judged (the watch's case q)
    // 가상 벽 검수 중요 4 (HEAD 결정): the map the record was judged on — 1 no gaps (no "map_ver" in the file: every record before the
    // gap commit), 2 with gaps (AIBaseAreaMap.MapVer, GapsFor)
    public int MapVer = 1;
    public bool Partial;
    public readonly List<(int y, int x0, int x1)> Unseen = new List<(int y, int x0, int x1)>();
    public bool DiskSeenSet; public int DiskStrong, DiskFloor;
    // map version 3 (all optional): local — the code decided it (no trace: the core room, no call); empty_core — the judge chose no zone
    // and the core room stands for it; encl — the enclosure's box and the linked traces left outside the inside when it was judged
    public bool Local, EmptyCore;
    // core_redo (optional): a record whose drop pins hold the base point (the core room dropped) was judged once on entering for it;
    // set when that judgement is started, carried to the records after it
    public bool CoreRedone;
    public bool EnclSet; public int EnclX0, EnclY0, EnclX1, EnclY1, OutStrong, OutFloor;
    /// <summary>
    /// 기지범위 v2 검수 중요 2 (HEAD 결정): the one fact 'the disk of 20 is the range' — no zone chosen by the answer (AreaRange.IsDisk,
    /// written "disk":true). A zone the host added lies over the disk (Inside keeps only what is past the disk: the added zones, their
    /// doors); the dug tiles are in Pins. Every reader (ToRange, ApplyPins' caller, the watch's q, the report, Pin) reads this one field.
    /// A file without the field: a v2 record with no zone and no inside is the disk (the format before this field).
    /// </summary>
    public bool Disk;
    public bool IsEmpty => Disk;
    /// <summary>검수 중요 2: the range into the record — the disk flag, the inside (past the disk only, when the disk is the range), edge,
    /// doors, the zones. Record and the host's pins (/ai base 범위 여기) both write a range this way.</summary>
    public void SetRange(AreaRange r)
    {
        Disk = r.IsDisk;
        if (r.IsDisk) { var d = AIBaseAreaRules.Disk(X, Y).Inside; var past = new List<(int x, int y)>(); foreach (var t in r.Inside) if (!d.Contains(t)) past.Add(t); SetInside(past); }
        else SetInside(r.Inside);
        Edge.Clear(); Edge.AddRange(r.Edge); Doors.Clear(); Doors.AddRange(r.Doors);
        ZonesChosen.Clear(); ZonesChosen.AddRange(r.Zones);
    }

    public void SetInside(IEnumerable<(int x, int y)> tiles)
    {
        Inside.Clear();
        var l = new List<(int x, int y)>(tiles ?? new (int, int)[0]);
        l.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
        for (int i = 0; i < l.Count;)
        {
            int j = i;
            while (j + 1 < l.Count && l[j + 1].y == l[i].y && l[j + 1].x == l[j].x + 1) j++;
            Inside.Add((l[i].y, l[i].x, l[j].x));
            i = j + 1;
        }
    }
    public HashSet<(int x, int y)> InsideTiles()
    {
        var s = new HashSet<(int x, int y)>();
        foreach (var r in Inside) for (int x = r.x0; x <= r.x1; x++) s.Add((x, r.y));
        return s;
    }
    // the record as a range again (S4 reads the file into the shared state with this)
    // 기지범위 v2 (5장, M3): an empty record is the disk of 20 round its base point with the dug tiles on it (a drop tile kept out)
    public AreaRange ToRange()
    {
        var r = new AreaRange { Source = Source };
        r.Zones.AddRange(ZonesChosen);
        if (Disk)
        {
            r.IsDisk = true;
            var drop = Pins != null ? AreaTileRuns.Tiles(Pins.Drop) : null;
            foreach (var t in AIBaseAreaRules.Disk(X, Y).Inside) if (drop == null || !drop.Contains(t)) r.Inside.Add(t);
            if (Pins != null) foreach (var t in Pins.DugTiles()) if (drop == null || !drop.Contains(t)) r.Inside.Add(t);
        }
        foreach (var t in InsideTiles()) r.Inside.Add(t);
        r.Edge.AddRange(Edge); r.Doors.AddRange(Doors);
        r.Changed();
        return r;
    }
}

public sealed class AIBaseAreaSet
{
    public const int Version = 1;
    public const string FileName = "base-areas.json";
    public readonly List<AreaRecord> Bases = new List<AreaRecord>();
    public readonly List<string> ReadWarnings = new List<string>();   // S4 C2: optional fields dropped while reading (검수 M6)
    public AreaStopped Stopped;                                       // the host stopped the recognition (AIBaseAreaStop); null: on
    // AIPlayers/<world>/base-areas.json under persistentDataPath (the caller joins it)
    public static string RelPath(string world) => System.IO.Path.Combine("AIPlayers", world ?? "", FileName);

    public AreaRecord Find(string id) => Bases.Find(b => b.Id == id);
    // a new judgement of a base replaces the old one; the host's notes and the openings of the same base point are kept
    public void Put(AreaRecord r, bool keepNotes = true)
    {
        int i = Bases.FindIndex(b => b.Id == r.Id);
        if (i < 0) { Bases.Add(r); return; }
        var old = Bases[i];
        if (keepNotes && old.X == r.X && old.Y == r.Y)
        {
            if (r.Notes.Count == 0) r.Notes.AddRange(old.Notes);
            if (r.Openings.Count == 0) r.Openings.AddRange(old.Openings);
            // S4 C2 (검수 M6): the questions and the pins go on with the base point too (else every judgement asks the same again)
            if (r.Asks.Count == 0) r.Asks.AddRange(old.Asks);
            if (r.Pins.Empty) r.Pins = old.Pins;
        }
        Bases[i] = r;
    }

    public string Write()
    {
        var sb = new StringBuilder();
        sb.Append("{\"version\":").Append(Version);
        AIBaseAreaStop.Write(sb, Stopped);
        sb.Append(",\n\"bases\":[");
        for (int i = 0; i < Bases.Count; i++)
        {
            var b = Bases[i];
            sb.Append(i > 0 ? ",\n" : "\n").Append("{\"id\":").Append(ExpJson.S(b.Id)).Append(",\"x\":").Append(I(b.X)).Append(",\"y\":").Append(I(b.Y))
              .Append(",\"unix\":").Append(L(b.Unix)).Append(",\"source\":").Append(ExpJson.S(b.Source)).Append(",\"member\":").Append(ExpJson.S(b.Member))
              .Append(",\"model\":").Append(ExpJson.S(b.Model)).Append(",\"prompt_rev\":").Append(I(b.PromptRev)).Append(",\"map_hash\":").Append(ExpJson.S(b.MapHash))
              .Append(",\"lo\":{\"x\":").Append(I(b.LoX)).Append(",\"y\":").Append(I(b.LoY)).Append("},\"n\":").Append(I(b.N));
            sb.Append(",\n \"inside\":[");
            for (int j = 0; j < b.Inside.Count; j++) sb.Append(j > 0 ? "," : "").Append('[').Append(I(b.Inside[j].y)).Append(',').Append(I(b.Inside[j].x0)).Append(',').Append(I(b.Inside[j].x1)).Append(']');
            sb.Append("],\n \"edge\":").Append(Tiles(b.Edge)).Append(",\n \"doors\":").Append(Tiles(b.Doors));
            sb.Append(",\n \"zones_chosen\":").Append(ExpJson.Arr(b.ZonesChosen)).Append(",\"unsure\":").Append(ExpJson.Arr(b.Unsure)).Append(",\"why\":").Append(ExpJson.S(b.Why))
              .Append(",\"warnings\":").Append(ExpJson.Arr(b.Warnings));
            sb.Append(",\n \"notes\":[");
            for (int j = 0; j < b.Notes.Count; j++)
                sb.Append(j > 0 ? "," : "").Append("{\"unix\":").Append(L(b.Notes[j].Unix)).Append(",\"by\":").Append(ExpJson.S(b.Notes[j].By)).Append(",\"text\":").Append(ExpJson.S(b.Notes[j].Text)).Append('}');
            sb.Append("],\n \"openings\":[");
            for (int j = 0; j < b.Openings.Count; j++)
            {
                var o = b.Openings[j];
                sb.Append(j > 0 ? "," : "").Append("{\"x\":").Append(I(o.X)).Append(",\"y\":").Append(I(o.Y)).Append(",\"unix\":").Append(L(o.Unix)).Append(",\"by\":").Append(ExpJson.S(o.By))
                  .Append(",\"why\":").Append(ExpJson.S(o.Why)).Append(",\"after\":").Append(ExpJson.S(o.After)).Append(",\"state\":").Append(ExpJson.S(o.State)).Append('}');
            }
            sb.Append(']');
            AreaRecordExtra.Write(sb, b);   // S4 C2: the optional fields, only those with something in them
            sb.Append('}');
        }
        sb.Append("\n]}\n");
        return sb.ToString();
    }

    // false: not whole v1 (one base out of shape fails the whole read, as bases.json)
    public static bool TryRead(string text, out AIBaseAreaSet set)
    {
        set = new AIBaseAreaSet();
        var d = string.IsNullOrWhiteSpace(text) ? null : ExpJson.Parse(text) as Dictionary<string, object>;
        if (d == null || !(d.TryGetValue("version", out var vv) && vv is double v && v == Version)) return false;
        if (!(d.TryGetValue("bases", out var bv) && bv is List<object> bl)) return false;
        foreach (var x in bl)
        {
            if (!(x is Dictionary<string, object> b) || !ReadBase(b, out var r, set.ReadWarnings)) { set = new AIBaseAreaSet(); return false; }
            set.Bases.Add(r);
        }
        set.Stopped = AIBaseAreaStop.Read(d, set.ReadWarnings);
        return true;
    }

    static bool ReadBase(Dictionary<string, object> b, out AreaRecord r, List<string> warn)
    {
        r = new AreaRecord();
        if (!Int(b, "x", out r.X) || !Int(b, "y", out r.Y)) return false;
        r.Id = ExpJson.GetS(b, "id"); if (r.Id == "") return false;
        r.Unix = ExpJson.GetL(b, "unix"); r.Source = ExpJson.GetS(b, "source"); r.Member = ExpJson.GetS(b, "member"); r.Model = ExpJson.GetS(b, "model");
        r.PromptRev = ExpJson.GetI(b, "prompt_rev"); r.MapHash = ExpJson.GetS(b, "map_hash"); r.N = ExpJson.GetI(b, "n"); r.Why = ExpJson.GetS(b, "why");
        var lo = ExpJson.GetO(b, "lo"); if (lo != null) { Int(lo, "x", out r.LoX); Int(lo, "y", out r.LoY); }
        if (!(b.TryGetValue("inside", out var iv) && iv is List<object> il)) return false;
        foreach (var t in il)
        {
            if (!(t is List<object> p) || p.Count != 3 || !Num(p[0], out int y) || !Num(p[1], out int x0) || !Num(p[2], out int x1) || x1 < x0) return false;
            r.Inside.Add((y, x0, x1));
        }
        if (!ReadTiles(b, "edge", r.Edge) || !ReadTiles(b, "doors", r.Doors)) return false;
        r.ZonesChosen.AddRange(ExpJson.GetSA(b, "zones_chosen")); r.Unsure.AddRange(ExpJson.GetSA(b, "unsure")); r.Warnings.AddRange(ExpJson.GetSA(b, "warnings"));
        if (b.TryGetValue("notes", out var nv) && nv is List<object> nl)
            foreach (var t in nl) if (t is Dictionary<string, object> nd) r.Notes.Add(new AreaNote { Unix = ExpJson.GetL(nd, "unix"), By = ExpJson.GetS(nd, "by"), Text = ExpJson.GetS(nd, "text") });
        if (b.TryGetValue("openings", out var ov) && ov is List<object> ol)
            foreach (var t in ol)
            {
                if (!(t is Dictionary<string, object> od) || !Int(od, "x", out int ox) || !Int(od, "y", out int oy)) return false;
                r.Openings.Add(new AreaOpening { X = ox, Y = oy, Unix = ExpJson.GetL(od, "unix"), By = ExpJson.GetS(od, "by"), Why = ExpJson.GetS(od, "why"), After = ExpJson.GetS(od, "after"), State = ExpJson.GetS(od, "state") });
            }
        AreaRecordExtra.Read(b, r, warn);   // S4 C2: the optional fields, each read on its own (one out of shape: dropped, a warning)
        return true;
    }
    static bool ReadTiles(Dictionary<string, object> b, string k, List<(int x, int y)> into)
    {
        if (!b.TryGetValue(k, out var v)) return true;
        if (!(v is List<object> l)) return false;
        foreach (var t in l) { if (!(t is List<object> p) || p.Count != 2 || !Num(p[0], out int x) || !Num(p[1], out int y)) return false; into.Add((x, y)); }
        return true;
    }
    static bool Num(object o, out int v) { v = 0; if (!(o is double d) || d != Math.Floor(d)) return false; v = (int)d; return true; }
    static bool Int(Dictionary<string, object> d, string k, out int v) { v = 0; return d.TryGetValue(k, out var o) && Num(o, out v); }
    static string Tiles(List<(int x, int y)> l)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < l.Count; i++) sb.Append(i > 0 ? "," : "").Append('[').Append(I(l[i].x)).Append(',').Append(I(l[i].y)).Append(']');
        return sb.Append(']').ToString();
    }
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string L(long v) => v.ToString(CultureInfo.InvariantCulture);
}

// The file operations (S4 passes System.IO; core-tests a fake). They throw on an IO failure.
public sealed class AIBaseAreaFiles
{
    public Func<string, bool> Exists;
    public Func<string, string> Read;
    public Action<string, string> Write;     // path, text
    public Action<string, string> Replace;   // tmp, path (path exists: File.Replace(tmp, path, null))
    public Action<string, string> Move;      // from, to (the target replaced)
    public Action<string> Log;
}

public static class AIBaseAreaStore
{
    public enum Load { Read, None, Unreadable }
    // Read: the file (or a whole path.tmp a cut save left); None: no file yet (an empty set, saving is fine); Unreadable: an IO
    // failure — keep nothing, save nothing, read again later. A file that reads but is not whole v1 is kept as path.bad and the
    // set starts empty (logged), as bases.json — 검수 반영 낮음 3: after that move a whole path.tmp is taken, as bases.json does.
    public static Load TryLoad(string path, AIBaseAreaFiles io, out AIBaseAreaSet set)
    {
        set = null;
        try
        {
            bool bad = false;
            if (io.Exists(path))
            {
                if (AIBaseAreaSet.TryRead(io.Read(path), out set)) return Load.Read;
                io.Move(path, path + ".bad"); bad = true;
                io.Log?.Invoke($"BASEAREA: {path} unreadable; kept as {path}.bad");
            }
            if (io.Exists(path + ".tmp") && AIBaseAreaSet.TryRead(io.Read(path + ".tmp"), out set))
            {
                io.Move(path + ".tmp", path);
                io.Log?.Invoke($"BASEAREA: read from {path}.tmp (a save cut short)");
                return Load.Read;
            }
            if (bad) io.Log?.Invoke($"BASEAREA: no whole {path}.tmp either; the base areas start empty");
            set = new AIBaseAreaSet();
            return Load.None;
        }
        catch (Exception e)
        {
            set = null;
            io.Log?.Invoke($"BASEAREA: {path} not read now ({e.GetType().Name}: {e.Message}); not written over, read again later");
            return Load.Unreadable;
        }
    }

    // path.tmp, then Replace onto path (Move when there is no path yet); false: not saved (logged)
    public static bool Save(string path, AIBaseAreaSet set, AIBaseAreaFiles io) => SaveText(path, set?.Write() ?? "", io);
    /// <summary>
    /// S4 C5 (설계 8.1, 검수 L2): the text made on the game thread (set.Write()), written here — on the worker thread — the same way
    /// (path.tmp, then Replace / Move). The set itself never goes to the worker thread.
    /// </summary>
    public static bool SaveText(string path, string text, AIBaseAreaFiles io)
    {
        try
        {
            string tmp = path + ".tmp";
            io.Write(tmp, text);
            if (io.Exists(path)) io.Replace(tmp, path); else io.Move(tmp, path);
            return true;
        }
        catch (Exception e) { io.Log?.Invoke($"BASEAREA: not saved to {path} ({e.GetType().Name}: {e.Message})"); return false; }
    }
}
