// AIBaseAreaWatch — 기지범위LLM S4 C3 (설계 2026-11-14-기지범위LLM design-s4.md 10장 · 6.9, 2026-11-15): whether the base changed enough
// to judge it again (T3), from the record and a map read again of the same window, and when a range the dug tiles widened to the
// window's edge is judged again with a wider window. Unity-free: core-tests BASEAREAWATCH. Nothing in the mod calls it yet (C7
// wires the 10-minute watch and the wider rejudgement; JudgeFlow's auto gap of 30 minutes holds for both).
//   Changed   a · the edge walls opened (not doors, 3 or more; the dug tiles and an open dig job's tiles with their 8 neighbours
//             not counted: a member opened them) — told, not judged again (이동탐험: break through and close again)
//             b · a new zone of a person's trace (more than 3 strong things or more than 16 tiles of floor, rails not floor) not in
//             the old inside, next to it by a door or one wall — judged again
//             c · more than 15 % of the old inside walled — judged again
//             d · the base point's zone grown past 1.25 × (its old part; the dug tiles not counted) — judged again;
//             d′ · it became wide (a hole to a cave) — told as a, not judged again
//             e · the unloaded tiles round the old range (the record's warning) are loaded now — judged again
//             not looked at: the hash, crops growing, a thing or two, a door's kind (door / owndoor: one 'D'). Fewer than 90 % of the
//             objects of the map judged before: the round is passed over (the guard of 4장)
//   ReadR     every judgement reads at max(64, the record's r) (6.9: a window never narrower than the one the dug tiles needed)
//   ReachEdge the inside (dug tiles in) on the window's edge rows / columns, or a dug tile outside the window (6.9)
//   Wider     64 → 96 → 128 when the range reaches the edge: once when a dig job ends, or after 30 minutes at the edge; once a step;
//             at 128 a warning only
// The open dig jobs (6.7) come in as their tiles (row runs): the base design's AIBasePlan.OpenDigs is wired in C5b, not here.
//   OpenRuns  (C5b) the open dig jobs' tiles as row runs (OpenDig of the base design's Core AIBasePlanData.cs)
//   FillOut   (C5b) the exempt tiles (Exempt) taken out of one edge-fill / repair batch — AIBaseArea.DigTilesOut, the edge's lines
//   Exempt    (S4 DugRuns) also the base design's dug tiles of every job (AIBasePlanSet.DugRuns): the tiles only, for FillExempt
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>What the watch saw (10장): the cases a · b · c · d · d′ · e, whether to judge again (T3), why; Passed: not compared.</summary>
public sealed class WatchVerdict
{
    public readonly List<string> Cases = new List<string>();   // "a", "b", "c", "d", "d'", "e"
    public readonly List<string> Why = new List<string>();
    public bool Rejudge;
    public bool Passed;                                        // the object guard: this round not compared
    public int Opened;                                         // a: edge wall tiles open now (not exempt)
    public string OpenedWallNote = "";                         // a: report text with representative opened wall coordinates
}

/// <summary>6.9: the state of one base's wider rejudgement — since when the range reaches the edge, the steps done.</summary>
public sealed class WiderState
{
    public long ReachSince = -1;                               // unix seconds; -1: not at the edge
    public readonly HashSet<int> StepsDone = new HashSet<int>();   // the r asked for already (96, 128)
    public bool Warned128;
}

public static class AIBaseAreaWatch
{
    public const int OpenedMin = 3;                 // a: 3 tiles or more
    public const int StrongMin = 3, FloorMin = 16;  // b: more than 3 strong things or more than 16 tiles of floor
    public const double WalledShare = 0.15;         // c
    public const double GrowTimes = 1.25;           // d
    public const double FewObjects = JudgeFlow.FewObjects;   // the guard (0.9, as the judgement's)
    public const long WatchEverySec = 10 * 60;      // 10장: every 10 minutes (C7)
    public const long ReachWaitSec = 30 * 60;       // 6.9: at the edge this long → judged wider
    public static readonly int[] Radii = AIBaseAreaMap.AreaSteps;   // 기지범위 v2 (9장): the base range judgement's steps 20 → 40 → 64 → 96 → 128 (6.9 had 64 → 96 → 128)
    public const double UnseenShare = 0.25; public const int UnseenMin = 32;   // 기지범위 v2 (9장 p): a partial record's unseen tiles seen now — 25 % or 32 tiles
    // 검수 v2 사소 3 · 5 (HEAD 결정): the new cases' rejudges (p, q) and an 'unseen' endless question asked again — once an hour at most
    // (one judgement may go up to 5 calls through the steps; the subscription's 8 an hour)
    public const long PqGapSec = 60 * 60;
    /// <summary>검수 v2 사소 5: a rejudge asked by p · q alone (no old case a–e with it) within PqGapSec of the last such one — not asked now.</summary>
    public static bool PqLimited(WatchVerdict w, long lastUnix, long nowUnix)
    {
        if (w == null || !w.Rejudge || lastUnix <= 0 || nowUnix - lastUnix >= PqGapSec) return false;
        // 가상 벽 검수 사소 1: a and d′ judge nothing again (told only) — they do not lift the limit; only an old case that judges again does
        foreach (var c in w.Cases) if (c != "p" && c != "q" && c != "a" && c != "d'") return false;
        return true;
    }
    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };
    public const int MaxDugSpan = 4 * 128;          // S4 DugRuns: a joined dug run at most this long (x1 - x0; 2 × the reader's 128 a job, side by side jobs joined)

    /// <summary>
    /// 6.7 · 10장 a: the tiles the watch does not count as the host's change — the dug tiles (add_tiles, always) and the open dig jobs'
    /// tiles (todo · dug of the 'doing' ones, handed in as row runs) with their 8 neighbours.
    /// S4 DugRuns (FillExempt only; the watch passes none): dugRuns — the base design's dug tiles of every dig job whatever its state
    /// (AIBasePlanSet.DugRuns, joined runs) — go in as the add_tiles do: the tiles themselves, never their neighbours (6.7 2). A run
    /// longer than MaxDugSpan is a broken one and is passed over (never spread: 기지 설계 검수 좋음 6).
    /// </summary>
    public static HashSet<(int x, int y)> Exempt(AreaRecord rec, IEnumerable<(int y, int x0, int x1)> openDigRuns, IEnumerable<(int y, int x0, int x1)> dugRuns = null)
    {
        var s = rec?.Pins != null ? rec.Pins.DugTiles() : new HashSet<(int x, int y)>();
        foreach (var t in AreaTileRuns.Tiles(openDigRuns))
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) s.Add((t.x + dx, t.y + dy));
        if (dugRuns != null)
            foreach (var r in dugRuns)
            {
                int lo = Math.Min(r.x0, r.x1), hi = Math.Max(r.x0, r.x1);
                if ((long)hi - lo > MaxDugSpan) continue;
                for (long x = lo; x <= hi; x++) s.Add(((int)x, r.y));   // long: a run ending at int.MaxValue ends
            }
        return s;
    }

    /// <summary>S4 C5b (6.7): the open dig jobs' tiles as row runs — todo and dug of each job handed (AIBasePlan.OpenDigs gives the 'doing' ones only).</summary>
    public static List<(int y, int x0, int x1)> OpenRuns(IEnumerable<OpenDig> digs)
    {
        var l = new List<(int y, int x0, int x1)>();
        if (digs != null) foreach (var d in digs) { if (d == null) continue; l.AddRange(d.Todo); l.AddRange(d.Dug); }
        return l;
    }

    /// <summary>
    /// S4 C5b (6.7, AIBaseArea.FillExempt): the exempt tiles taken out of one edge-fill / repair batch (its stands and door sides with
    /// them). True: no tile is left — the line is not made. exempt null or empty: the batch as it was (nothing changes).
    /// </summary>
    public static bool FillOut(EdgeBatch b, HashSet<(int x, int y)> exempt)
    {
        if (b == null || exempt == null || exempt.Count == 0 || b.tiles.Count == 0) return false;
        bool paired = b.stands.Count == b.tiles.Count; int n = b.tiles.Count;
        for (int i = b.tiles.Count - 1; i >= 0; i--)
        {
            if (!exempt.Contains(b.tiles[i])) continue;
            b.doorSides.Remove(b.tiles[i]);
            b.tiles.RemoveAt(i);
            if (paired) b.stands.RemoveAt(i);
        }
        // C5b 검수 L1: a batch that lost a tile does not close its gap (the dug tile stays open) — no 'closes' words, no outside line
        if (b.tiles.Count != n) { b.closesGap = false; b.closesToDoor = false; b.closeTile = null; }
        return b.tiles.Count == 0;
    }

    /// <summary>
    /// 10장: the record against a map read again of its window. prevObjects: the objects of the map judged before (-1: not known);
    /// openDigRuns: the open dig jobs' tiles (null: none).
    /// </summary>
    public static WatchVerdict Changed(AreaRecord rec, AreaMap m, int prevObjects = -1, IEnumerable<(int y, int x0, int x1)> openDigRuns = null)
    {
        var w = new WatchVerdict();
        if (rec == null || m == null) { w.Passed = true; w.Why.Add("기록이나 지도 없음"); return w; }
        var a = m.Input;
        // C3 검수 L2: a map of another base point (the base moved) is not compared with this record
        if (rec.X != a.baseX || rec.Y != a.baseY) { w.Passed = true; w.Why.Add($"기지 지점이 다름(기록 {rec.X},{rec.Y} · 지도 {a.baseX},{a.baseY}) — 견주지 않음"); return w; }
        if (prevObjects > 0 && a.objects.Count < prevObjects * FewObjects)
        {
            w.Passed = true; w.Why.Add($"물체 수가 앞 판단보다 적음({a.objects.Count}/{prevObjects}) — 이번 회차는 견주지 않음");
            return w;
        }
        void Case0(string c, string why, bool again) { if (!w.Cases.Contains(c)) w.Cases.Add(c); w.Why.Add(why); w.Rejudge |= again; }
        // map version 3: l · the code's core room (no trace when it was decided) and a linked strong trace now — the judge looks once;
        // t · the linked traces outside the inside grew, the enclosure grew by Margin a side, or a linked trace is near the watch window's
        // edge (the judgement reads wider) — a base built further out is followed
        if (rec.MapVer >= 3 && m.Encl != null)
        {
            if (rec.Local && m.Encl.LinkedStrong.Count > 0) Case0("l", $"코드가 정한 코어 방에 사람 흔적이 생김(강한 흔적 {m.Encl.LinkedStrong.Count})", true);
            else if (rec.EnclSet && !rec.IsEmpty)
            {
                var lo = AIBaseAreaRules.LinkedOut(m, rec.InsideTiles());
                if (lo.strong - rec.OutStrong > StrongMin || lo.floor - rec.OutFloor > FloorMin)
                    Case0("t", $"범위 밖 이은 사람 흔적이 늘어남(강한 흔적 {rec.OutStrong} → {lo.strong}, 깐 바닥 {rec.OutFloor} → {lo.floor})", true);
                else if (rec.EnclX0 - m.Encl.X0 >= AIBaseAreaEnclose.Margin || m.Encl.X1 - rec.EnclX1 >= AIBaseAreaEnclose.Margin || rec.EnclY0 - m.Encl.Y0 >= AIBaseAreaEnclose.Margin || m.Encl.Y1 - rec.EnclY1 >= AIBaseAreaEnclose.Margin)
                    Case0("t", $"가둔 영역이 넓어짐(x{rec.EnclX0}..{rec.EnclX1} y{rec.EnclY0}..{rec.EnclY1} → x{m.Encl.X0}..{m.Encl.X1} y{m.Encl.Y0}..{m.Encl.Y1})", true);
                else if (m.Encl.Wider && a.Radius < AIBaseAreaMap.AreaMaxR && !rec.Warnings.Exists(s => s.StartsWith(AIBaseAreaRules.EndlessWarn, StringComparison.Ordinal)))
                    Case0("t", "이은 사람 흔적이 감시 창 끝 가까이 있음: " + m.Encl.WiderWhy, true);
            }
        }
        // 기지범위 v2 (9장 p · B2): a partial record — the tiles it had not seen (unseen) seen now (not '?' in this map)
        if (rec.Partial && rec.Unseen.Count > 0)
        {
            int all = 0, seen = 0;
            foreach (var t in AreaTileRuns.Tiles(rec.Unseen)) { if (!a.In(t.x, t.y)) continue; all++; if (a.At(t.x, t.y) != '?') seen++; }
            // bu02 곁 결함 (2026-11-27): the share's base is at least UnseenMin — '1/1칸을 이제 봄' set p off on a single tile (8 at least now)
            if (seen > 0 && (seen >= UnseenMin || seen >= UnseenShare * Math.Max(all, UnseenMin))) Case0("p", $"못 봤던 칸 {seen}/{all}칸을 이제 봄", true);
        }
        // 기지범위 v2 (9장 q · B3): an empty record (the disk) — the strong things or the laid floor in the disk grown past b's measure
        if (rec.IsEmpty)
        {
            var ds = AIBaseAreaRules.DiskSeen(a, rec.X, rec.Y);
            int s0 = rec.DiskSeenSet ? rec.DiskStrong : 0, f0 = rec.DiskSeenSet ? rec.DiskFloor : 0;
            if (ds.strong - s0 > StrongMin || ds.floor - f0 > FloorMin) Case0("q", $"기준점 둘레 20칸에 사람 흔적이 늘어남(강한 흔적 {s0} → {ds.strong}, 깐 바닥 {f0} → {ds.floor})", true);
            return w;   // a · b · c · d · e look at a chosen range — an empty record has none
        }
        var inside = rec.InsideTiles();
        var dug = rec.Pins != null ? rec.Pins.DugTiles() : new HashSet<(int x, int y)>();
        var exempt = Exempt(rec, openDigRuns);
        var doors = new HashSet<(int x, int y)>(rec.Doors);
        void Case(string c, string why, bool again) { if (!w.Cases.Contains(c)) w.Cases.Add(c); w.Why.Add(why); w.Rejudge |= again; }

        // a · the edge's walls open now (doors left out: a door's kind or an open door is no hole)
        var openedTiles = new List<(int X, int Y)>();
        foreach (var t in rec.Edge)
        {
            if (doors.Contains(t) || exempt.Contains(t) || !a.In(t.x, t.y)) continue;
            char c = a.At(t.x, t.y);
            if (AIBaseAreaMap.IsOpen(c)) { w.Opened++; openedTiles.Add((t.x, t.y)); }
        }
        if (w.Opened >= OpenedMin)
        {
            var sample = AIReportWorld.SampleBoundaryTiles(openedTiles);
            var coords = new string[sample.Count];
            for (int i = 0; i < sample.Count; i++) coords[i] = $"({sample[i].X},{sample[i].Y})";
            w.OpenedWallNote = $"기지 벽 {w.Opened}칸 열려 있음 (예: {string.Join(", ", coords)}{(openedTiles.Count > 4 ? " …" : "")})";
            Case("a", w.OpenedWallNote, false);
        }

        // the zones the old inside touches (by its tiles)
        var inZones = new HashSet<int>();
        foreach (var t in inside) { var z = m.ZoneAt(t.x, t.y); if (z != null) inZones.Add(z.index); }

        // b · a new zone of a person's trace next to the inside (by a door or one wall), not overlapping it
        foreach (var z in m.Zones)
        {
            if (inZones.Contains(z.index) || z.Wide) continue;
            int strong = 0; foreach (var kv in z.placed) if (AIBaseAreaMap.StrongKinds.Contains(kv.Key)) strong += kv.Value;
            if (!(strong > StrongMin || z.FloorNoRail > FloorMin)) continue;
            // C3 검수 H1: a zone already judged is no new room — the record's zones (base · unsure · out, the same place: box ±2, size
            // ±20 %) unless its trace grew a lot since; a zone the host dropped (more than half its tiles); a place whose question was
            // settled (resolved · answered)
            if (Decided(rec, z)) continue;
            bool next = false;
            foreach (int o in z.byDoor) if (inZones.Contains(o)) { next = true; break; }
            if (!next) foreach (int o in z.byWall) if (inZones.Contains(o)) { next = true; break; }
            if (next) Case("b", $"새 사람 흔적 구역 {z.id}({z.Area}칸, 강한 흔적 {strong}, 깐 바닥 {z.FloorNoRail})", true);
        }

        // c · the old inside walled up
        int walled = 0, seenIn = 0;
        foreach (var t in inside) { if (!a.In(t.x, t.y)) continue; seenIn++; if (AIBaseAreaMap.IsWall(a.At(t.x, t.y)) && !dug.Contains(t)) walled++; }
        if (seenIn > 0 && walled > WalledShare * seenIn) Case("c", $"앞 범위의 {walled}/{seenIn}칸이 벽이 됨", true);

        // d · d′ · the range's zones (기지범위 v2: not the base point's zone — the zones the old inside lies in now)
        {
            var wide = new List<string>(); int old = 0, now = 0;
            foreach (int zi in inZones)
            {
                var z = m.Zones[zi];
                if (z.Wide) { wide.Add($"{z.id} {z.Area}칸"); continue; }
                foreach (var t in z.tiles) { if (dug.Contains(t)) continue; now++; if (inside.Contains(t)) old++; }
            }
            if (wide.Count > 0) Case("d'", $"범위 구역이 넓음({string.Join(", ", wide)}) — 벽 구멍으로 바깥과 붙었을 수 있음", false);
            else if (old > 0 && now > GrowTimes * old) Case("d", $"범위 구역이 커짐({old} → {now}칸, 캔 칸 뺌)", true);
        }

        // e · the unloaded round the old range (its warning) loaded now
        bool hadHoles = rec.Warnings.Exists(s => s.Contains(AIBaseAreaRules.UnloadedWarn));
        if (hadHoles)
        {
            var edge = new HashSet<(int x, int y)>(rec.Edge); var seen = new HashSet<(int, int)>(); int loaded = 0;
            foreach (var t in inside)
                for (int k = 0; k < 4; k++)
                {
                    var n = (t.x + Dx[k], t.y + Dy[k]);
                    if (inside.Contains(n) || edge.Contains(n) || !a.In(n.Item1, n.Item2) || !seen.Add(n)) continue;
                    char c = a.At(n.Item1, n.Item2);
                    if (AIBaseAreaMap.IsWall(c) || c == 'D') loaded++;   // C3 검수 L1: loaded as a wall or a door (an open tile next to a dug one is no old hole)
                }
            if (loaded > 0) Case("e", $"앞 범위 둘레의 로드 안 된 칸 {loaded}개가 이제 로드됨", true);
        }
        return w;
    }

    // ------------------------------------------------------------------ 6.9 the wider window

    /// <summary>
    /// C3 검수 H1: the zone was judged already (the record's zones by place, its trace not grown by more than StrongMin things or
    /// FloorMin tiles of floor since), the host dropped it, or its question was settled.
    /// </summary>
    public static bool Decided(AreaRecord rec, AreaZone z)
    {
        bool Same(int x0, int y0, int x1, int y1, int n) => Math.Abs(x0 - z.x0) <= 2 && Math.Abs(y0 - z.y0) <= 2 && Math.Abs(x1 - z.x1) <= 2 && Math.Abs(y1 - z.y1) <= 2 && Math.Abs(n - z.Area) <= 0.2 * Math.Max(n, z.Area);
        foreach (var s in rec.Zones)
            if (Same(s.X0, s.Y0, s.X1, s.Y1, s.N)) return !(z.Placed - s.Placed > StrongMin || z.FloorNoRail - s.Floor > FloorMin);
        if (rec.Pins != null && !rec.Pins.Empty) { var d = AreaTileRuns.Tiles(rec.Pins.Drop); int c = 0; foreach (var t in z.tiles) if (d.Contains(t)) c++; if (2 * c > z.OwnArea) return true; }
        foreach (var a in rec.Asks) if ((a.State == AIBaseAreaAsk.StResolved || a.State == AIBaseAreaAsk.StAnswered) && a.Why != "changed" && Same(a.X0, a.Y0, a.X1, a.Y1, a.N)) return true;
        return false;
    }

    /// <summary>C3 검수 M1 (HEAD 결정): the wider step r was taken (the trigger queued, joined or restarted) — Wider does not give it again.</summary>
    public static void Done(WiderState st, int r) { if (st != null && r > 0) st.StepsDone.Add(r); }

    /// <summary>6.9: every judgement of this base reads at max(64, the record's r) — never narrower than the window it once needed.</summary>
    /// 기지범위 v2: the watch compares at the record's window (its first step at least); a judgement starts from 20 (the triggers pass 0)
    public static int ReadR(AreaRecord rec) => Math.Max(Radii[0], rec?.R ?? 0);

    /// <summary>
    /// The watch's window: ReadR, and for a record with the enclosure's box (map version 3) at least the box's farthest side from the
    /// base point + WiderMargin + 1 — the step that holds it (a trace linked to the old enclosure is in view).
    /// </summary>
    public static int WatchR(AreaRecord rec)
    {
        int r = ReadR(rec);
        if (rec == null || !rec.EnclSet) return r;
        int reach = Math.Max(Math.Max(rec.X - rec.EnclX0, rec.EnclX1 - rec.X), Math.Max(rec.Y - rec.EnclY0, rec.EnclY1 - rec.Y));
        int need = reach + AIBaseAreaEnclose.WiderMargin + 1;
        foreach (int x in Radii) if (x >= need) return Math.Max(r, x);
        return Math.Max(r, Radii[Radii.Length - 1]);
    }

    /// <summary>The next window r after r (20 → 40 → 64 → 96 → 128); 0 past 128.</summary>
    public static int NextR(int r) { foreach (int x in Radii) if (x > r) return x; return 0; }

    /// <summary>
    /// 6.9: the range reaches the judged window's edge — an inside tile (dug ones in) on its edge rows / columns, or a dug tile
    /// outside it. The window is the record's (lo x · y, n).
    /// </summary>
    public static bool ReachEdge(AreaRecord rec)
    {
        if (rec == null || rec.N <= 0) return false;
        int x0 = rec.LoX, y0 = rec.LoY, x1 = rec.LoX + rec.N - 1, y1 = rec.LoY + rec.N - 1;
        bool Edge(int x, int y) => x <= x0 || y <= y0 || x >= x1 || y >= y1;   // on the edge, or past it
        foreach (var r in rec.Inside) if (r.y <= y0 || r.y >= y1 || r.x0 <= x0 || r.x1 >= x1) return true;
        if (rec.Pins != null) foreach (var t in rec.Pins.DugTiles()) if (Edge(t.x, t.y)) return true;
        return false;
    }

    /// <summary>
    /// 6.9: whether to judge again with a wider window now, and at which r (0: not now). Asked once a dig job ends (digEnded), or once
    /// the range has reached the edge for 30 minutes; once a step (64→96, 96→128); at 128 a warning (why) and nothing more. The
    /// 30-minute gap a base is JudgeFlow's (an auto trigger, T3). nowSec: unix seconds.
    /// </summary>
    public static int Wider(AreaRecord rec, WiderState st, bool digEnded, long nowSec, out string why)
    {
        why = "";
        if (rec == null || st == null) return 0;
        if (!ReachEdge(rec)) { st.ReachSince = -1; return 0; }
        if (st.ReachSince < 0) st.ReachSince = nowSec;
        int r = ReadR(rec), next = NextR(r);
        if (next == 0)
        {
            if (!st.Warned128) { st.Warned128 = true; why = $"범위가 r={r.ToString(CultureInfo.InvariantCulture)} 창 끝에 닿음"; }
            return 0;
        }
        if (st.StepsDone.Contains(next)) return 0;
        bool due = digEnded || nowSec - st.ReachSince >= ReachWaitSec;
        if (!due) return 0;   // C3 검수 M1: the step is not marked here — Done(st, r) once the trigger was taken
        why = digEnded ? $"캐기 일감이 끝남 — 범위가 창 끝에 닿아 r={next.ToString(CultureInfo.InvariantCulture)}로 다시 판단"
                       : $"범위가 창 끝에 닿은 채 {((nowSec - st.ReachSince) / 60).ToString(CultureInfo.InvariantCulture)}분 — r={next.ToString(CultureInfo.InvariantCulture)}로 다시 판단";
        return next;
    }
}
