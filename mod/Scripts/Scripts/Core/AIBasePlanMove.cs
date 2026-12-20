// AIBasePlanMove — 기지 설계 ②단계 N3 (설계 2026-11-16-기지설계-2단계 design.md 2.4 사실 줄 · 3.1 · 3.2 주인 차례, 2.8 N3 · N6 · N7):
// the objects of a base the base_plan judge may move, numbered for the facts (Objects), and who they belong to (Owner). Unity-free:
// core-tests BASEPLANMOVE. N6 adds the move flow (the state machine, the recheck, the search) to this file.
//   Owner    3.2 (꼭1 · 고침 2 확인1): origin first — the ledger's row or the design slot there says 'unknown' (a person's, moved with a yes)
//            → a person's, whatever else says; then the ledger's member (origin ai) → AI; then the slot's placed_by → AI; else unknown.
//            Evidence naming another item than the one standing there now is not used. The shared board's PlacedBy alone is no AI
//            evidence (it only goes into the facts' words). Other members' memories are not read (확인7).
//   Objects  the stations, chests and pots inside the window and the range, each with its owner, what does not fit the design (the
//            design before: path / farm zone, its zone missing, the base point's four, a door's ring, its chest far) and what keeps it
//            from moving (items inside or not known for a chest, moved within 24 h, a host's object asked once, no stand) — those not
//            fitting first, ten at most, numbered 1… (the answer's moves[].n)
using System;
using System.Collections.Generic;
using System.Text;

// what the game read of an object (N5 fills it; core-tests make it): a chest's items, the time it was moved
public sealed class PlanObjectFact
{
    public bool InnerKnown;   // the inside was read (a chest: the board within 60 s, N6 · 3.4)
    public int Inner;         // the items inside (InnerKnown)
}

public sealed class PlanMoveObject
{
    public int N;                     // 1… (the facts' number; 0: past the ten)
    public AreaObject Obj;
    public int X, Y, W, H;            // the box (X, Y = the anchor and the entity's tile, 1×1 all measured)
    public string Owner = BasePlanMove.OwnerUnknown, Origin = BasePlanMove.OwnerUnknown, By = "", OwnerText = "";
    public readonly List<string> Misfit = new List<string>();   // what does not fit the design (the reasons to move it)
    public string Blocked = "";       // why it may not be moved ("" movable)
    public bool Recent;               // 3판 4.5 V3 (B): moved within 24 h — still movable, the move warned
    public bool Outside;              // an AI member's station outside the base range (the range shrank under it) — to move inside
    public bool Movable => Blocked == "";
    // an AI member's station outside the range: not counted in the answer's move cap (no member may use it where it stands)
    public bool Uncapped => Outside && Owner == BasePlanMove.OwnerAi;
}

public static partial class AIBasePlanMove
{
    public const long RecentSeconds = 24 * 3600;   // 확인1: one move an object a day
    public const int MaxObjects = 10;              // 2.4: the facts' object lines (as ①)
    public const int MaxMoves = 3;                 // 2.4: moves per answer

    /// <summary>3.2: the owner of item at (x, y) — (owner, origin, by, words). Evidence of another item than item is not used.</summary>
    public static (string owner, string origin, string by, string text) Owner(string item, int x, int y, AIPlacedObjects ledger, IList<BasePlanSlot> slots, string boardBy)
    {
        var row = ledger?.At(x, y);
        if (row != null && row.Item != item) row = null;
        BasePlanSlot slot = null;
        if (slots != null) foreach (var s in slots) if (s.X == x && s.Y == y && (s.Item == item || s.Seen == item) && s.State == BasePlanSlot.Placed) { slot = s; break; }
        // 1. origin first
        if (row != null && row.Origin == AIPlacedObjects.Unknown || slot != null && slot.Origin == "user")
            return (BasePlanMove.OwnerUnknown, BasePlanMove.OwnerUnknown, row?.By ?? "", "사람(승낙 옮김)");
        // 2. the ledger's member
        if (row != null && row.By != "") return (BasePlanMove.OwnerAi, BasePlanMove.OwnerAi, row.By, $"AI({row.By})");
        // 3. the design slot's placed_by
        if (slot != null && slot.PlacedBy != "") return (BasePlanMove.OwnerAi, BasePlanMove.OwnerAi, slot.PlacedBy, $"AI({slot.PlacedBy})");
        // 4. not known (a person's, there before, or an AI's forgotten): asked as a person's
        return (BasePlanMove.OwnerUnknown, BasePlanMove.OwnerUnknown, "", string.IsNullOrEmpty(boardBy) ? "사람 또는 모름(묻고 옮길 수 있음)" : $"사람 또는 모름(묻고 옮길 수 있음) — 게시판엔 {boardBy}가 놓음, 장부 없음");
    }

    /// <summary>The numbered objects of the facts (the move switch on): the ones not fitting the design first (an AI's outside the range
    /// first among them), then the rest, ten at most.</summary>
    public static List<PlanMoveObject> Objects(BasePlanGrid g)
    {
        int cap = g != null && g.In != null && g.In.MaxMoveObjects > 0 ? g.In.MaxMoveObjects : MaxObjects;
        var l = AllObjects(g);
        if (l.Count > cap) l.RemoveRange(cap, l.Count - cap);
        for (int i = 0; i < l.Count; i++) l[i].N = i + 1;
        return l;
    }

    /// <summary>The objects of the facts in their order before the cut of ten, unnumbered (N 0).</summary>
    public static List<PlanMoveObject> AllObjects(BasePlanGrid g)
    {
        var a = g.A; var input = g.In; var prev = input.Previous;
        var all = new List<PlanMoveObject>();
        foreach (var o in a.objects)
        {
            if (o.kind != "station" && o.kind != "chest" && o.kind != "pot" || o.tiles.Count == 0) continue;
            var b = AIBasePlanMap.Box(o.tiles);
            if (!g.InPlan(b.x0, b.y0)) continue;
            bool outside = !g.InRange(b.x0, b.y0);
            string board = null;
            foreach (var t in o.tiles) if (input.PlacedBy.TryGetValue(t, out var p)) { board = p; break; }
            var m = new PlanMoveObject { Obj = o, X = b.x0, Y = b.y0, W = b.x1 - b.x0 + 1, H = b.y1 - b.y0 + 1, Outside = outside };
            var own = Owner(o.id, b.x0, b.y0, input.Ledger, prev?.Slots, board);
            // outside the range only an AI member's station is told (its owner the ledger's) — the redesign may move it in
            if (outside && own.owner != BasePlanMove.OwnerAi) continue;
            m.Owner = own.owner; m.Origin = own.origin; m.By = own.by; m.OwnerText = own.text;
            if (outside) m.Misfit.Add("기지 범위 밖");
            Misfits(g, m);
            m.Blocked = BlockedWhy(g, m);
            all.Add(m);
        }
        var l = all.FindAll(m => m.Misfit.Count > 0 && m.Uncapped);
        l.AddRange(all.FindAll(m => m.Misfit.Count > 0 && !m.Uncapped && m.Movable));
        l.AddRange(all.FindAll(m => m.Misfit.Count > 0 && !m.Uncapped && !m.Movable));
        l.AddRange(all.FindAll(m => m.Misfit.Count == 0 && m.Movable));
        l.AddRange(all.FindAll(m => m.Misfit.Count == 0 && !m.Movable));
        return l;
    }

    // what does not fit: on a path / farm zone of the design before, outside every zone of its kind, the base point's four, a door's ring,
    // and (when rich facts are present) non-generator station > 10 tiles from real chests or non-electric station adjacent to a generator
    static void Misfits(BasePlanGrid g, PlanMoveObject m)
    {
        var a = g.A; var prev = g.In.Previous;
        bool chest = m.Obj.kind == "chest";
        if (prev != null && prev.Zones.Count > 0)
        {
            var on = prev.Zones.Find(z => (z.Kind == "path" || z.Kind == "farm") && Covers(z, m));
            if (on != null) m.Misfit.Add($"{on.Kind} 구역 위");
            else if (!prev.Zones.Exists(z => (chest ? z.Kind == "store" || z.Kind == "craft" : z.Kind == "craft") && Covers(z, m))) m.Misfit.Add("제 구역 밖");
        }
        bool baseFour = false, door = false;
        for (int x = m.X; x < m.X + m.W; x++)
            for (int y = m.Y; y < m.Y + m.H; y++)
            {
                if (Math.Abs(x - a.baseX) + Math.Abs(y - a.baseY) <= 1) baseFour = true;
                for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) if (g.Doors.Contains((x + dx, y + dy))) door = true;
            }
        if (baseFour) m.Misfit.Add("기지 지점 4방");
        if (door) m.Misfit.Add("문 둘레");

        // Rich-fact misfits (active only when ChestStocks or PowerRoles are supplied so legacy synthetic tests remain untouched)
        if (!chest && (g.In.ChestStocks.Count > 0 || g.In.PowerRoles.Count > 0))
        {
            var realChests = AIBasePlanSpace.RealChests(g);
            double bestRealDist = double.MaxValue;
            foreach (var rc in realChests)
            {
                double d = Math.Sqrt((rc.x - m.X) * (rc.x - m.X) + (rc.y - m.Y) * (rc.y - m.Y));
                if (d < bestRealDist) bestRealDist = d;
            }
            var role = g.In.PowerRoleOf(m.Obj.id);
            // 1. Real chest > 10 tiles (generators do not craft from chests)
            if (role != PowerRole.Source && realChests.Count > 0 && bestRealDist > AIBasePlanNear.CraftRange)
                m.Misfit.Add("실제 상자 10칸 밖");
            // 2. Non-electric station adjacent to a generator (wasting a powered neighbor slot)
            if (role == PowerRole.None)
            {
                int[] dxs = { 1, -1, 0, 0 }, dys = { 0, 0, 1, -1 };
                bool nextToGen = false;
                for (int k = 0; k < 4 && !nextToGen; k++)
                {
                    int nx = m.X + dxs[k], ny = m.Y + dys[k];
                    if (g.ObjAt.TryGetValue((nx, ny), out var nbr) && g.In.PowerRoleOf(nbr.id) == PowerRole.Source) nextToGen = true;
                    else if (g.In.Devices.Exists(dev => dev.X == nx && dev.Y == ny && dev.PowerRole == PowerRole.Source)) nextToGen = true;
                }
                if (nextToGen) m.Misfit.Add("발전기 옆 비전기 시설(전기 자리 낭비)");
            }
        }
    }
    static bool Covers(BasePlanZone z, PlanMoveObject m)
    {
        for (int x = m.X; x < m.X + m.W; x++) for (int y = m.Y; y < m.Y + m.H; y++) if (z.Contains(x, y)) return true;
        return false;
    }

    // why it may not be moved: a chest with items or not read (Q2: only empty chests), moved within 24 h, a host's object asked once
    // (고침 4), no stand tile beside it on the map (N7: a swing needs one)
    static string BlockedWhy(BasePlanGrid g, PlanMoveObject m)
    {
        var input = g.In; var prev = input.Previous;
        if (m.Obj.kind == "chest")
        {
            if (!input.ObjFacts.TryGetValue((m.X, m.Y), out var f) || !f.InnerKnown) return "안을 모름(옮길 수 없음)";
            if (f.Inner > 0) return "물건 있음(옮길 수 없음)";
        }
        long moved = 0;
        var row = input.Ledger?.At(m.X, m.Y);
        if (row != null && row.Item == m.Obj.id) moved = row.Moved;
        if (prev != null) foreach (var s in prev.Slots) if (s.X == m.X && s.Y == m.Y && (s.Item == m.Obj.id || s.Seen == m.Obj.id) && s.Moved > moved) moved = s.Moved;
        m.Recent = moved > 0 && input.Now - moved < RecentSeconds;   // 3판 V3 (B): no longer a block
        // review-C 꼭1 (HEAD): blocked only when asked and neither a yes (ok: that target asked again if another) nor released (free)
        if (m.Owner == BasePlanMove.OwnerUnknown && prev != null && prev.AskedObjects.Exists(o => o.X == m.X && o.Y == m.Y && o.Item == m.Obj.id && (o.Answer == AskedObject.No || o.Answer == AskedObject.None)))
            return "한 번 물었음(호스트) — 옮길 수 없음";
        bool stand = false;
        Func<int, int, bool> W = m.Outside ? (Func<int, int, bool>)((x, y) => WalkOut(g, x, y)) : (x, y) => Walk(g, x, y);
        for (int x = m.X; x < m.X + m.W && !stand; x++) { stand |= W(x, m.Y - 1) || W(x, m.Y + m.H); }
        for (int y = m.Y; y < m.Y + m.H && !stand; y++) { stand |= W(m.X - 1, y) || W(m.X + m.W, y); }
        return stand ? "" : "칠 자리 없음(옮길 수 없음)";
    }
    static bool Walk(BasePlanGrid g, int x, int y) => g.InPlan(x, y) && g.Walkable(x, y, allowOutsideOpen: false);
    // an object outside the range is struck from the open land round it too ('x' on an open tile — not an object's — outside the range)
    static bool WalkOut(BasePlanGrid g, int x, int y) => g.InPlan(x, y) && g.Walkable(x, y, allowOutsideOpen: true);

    static readonly string[] Circled = { "①", "②", "③", "④", "⑤", "⑥", "⑦", "⑧", "⑨", "⑩" };
    /// <summary>2.4: one object's fact line — number, item, tile, size, owner, what does not fit, what keeps it.</summary>
    public static string Line(PlanMoveObject m)
    {
        var parts = new List<string> { m.OwnerText };
        parts.AddRange(m.Misfit);
        if (m.Recent) parts.Add("최근 옮김(24시간 안)");
        if (!m.Movable) parts.Add(m.Blocked);
        return $"{(m.N >= 1 && m.N <= Circled.Length ? Circled[m.N - 1] : m.N + ".")}{m.Obj.id} ({m.X},{m.Y}) {m.W}×{m.H} — {string.Join(" · ", parts)}";
    }

    // ------------------------------------------------------------------ N7: the warnings of moves dropped with no way to the object

    /// <summary>Why a move needs a way to its object: the words every N7 drop warning gives first (BasePlanTool counts them by it).</summary>
    public const string StandWhy = "옮기려면 멤버가 물건 바로 곁(4방 한 칸)에 서야 하는데";

    /// <summary>
    /// N7 (a): the slots and rows of this answer cut the way to these moves' objects (reached before them). What was dropped, why
    /// (the rows or slots by name, the tiles the way went through, the open land outside the range walkable), and how to fix it.
    /// </summary>
    public static string WayCutText(AIBasePlanRules.WayCut w, List<(int n, string item, int x, int y, bool outside)> ms)
    {
        var us = w.Units;
        bool rows = us.TrueForAll(u => u.Row), slots = us.TrueForAll(u => !u.Row);
        string word = us.Count == 1 ? (us[0].Row ? "줄" : "자리") : rows ? "줄들" : slots ? "자리들" : "줄·자리들";
        string noun = "이 " + word, eul = word == "자리" ? "를" : "을", things = Things(ms);
        // the last sentence: the rows or slots moved off the way and the moves given again (one: '이 줄을', more: '줄들을')
        string again = $"{(us.Count == 1 ? noun : word)}{eul} 길에서 비킨 답에 moves {Ns(ms)}{Eul(ms[ms.Count - 1].n)} 다시 넣으면 다시 검사함.";
        var sb = new StringBuilder(Head(ms)).Append(" 까닭: ").Append(StandWhy).Append(", 이 답의 ");
        if (us.Count == 1) sb.Append(UnitName(us[0])).Append(us[0].Row ? "이" : "가");
        else
        {
            for (int i = 0; i < us.Count - 2; i++) sb.Append(UnitName(us[i])).Append(", ");
            sb.Append(UnitName(us[us.Count - 2])).Append(us[us.Count - 2].Row ? "과 " : "와 ").Append(UnitName(us[us.Count - 1])).Append(us[us.Count - 1].Row ? "이" : "가").Append(" 함께");
        }
        sb.Append($" 기지 지점에서 {things} 곁으로 걸어가는 길을 막음.");
        if (us.Count == 1 && us[0].Necks.Count > 0)
            sb.Append($" {noun}{eul} 놓기 전에는 기지 지점에서 {Cells(us[0].Necks)}{CellsEul(us[0].Necks)} 지나 걸어서 닿았음.").Append(OutsideWords(ms, true, noun))
              .Append(us[0].Necks.Count == 1 ? $" 고치려면: {Cells(us[0].Necks)} 칸만 비어도 길이 열림. " : $" 고치려면: {Cells(us[0].Necks)} 가운데 한 칸만 비어도 길이 열림. ").Append(again);
        else if (us.Count == 1)
            sb.Append($" {noun}{eul} 놓기 전에는 걸어서 닿았음.").Append(OutsideWords(ms, true, noun))
              .Append($" 고치려면: {noun} 칸 하나만 비워서는 길이 열리지 않음 — {noun}{eul} 길에서 통째로 비키면 길이 열림. ").Append(again);
        else
        {
            var through = us.ConvertAll(u => u.Necks.Count > 0 ? $"{UnitShort(u)} {Cells(u.Necks)}" : $"{UnitShort(u)}{(u.Row ? "은" : "는")} 칸 하나로 열리지 않음");
            string part = us.Count > 2 ? "일부만" : rows ? "한 줄만" : slots ? "한 자리만" : "하나만";
            sb.Append($" {noun}{eul} 놓기 전에는 걸어서 닿았음(길이 지나던 칸: {string.Join(", ", through)}).").Append(OutsideWords(ms, true, noun))
              .Append($" 고치려면: {noun}이 모두 길에서 비켜야 길이 열림 — {part} 비키면 여전히 막힘. ").Append(again);
        }
        return sb.ToString();
    }

    /// <summary>N7 (b): no way to these moves' objects even before this answer's slots and rows — moving them opens nothing.</summary>
    public static string NoWayText(List<(int n, string item, int x, int y, bool outside)> ms) =>
        $"{Head(ms)} 까닭: {StandWhy}, 이 답의 줄·자리를 놓기 전부터 기지 지점에서 그 곁까지 지도 안으로 걸어갈 길이 없음(벽·물·이미 놓인 물체 같은 것에 막힘)."
        + OutsideWords(ms, false, "") + " 고치려면: 이 답의 줄·자리를 옮겨도 이 길은 열리지 않음 — 이번 답에서 이 moves를 다시 넣어도 다시 버려짐.";

    /// <summary>N7 (a) when the rows and slots that cut the way could not be named (an error while looking): said so.</summary>
    public static string CutUnknownText(List<(int n, string item, int x, int y, bool outside)> ms) =>
        $"{Head(ms)} 까닭: {StandWhy}, 이 답의 줄·자리를 놓기 전에는 기지 지점에서 {Things(ms)} 곁으로 걸어서 닿았고 놓은 뒤에는 닿지 않음. 어느 줄·자리가 막는지는 찾지 못함."
        + OutsideWords(ms, true, "이 답의 줄·자리") + $" 고치려면: {(ms.Count == 1 ? "이 물건으로" : "이 물건들로")} 가는 길 위의 줄·자리를 비킨 답에 moves {Ns(ms)}{Eul(ms[ms.Count - 1].n)} 다시 넣으면 다시 검사함.";

    // "moves 1·2 버림(2개: 1 Furnace (6,-7), 2 CookingPot (7,-7))."
    static string Head(List<(int n, string item, int x, int y, bool outside)> ms) =>
        $"moves {Ns(ms)} 버림({ms.Count}개: {string.Join(", ", ms.ConvertAll(m => $"{m.n} {m.item} ({m.x},{m.y})"))}).";
    static string Ns(List<(int n, string item, int x, int y, bool outside)> ms) => string.Join("·", ms.ConvertAll(m => m.n.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    static string Things(List<(int n, string item, int x, int y, bool outside)> ms) => ms.Count == 1 ? "이 물건" : "이 물건들";
    // the particle after a number read in Korean (일 이 삼 사 오 육 칠 팔 구, 0 영 · 십): 을/를, 은/는
    static bool NoFinal(int n) { int d = Math.Abs(n) % 10; return d == 2 || d == 4 || d == 5 || d == 9; }
    static string Eul(int n) => NoFinal(n) ? "를" : "을";
    static string Eun(int n) => NoFinal(n) ? "는" : "은";
    static string Cells(List<(int x, int y)> l) => string.Join("·", l.ConvertAll(c => $"({c.x},{c.y})"));
    // the particle after a list of tiles: read by the last tile's y ("(0,-9)를")
    static string CellsEul(List<(int x, int y)> l) => l.Count == 0 ? "을" : Eul(l[l.Count - 1].y);
    static string UnitName(AIBasePlanRules.WayUnit u) => u.Row ? $"rows {u.N}번째 줄({u.Zone} {u.Kind} [{u.X0},{u.Y0}]→[{u.X1},{u.Y1}])" : $"slots의 {u.Item} ({u.X0},{u.Y0}) 자리";
    static string UnitShort(AIBasePlanRules.WayUnit u) => u.Row ? $"{u.N}번째 줄" : $"{u.Item} ({u.X0},{u.Y0}) 자리";
    // the objects outside the base range (shown x on the map): the open land there is walkable — reached: the way was there, cut by
    // noun; not reached: it leads nowhere either
    static string OutsideWords(List<(int n, string item, int x, int y, bool outside)> ms, bool reached, string noun)
    {
        var outs = ms.FindAll(m => m.outside);
        if (outs.Count == 0) return "";
        string who = outs.Count < ms.Count ? $"이 가운데 {Ns(outs)}{Eun(outs[outs.Count - 1].n)}" : ms.Count == 1 ? "이 물건은" : "이 물건들은";
        return reached
            ? $" {who} 기지 범위 밖이라 지도에 x로 보이지만, 범위 밖 열린 땅도 걸어 지날 수 있음 — 막힌 까닭은 범위가 아니라 {noun}임."
            : $" {who} 기지 범위 밖이라 지도에 x로 보이며, 범위 밖 열린 땅은 걸어 지날 수 있지만 그 땅으로도 이어지지 않음.";
    }
}

public static partial class AIBasePlanRules
{
    // ②단계 N3 (2.5 · 2.8 N3~N7): the answer's moves read before the fill — each item {n, to, why}; kept: a number of the facts' objects
    // (N3: three at most, no number twice, movable — not a chest with items or not read (N6), not moved within 24 h, not a host's object
    // asked once, a stand beside it), its target zone (to: a zone of its kind, else the first of that kind). Each dropped alone with a
    // warning; the design is taken whatever is dropped. The kept ones go to the fill (its target slot) and are finished by MovesAfter.
    static void MovesBefore(BasePlanGrid g, Dictionary<string, object> d, BasePlanVerdict v, Filler fill)
    {
        if (!g.In.Move || !d.TryGetValue("moves", out var mv) || mv == null) return;
        if (!(mv is List<object> ml)) { v.Warnings.Add("moves 버림: 목록이 아님"); return; }
        var objs = AIBasePlanMove.Objects(g);
        var seen = new HashSet<int>();
        int k = 0, capped = 0;
        foreach (var o in ml)
        {
            if (!(o is Dictionary<string, object> md) || !md.TryGetValue("n", out var nv) || !AIBasePlanSet.Num(nv, out int n)) { v.Warnings.Add("moves 한 칸 버림: {n, to, why} 꼴이 아님"); continue; }
            var obj = objs.Find(x => x.N == n);
            if (obj == null) { v.Warnings.Add($"moves {n} 버림: 사실 줄 물건 번호가 아님"); continue; }
            if (!seen.Add(n)) { v.Warnings.Add($"moves {n} 버림: 같은 번호가 둘"); continue; }
            if (!obj.Movable) { v.Warnings.Add($"moves {n} 버림: {obj.Blocked}"); continue; }
            string kind = KindOf(obj.Obj.id), to = ExpJson.GetS(md, "to");
            var zone = v.Zones.Find(z => z.Id == to && z.Kind == kind) ?? v.Zones.Find(z => z.Kind == kind);
            if (zone == null) { v.Warnings.Add($"moves {n} 버림: {kind} 구역이 없음"); continue; }
            // kept past the cap, warned once; an AI's station outside the range is not counted
            int moveCap = g.In.OfflineAllMoves ? 6 : AIBasePlanMove.MaxMoves;
            if (!obj.Uncapped && capped++ == moveCap) v.Warnings.Add($"moves: 한 답에 {moveCap}개 넘게 옮김(범위 밖 AI 시설은 세지 않음)");
            if (obj.Recent) v.Warnings.Add($"moves {n}: {obj.Obj.id}는 24시간 안에 옮긴 물건");                             // 3판 V3 (B): kept, warned
            var m = new BasePlanMove
            {
                Id = "m" + (++k).ToString(System.Globalization.CultureInfo.InvariantCulture), N = n, Item = obj.Obj.id, FromX = obj.X, FromY = obj.Y, EntX = obj.X, EntY = obj.Y, W = obj.W, H = obj.H,
                ToZone = zone.Id, Owner = obj.Owner, Origin = obj.Origin, State = BasePlanMove.Planned, Why = ExpJson.GetS(md, "why"), By = "llm",
            };
            fill.MoveWants.Add((m, zone.Id));
        }
    }

    // after the fill: N4 a target slot made (else dropped), N7 a stand beside the object reached on the filled map (else dropped, its target
    // slot taken out), N5 holds by the fill (the target placed only where 7 holds; the object's tile only frees once moved). A person's
    // (or unknown) object's target is kept for its move while it is asked (for_move, 2.7 좋은 7).
    // N7: a move none of whose stands is reached on the filled map is dropped. When a stand was reached on the map after the digs and
    // before any slot or row, the slots and rows of this answer that cut it are named (the fewest found by freeing them), and the
    // warning says what was cut, that the open land outside the range is walkable, and that the move is checked again when given with
    // the rows moved; else it says no way was there before this answer either.
    static void MovesAfter(BasePlanGrid g, BasePlanVerdict v, Filler fill)
    {
        if (!g.In.Move) return;
        // N6 (P7): the movable objects not fitting the design that no kept move takes, counted over the list before the cut of ten
        // (an object past the ten has no number: the same object is its tile and item)
        var all = AIBasePlanMove.AllObjects(g);
        var misfit = all.FindAll(o => o.Movable && o.Misfit.Count > 0);
        try { MovesKept(g, v, fill, all); }
        finally { v.MovesLeft = misfit.FindAll(o => !v.Moves.Exists(m => m.FromX == o.X && m.FromY == o.Y && m.Item == o.Obj.id)).Count; }
    }
    static void MovesKept(BasePlanGrid g, BasePlanVerdict v, Filler fill, List<PlanMoveObject> objs)
    {
        if (fill.MoveWants.Count == 0) return;
        var r = fill.Reach();
        var cut = new List<(BasePlanMove m, List<int> targets)>(); var none = new List<BasePlanMove>();
        foreach (var (m, _) in fill.MoveWants)
        {
            if (!fill.MoveSlots.TryGetValue(m, out var slot)) { v.Warnings.Add($"moves {m.N} 버림: {m.ToZone}에 {m.Item}의 kind가 맞는 줄 빈 칸이 없음"); continue; }
            var stands = MoveStands(m);
            if (!stands.Exists(t => Reached(g, r, t.x, t.y)))
            {
                // 3판 V6: the target is a row tile — left as the row's free tile again (its generic item)
                slot.Item = KindOf(m.Item) == "store" ? "chest" : "station";
                var before = new List<int>();
                foreach (var t in stands) if (fill.ReachedBefore(t.x, t.y) && !before.Contains(g.Idx(t.x, t.y))) before.Add(g.Idx(t.x, t.y));
                if (before.Count > 0) cut.Add((m, before)); else none.Add(m);
                continue;
            }
            m.To = slot.Id;
            slot.ForMove = m.Id;   // review-D 확인6: the target kept for its move, an AI's too (no other member places there meanwhile)
            v.Moves.Add(m);
        }
        if (cut.Count == 0 && none.Count == 0) return;
        // the words made after the loop and put in at once: an error while naming the cut says only that it was not found
        var words = new List<string>();
        try
        {
            if (cut.Count > 0)
                foreach (var w in fill.CutWays(cut.ConvertAll(c => c.targets)))
                    words.Add(AIBasePlanMove.WayCutText(w, w.Moves.ConvertAll(i => Dropped(cut[i].m, objs))));
            if (none.Count > 0) words.Add(AIBasePlanMove.NoWayText(none.ConvertAll(m => Dropped(m, objs))));
        }
        catch (Exception)
        {
            words.Clear();
            if (cut.Count > 0) words.Add(AIBasePlanMove.CutUnknownText(cut.ConvertAll(c => Dropped(c.m, objs))));
            if (none.Count > 0) words.Add(AIBasePlanMove.NoWayText(none.ConvertAll(m => Dropped(m, objs))));
        }
        v.Warnings.AddRange(words);
    }
    static bool Reached(BasePlanGrid g, bool[] r, int x, int y) => g.A.In(x, y) && r[g.Idx(x, y)];
    // the tiles a member may stand on to strike a move's object: its four sides (inside the area or not)
    static List<(int x, int y)> MoveStands(BasePlanMove m)
    {
        var l = new List<(int x, int y)>();
        for (int x = m.FromX; x < m.FromX + m.W; x++) { l.Add((x, m.FromY - 1)); l.Add((x, m.FromY + m.H)); }
        for (int y = m.FromY; y < m.FromY + m.H; y++) { l.Add((m.FromX - 1, y)); l.Add((m.FromX + m.W, y)); }
        return l;
    }
    // a dropped move as its warning names it: the facts' number, the item, its tile, outside the base range
    static (int n, string item, int x, int y, bool outside) Dropped(BasePlanMove m, List<PlanMoveObject> objs) =>
        (m.N, m.Item, m.FromX, m.FromY, objs.Exists(o => o.X == m.FromX && o.Y == m.FromY && o.Obj.id == m.Item && o.Outside));
}

public static partial class AIBasePlanMove
{
    public const long BoardFreshMs = 60_000;   // 2.8 N6: a chest's inside as the board says it within 60 s (AIShareBoard)

    /// <summary>②단계 N5 (N6 · 3.4): what the team board says of a chest's inside — known only when it was opened within 60 s (review-B 꼭1: OpenedMs);
    /// the items inside counted. null: no board row.</summary>
    public static PlanObjectFact ChestFact(BoardChest c, long nowMs)
    {
        if (c == null) return null;
        // review-B 꼭1: from the last opening only (SeenMs moves whenever the chest is in view; its items are the last opening's)
        var f = new PlanObjectFact { InnerKnown = c.Opened && c.OpenedMs > 0 && nowMs - c.OpenedMs <= BoardFreshMs };
        if (f.InnerKnown) foreach (var kv in c.Items) f.Inner += Math.Max(0, kv.Value);
        return f;
    }
}
