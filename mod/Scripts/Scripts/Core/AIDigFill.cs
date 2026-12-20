// AIDigFill — Unity-free rules for placed-wall classification, dig-and-refill walk state, and refill debt tracking:
//   DigFillRules.Decide    whether a walk breaks placed walls and refills them (no closed way, or closed > open + LongerTiles)
//   DigFillRules.Due       when a dug placed-wall cell is due to be refilled (past PassTiles and not on remaining path, or walk over)
//   DigFillRules.FillOrder prioritizes inner cells first when blocks are scarce and fills farthest-from-body first
//   DigFillRules.PickBlock prefers the broken wall's own block, otherwise any available wall block in the bag
//   DigFillDebt            tracks open placed-wall cells left by cut or interrupted walks for automatic refill rows
using System;
using System.Collections.Generic;

public enum PlacedWallSource { None = 0, WidenSeal = 1, Remembered = 2, Ledger = 3, Craftable = 4 }

public readonly struct PlacedWallInfo
{
    public readonly bool InScope;
    public readonly PlacedWallSource Source;
    public bool IsPlaced => Source != PlacedWallSource.None;
    public PlacedWallInfo(bool inScope, PlacedWallSource source) { InScope = inScope; Source = source; }
}

public struct DigFillVerdict
{
    public bool Dig;       // break the band on this walk and fill each cell again once past it
    public bool Refused;   // the band way would be taken (no closed way, or too long) but there is no block and no bag room: not dug
    public string Why;
    public string WhyShape;
}

public struct DigFillCell
{
    public int X, Y, Obj;  // the cell and the wall block it held (an ObjectID as int)
    public int Depth;      // 1: next to a room (the inner ring), 2: farther (the outer ring of a double ring)
    public int Order;      // the order it was dug in
    public bool Placed;    // true when the mined cell was a placed wall
}

public static class DigFillRules
{
    // Maximum extra tiles allowed for a closed detour before digging through and refilling placed walls.
    public const int LongerTiles = 20;
    // past a dug cell this far (Euclidean, tiles) and the cell not on the way left: filled (the same distance as the existing place back,
    // MoveRunParams.ReclosePassTiles)
    public const float PassTiles = 1.5f;
    // the walk over (arrived, or the target mined): a cell the body does not stand in is filled
    public const float StandOffTiles = 0.8f;
    // 검수 1 중3: an owed cell is given up after DebtTries failed places or DebtSeconds after it was first offered (told upward once)
    public const int DebtTries = 3;
    public const float DebtSeconds = 900f;
    public const int FillPressesMax = 4;
    public const float FillWatchSeconds = 12f;

    // Cuts a wall-fill placement after FillWatchSeconds or FillPressesMax completed presses (not mid-press).
    public static string FillWatchCut(int presses, bool pressing, float elapsed)
    {
        if (elapsed > FillWatchSeconds) return $"벽 메우기 {(int)FillWatchSeconds}초 시간 초과";
        if (!pressing && presses >= FillPressesMax) return $"벽 메우기 {FillPressesMax}회 시도 후 미설치";
        return null;
    }
    public static string FillWatchCutShape(int presses, bool pressing, float elapsed)
    {
        if (elapsed > FillWatchSeconds) return "벽 메우기 #초 시간 초과";
        if (!pressing && presses >= FillPressesMax) return "벽 메우기 #회 시도 후 미설치";
        return null;
    }

    // Measures wall-fill watch duration from settle/place entry only (0 while walking to stand).
    public static float FillElapsed(float settleStart, float now) => settleStart < 0f ? 0f : Math.Max(0f, now - settleStart);

    // True when PlaceStale failed due to a temporary body overlap on the tile.
    public static bool IsOverlapStale(string why)
        => !string.IsNullOrEmpty(why) && why.IndexOf("몸이 겹침", StringComparison.Ordinal) >= 0;

    // True when a refill skill ended because a wall already stands on the tile.
    public static bool DebtAlreadyResolved(SkillEnd end) => end == SkillEnd.TargetGone;

    // Waits for auto-pickup on a dug placed-wall cell so the broken block can be reused to refill immediately.
    public static bool MineNoPickupWait(bool targetCell, bool fillMine) => !targetCell && !fillMine;

    // 검수 1 하1: the open way is planned only when the closed way was held by a fill cell (it asked one) and either found none or is longer
    // than the open way could ever be shorter by N — the open way's lower bound is the straight distance (Chebyshev: a way of 4- or 8-way
    // steps is never shorter). A walk inside a base whose closed way is near the straight line plans once, as before
    public static bool PlanOpen(bool fillOn, bool fillMode, bool closedAskedFill, int closedTiles, int lowerBound, int longer = LongerTiles)
        => fillOn && !fillMode && closedAskedFill && (closedTiles < 0 || (long)closedTiles - lowerBound > longer);
    public static int LowerBound(int fx, int fy, int tx, int ty) => Math.Max(Math.Abs(tx - fx), Math.Abs(ty - fy));
    // Decides whether to switch from the closed route to the open route, keeping a complete closed route over a partial open leg.
    public static DigFillVerdict Switch(int closedTiles, int openTiles, bool openBreaksFill, bool haveBlock, bool bagRoom, bool closedPartial = false, bool openPartial = false)
        => openTiles >= 0 && !openBreaksFill ? new DigFillVerdict { Why = "연 길도 메울 벽을 깨지 않음 — 닫은 길로 감" }
            : closedTiles >= 0 && !closedPartial && openPartial ? new DigFillVerdict { Why = "닫은 길은 완전 도달, 연 길은 창 밖 부분 구간 — 닫은 길로 감" }
            : Decide(closedTiles, openTiles, haveBlock, bagRoom, false);
    // 검수 1 중5: the way left of a path for the body at (bx, by) — the tiles after the one nearest the body
    public static HashSet<(int x, int y)> WayLeft(IList<(int x, int y)> path, float bx, float by)
    {
        var left = new HashSet<(int x, int y)>();
        if (path == null || path.Count == 0) return left;
        int near = 0; float best = float.MaxValue;
        for (int i = 0; i < path.Count; i++) { float dx = path[i].x - bx, dy = path[i].y - by; float d = dx * dx + dy * dy; if (d < best) { best = d; near = i; } }
        for (int i = near + 1; i < path.Count; i++) left.Add(path[i]);
        return left;
    }
    // 검수 1 중3 (순서): which due cells are filled — the inner ring first when the blocks are short — and in what order: the cell farthest
    // from the body first. Going out the inner cell is placed standing in the outer hole, then the outer from outside; going in the outer
    // is placed standing in the inner hole, then the inner from the room. So a stand is never closed off by the fill before
    public static List<DigFillCell> FillOrder(IEnumerable<DigFillCell> due, int blocks, float bx, float by, out List<DigFillCell> leftOpen)
    {
        var l = FillOrder(due, blocks, out leftOpen);
        float D(DigFillCell c) { float dx = c.X - bx, dy = c.Y - by; return dx * dx + dy * dy; }
        l.Sort((a, b) => D(b).CompareTo(D(a)) != 0 ? D(b).CompareTo(D(a)) : a.Order.CompareTo(b.Order));
        return l;
    }
    // Classifies how a mined wall cell is handled: None (no refill), Fill (refill once passed), or Owe (record as debt at walk end).
    public enum Mined { None, Fill, Owe }
    public static Mined OnMined(bool fillOn, bool fillCell, bool fillMode, bool openIsEnough, bool targetCell)
        => !fillOn || !fillCell ? Mined.None : openIsEnough || targetCell || !fillMode ? Mined.Owe : Mined.Fill;

    // closedTiles / openTiles: the way's tiles with the band closed / open (-1: no such way). haveBlock: a wall block to fill with in the
    // bag; bagRoom: room for the broken wall's block. trapped: no way out of the base without breaking a base wall — dug whatever the blocks
    // 검수 1 (HEAD 요청, 모양 바뀜): walkOnly — a walk that breaks no wall at all (the base plan side's TunnelSkill.WalkOnly, joined later):
    // never dig and fill, trapped or not
    public static DigFillVerdict Decide(int closedTiles, int openTiles, bool haveBlock, bool bagRoom, bool trapped, int longer = LongerTiles, bool walkOnly = false)
    {
        if (walkOnly) return new DigFillVerdict { Why = "벽을 부수지 않는 걸음 — 파지 않음", WhyShape = "벽을 부수지 않는 걸음 — 파지 않음" };
        if (openTiles < 0) return new DigFillVerdict { Why = "벽을 열어도 길 없음", WhyShape = "벽을 열어도 길 없음" };
        if (trapped) return new DigFillVerdict { Dig = true, Why = "갇힘 — 파고 나간 뒤 메움", WhyShape = "갇힘 — 파고 나간 뒤 메움" };
        if (closedTiles >= 0 && (long)closedTiles - openTiles <= longer)
            return new DigFillVerdict
            {
                Why = $"닫은 길 {closedTiles}칸(연 길 {openTiles}칸보다 {Math.Max(0, closedTiles - openTiles)}칸 김, {LongerText(longer)} 이내) — 닫은 길로 감",
                WhyShape = $"닫은 길 #칸(연 길 #칸보다 #칸 김, {(longer == int.MaxValue ? "제한 없음" : "#칸")} 이내) — 닫은 길로 감",
            };
        string way = closedTiles < 0 ? "닫은 길 없음" : $"닫은 길 {closedTiles}칸이 연 길 {openTiles}칸보다 {closedTiles - openTiles}칸 김";
        string wayShape = closedTiles < 0 ? "닫은 길 없음" : "닫은 길 #칸이 연 길 #칸보다 #칸 김";
        if (!haveBlock && !bagRoom) return new DigFillVerdict { Refused = true, Why = $"{way} — 메울 블록도 가방 자리도 없어 파지 않음", WhyShape = $"{wayShape} — 메울 블록도 가방 자리도 없어 파지 않음" };
        return new DigFillVerdict { Dig = true, Why = $"{way} — 파고 지나간 뒤 메움", WhyShape = $"{wayShape} — 파고 지나간 뒤 메움" };
    }
    static string LongerText(int longer) => longer == int.MaxValue ? "제한 없음" : $"{longer}칸";

    // a dug cell is due: the walk over — the body off the cell; walking — PassTiles past it and the cell not on the way left
    public static bool Due(int cx, int cy, float bx, float by, ICollection<(int x, int y)> wayLeft, bool walkOver)
    {
        float dx = bx - cx, dy = by - cy; float d = (float)Math.Sqrt(dx * dx + dy * dy);
        if (walkOver) return d >= StandOffTiles;
        return d >= PassTiles && (wayLeft == null || !wayLeft.Contains((cx, cy)));
    }

    // the due cells in the order they are filled — the inner cells first (Depth), then as dug — and with blocks (-1: no limit) only that
    // many; the rest left open
    public static List<DigFillCell> FillOrder(IEnumerable<DigFillCell> due, int blocks, out List<DigFillCell> leftOpen)
    {
        var l = new List<DigFillCell>(); leftOpen = new List<DigFillCell>();
        if (due == null) return l;
        var all = new List<DigFillCell>(due);
        all.Sort((a, b) => a.Depth != b.Depth ? a.Depth.CompareTo(b.Depth) : a.Order.CompareTo(b.Order));
        foreach (var c in all) if (blocks < 0 || l.Count < blocks) l.Add(c); else leftOpen.Add(c);
        return l;
    }

    // the block a cell is filled with: its own block when the bag holds one, else the first wall block the bag holds (bag: the wall
    // blocks in the bag with counts, in the caller's order), else -1
    public static int PickBlock(int sameObj, IList<(int id, int n)> bag)
    {
        if (bag == null) return -1;
        foreach (var b in bag) if (b.id == sameObj && b.n > 0) return sameObj;
        foreach (var b in bag) if (b.n > 0) return b.id;
        return -1;
    }
    // the wall blocks there are for fills (every count summed)
    public static int Blocks(IList<(int id, int n)> bag) { int n = 0; if (bag != null) foreach (var b in bag) if (b.n > 0) n += b.n; return n; }

    public static string RowFact(int walls, string at, int blocks)
        => $" · 길이 놓인 벽 {walls}칸{(string.IsNullOrEmpty(at) ? "" : $"({at}{(walls > 1 ? " 등" : "")})")}을 지남 — 닫은 길이 없거나 {LongerTiles}칸 넘게 멀면 파고 지나간 뒤 메움{(blocks >= 0 ? $"(가진 벽 블록 {blocks}개)" : "")}";
    public static string WallWord() => "놓인 벽";
    // Keeps the plain route when no closed route exists or the closed route would trigger dig-and-fill.
    public static bool KeepPlain(int roundTiles, int plainTiles, bool roundPartial = false, bool plainPartial = false)
        => roundTiles < 0 || Switch(roundTiles, plainTiles, true, true, false, roundPartial, plainPartial).Dig;
    // True when no closed way exists after hitting placed walls and the trapped verdict confirms enclosure.
    public static bool FenceTrapped(int closedTiles, bool placedAsked, in TrappedVerdict verdict)
        => closedTiles < 0 && placedAsked && verdict.IsTrapped;
    public const string FenceWhy = "놓인 벽에 갇힘(닫은 길도, 놓인 벽을 깨지 않고 나갈 길도 없음) — 파고 나간 뒤 메움";
    // Single source of truth for in-base scope and 4-source placed-wall classification.
    public static PlacedWallInfo ClassifyPlacedWall(
        bool inBase, bool widenSeal, bool remembered, bool inLedger,
        Func<bool> isCraftable, Func<string> objName)
    {
        if (widenSeal) return new PlacedWallInfo(true, PlacedWallSource.WidenSeal);
        if (!inBase) return new PlacedWallInfo(false, PlacedWallSource.None);
        if (remembered) return new PlacedWallInfo(true, PlacedWallSource.Remembered);
        if (inLedger) return new PlacedWallInfo(true, PlacedWallSource.Ledger);
        if (isCraftable == null || !isCraftable()) return new PlacedWallInfo(true, PlacedWallSource.None);
        string name = objName?.Invoke() ?? "";
        return new PlacedWallInfo(true, AIBaseWalls.NaturalMadeWalls.Contains(name) ? PlacedWallSource.None : PlacedWallSource.Craftable);
    }

    public static bool IsPlacedWall(
        bool inBase, bool widenSeal, bool remembered, bool inLedger,
        Func<bool> isCraftable, Func<string> objName)
        => ClassifyPlacedWall(inBase, widenSeal, remembered, inLedger, isCraftable, objName).IsPlaced;

    // the log line's body (the caller writes "SKILL 파들어가기: " before it): state opened / filled / left-open
    public static string Line(string state, int x, int y, string block, string why)
        => $"base wall ({x},{y}) {state}{(string.IsNullOrEmpty(block) ? "" : " block=" + block)}{(string.IsNullOrEmpty(why) ? "" : " — " + why)}";
}

// 검수 1 중5: one dig walk's fill state and choices (TunnelSkill holds one and only wires the game reads to it): the plan step (closed first,
// the open way only by PlanOpen, fill mode only by Switch), the cells mined (OnMined), the due cells and the next fill (Due / FillOrder /
// PickBlock), and the cells owed at its end (every cell still open: noted to fill, noted to owe, the fill running)
public sealed class DigFillWalk
{
    public bool FillOn, FillMode, OpenIsEnough;
    // 검수 3 하2: Opened — the closers are open now (fill mode by the verdict, or trapped); a trapped walk that got out (Escape) is closed again
    // and plans by the usual rule (the closed way first, the open one only more than N longer), its fill mode kept for the cells dug inside
    public bool Opened, Escaped;
    public bool OpenedNow;
    public bool Fenced, WalkOnly;
    public string Why = "";
    public string WhyShape = "";
    public readonly List<DigFillCell> Dug = new List<DigFillCell>();        // to fill once past
    public readonly List<DigFillCell> OweAtEnd = new List<DigFillCell>();   // owed at the end, not filled in the walk
    public int DugN, FilledN, OwedN;
    public int Asked;
    public bool Filling; public DigFillCell FillCell;
    string _lastLog;

    // Re-closes placed walls after mining one cell on a normal walk so any further wall triggers a fresh 20-tile comparison.
    public bool RecloseAfterMine()
    {
        if (!FillOn || (Fenced && !Escaped)) return false;
        Opened = false;
        return true;
    }

    public T Plan<T>(Func<T> closed, Func<int> asked, int lowerBound, Func<T> open, Func<T, int> tiles, Func<T, bool> breaksFill, Func<bool> have, Func<T, bool> room, Action<string> log, Func<TrappedVerdict> trapped = null, Func<T, bool> isPartial = null) where T : class
        => Plan(closed, asked, lowerBound, open, tiles, breaksFill, have, room, log, out _, null, null, trapped, isPartial);

    // Evaluates the closed-wall route first and optionally compares the open-wall route, returning the chosen route together with its unseen-blocked flag.
    public T Plan<T>(Func<T> closed, Func<int> asked, int lowerBound, Func<T> open, Func<T, int> tiles, Func<T, bool> breaksFill, Func<bool> have, Func<T, bool> room, Action<string> log,
        out bool unseenBlocked, Func<bool> readClosedUnseen, Func<bool> readOpenUnseen,
        Func<TrappedVerdict> trapped = null, Func<T, bool> isPartial = null) where T : class
    {
        OpenedNow = false;
        unseenBlocked = false;
        bool hasTv = false;
        TrappedVerdict tv = default;
        TrappedVerdict ReadTrapped() { if (!hasTv) { hasTv = true; tv = trapped(); } return tv; }
        if (Fenced && !Escaped)
        {
            int a = Asked;
            Escaped = true;
            var cp = closed();
            bool free = (cp != null && (isPartial == null || !isPartial(cp))) || (trapped != null && !ReadTrapped().IsTrapped);
            Escaped = false; Asked = a;
            if (free && Escape()) log?.Invoke("dig-fill: out of the walls it was trapped in (a closed way, or the body's way out without breaking a placed wall) — placed walls closed again, the usual rule from now");
        }
        int h0 = asked();
        var c = closed();
        bool closedUnseen = c == null && readClosedUnseen != null && readClosedUnseen();
        int ct = c != null ? tiles(c) : -1;
        if (!DigFillRules.PlanOpen(FillOn, Opened, asked() > h0, ct, lowerBound))
        {
            unseenBlocked = closedUnseen;
            return c;
        }
        bool closedHit = asked() > h0;
        var o = open();
        bool openUnseen = o == null && readOpenUnseen != null && readOpenUnseen();
        bool brk = o != null && breaksFill(o);
        bool cp2 = c != null && isPartial != null && isPartial(c);
        bool op2 = o != null && isPartial != null && isPartial(o);
        bool fence = false;
        TrappedVerdict curTv = default;
        if (brk && ct < 0 && closedHit && trapped != null)
        {
            curTv = ReadTrapped();
            fence = DigFillRules.FenceTrapped(ct, closedHit, curTv);
        }
        var v = fence ? DigFillRules.Decide(ct, o != null ? tiles(o) : -1, brk && have(), brk && room(o), true, walkOnly: WalkOnly) : DigFillRules.Switch(ct, o != null ? tiles(o) : -1, brk, brk && have(), brk && room(o), cp2, op2);
        if (fence && v.Dig) v.Why = v.WhyShape = DigFillRules.FenceWhy;
        else if (!v.Dig && curTv.IsUnknown)
        {
            string note = $" (갇힘 판정={AIWayRules.TrappedWord(curTv)})";
            v.Why += note;
            v.WhyShape = (string.IsNullOrEmpty(v.WhyShape) ? v.Why : v.WhyShape + note);
        }
        Why = v.Why;
        WhyShape = string.IsNullOrEmpty(v.WhyShape) ? v.Why : v.WhyShape;
        string line = $"dig-fill {(v.Dig ? "on" : "off")}: {v.Why}";
        if (line != _lastLog) { _lastLog = line; log?.Invoke(line); }
        if (!v.Dig)
        {
            unseenBlocked = closedUnseen;
            return c;
        }
        FillMode = true; Opened = true; OpenedNow = true;
        if (fence) { Fenced = true; Escaped = false; }
        unseenBlocked = openUnseen;
        return o;
    }
    // a mined cell: noted to fill or to owe (DigFillRules.OnMined); the kind returned
    public DigFillRules.Mined Mined(int x, int y, int obj, int depth, bool fillCell, bool targetCell, bool placed = false)
    {
        var k = DigFillRules.OnMined(FillOn, fillCell, FillMode, OpenIsEnough, targetCell);
        if (k == DigFillRules.Mined.None) return k;
        var c = new DigFillCell { X = x, Y = y, Obj = obj, Depth = depth, Order = ++DugN, Placed = placed };
        (k == DigFillRules.Mined.Fill ? Dug : OweAtEnd).Add(c);
        return k;
    }
    public List<DigFillCell> Due(float bx, float by, IList<(int x, int y)> path, bool walkOver)
    {
        var due = new List<DigFillCell>();
        if (!FillMode || Dug.Count == 0) return due;
        var left = walkOver ? null : DigFillRules.WayLeft(path, bx, by);
        foreach (var c in Dug) if (DigFillRules.Due(c.X, c.Y, bx, by, left, walkOver)) due.Add(c);
        return due;
    }
    // the next fill: the due cells in FillOrder; those with no block left go to owe (out of Dug). True with the cell and its block (out of
    // Dug, Filling on)
    public bool NextFill(float bx, float by, IList<(int x, int y)> path, bool walkOver, IList<(int id, int n)> bag, List<DigFillCell> owe, out DigFillCell cell, out int block)
    {
        cell = default; block = -1;
        var due = Due(bx, by, path, walkOver);
        if (due.Count == 0) return false;
        var fill = DigFillRules.FillOrder(due, DigFillRules.Blocks(bag), bx, by, out var leftOpen);
        foreach (var c in leftOpen) { Take(c); owe?.Add(c); }
        foreach (var c in fill)
        {
            Take(c);
            int b = DigFillRules.PickBlock(c.Obj, bag);
            if (b < 0) { owe?.Add(c); continue; }
            cell = c; block = b; Filling = true; FillCell = c;
            return true;
        }
        return false;
    }
    void Take(DigFillCell c) => Dug.RemoveAll(d => d.X == c.X && d.Y == c.Y);
    public void FillEnded(bool done) { if (Filling && done) FilledN++; Filling = false; }
    // every cell still open at the walk's end (the fill running, noted to fill, noted to owe); cleared
    public List<DigFillCell> EndOwes()
    {
        var l = new List<DigFillCell>();
        if (Filling) { l.Add(FillCell); Filling = false; }
        l.AddRange(Dug); l.AddRange(OweAtEnd); Dug.Clear(); OweAtEnd.Clear();
        return l;
    }
    public bool AnyOpen => Filling || Dug.Count > 0 || OweAtEnd.Count > 0;
    // True while a placed-wall cell is being mined, queued to fill, or actively refilled.
    public bool Pending(bool miningFill) => FillOn && (miningFill || Filling || Dug.Count > 0);
    // 검수 2 중5 (K) · 커밋 5: the closed planning's closer — a wall someone else made is closed and its ask counted (Asked), else the rest
    public Func<TP, TO, bool> CountOthers<TP, TO>(Func<TP, TO, bool> others, Func<TP, TO, bool> rest)
        => (p, o) => { if (others != null && others(p, o)) { Asked++; return true; } return rest != null && rest(p, o); };
    // Keeps placed walls open while fenced and closes them again once Escaped is true.
    public Func<TP, TO, bool> TrappedCloser<TP, TO>(Func<TP, TO, bool> pre, Func<TP, TO, bool> placed)
        => pre == null && placed == null ? null : (Func<TP, TO, bool>)((p, o) =>
        {
            if (Escaped && placed != null && placed(p, o)) { Asked++; return true; }
            return pre != null && pre(p, o);
        });
    // Exits trapped mode and re-closes placed walls for subsequent plans.
    public bool Escape()
    {
        if (Escaped || !FillMode || !Opened) return false;
        Escaped = true; Opened = false; Why = ""; WhyShape = "";
        return true;
    }
    // 검수 2 중5 (M): a walk segment past a dug cell stops for its fill — read at most every 0.25 s while walking
    float _checkAt = -1f;
    public bool Interrupt(bool walking, float now, float bx, float by, Func<IList<(int x, int y)>> path)
    {
        if (!walking || !FillMode || Dug.Count == 0 || now < _checkAt) return false;
        _checkAt = now + 0.25f;
        return Due(bx, by, path?.Invoke(), false).Count > 0;
    }
    // Enters fenced dig-fill mode at start for a walk offered while trapped.
    public bool StartTrapped(bool trapped)
    {
        if (!FillOn || !trapped || OpenIsEnough || FillMode) return false;
        var dv = DigFillRules.Decide(-1, 0, true, true, true);
        Fenced = true; Escaped = false; FillMode = true; Opened = true; Why = dv.Why; WhyShape = dv.WhyShape;
        return true;
    }
}

public enum DigFillWhyKind
{
    Other = 0,
    OpenIsEnough = 1,
    DoneOnTile = 2,
    WalkStopped = 3,
    PlaceFailed = 4
}

public enum DigFillDropKind
{
    Expired = 1,
    StaleTries = 2,
    PlaceFailed = 3,
    TriesFailed = 4
}

// Per-character cells left open for base-wall fill repayment. Persisted per world via AIDigFillDebtBook.
public sealed class DigFillDebt
{
    public sealed class Item
    {
        public int X, Y, Obj, Depth, Tries;
        public float Since = float.NaN;
        public long CreatedUnix;
        public string Source = "";
        public DigFillWhyKind WhyKind;
        public string WhyDetail = "";
        public bool Told, Placed;
        public string Why => FormatWhy(WhyKind, WhyDetail);
    }
    public sealed class DeferredItem
    {
        public string OriginWorld = "";
        public string Who = "";
        public int X, Y, Obj, Depth;
        public string Source = "";
        public DigFillWhyKind WhyKind;
        public string WhyDetail = "";
        public bool Placed;
        public long CreatedUnix;
        public Action OnApplied;
    }
    public const float DebtMaxDist = 32f;
    static readonly Dictionary<string, DigFillDebt> _of = new Dictionary<string, DigFillDebt>(StringComparer.Ordinal);
    static readonly List<DeferredItem> _deferred = new List<DeferredItem>();
    static string _world = "";
    public static Func<long> UnixNow = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static Action OnChanged;
    public static Func<string, bool> OnEnsureWorldFor;
    static bool _suppressNotify;
    static void NotifyChanged() { if (!_suppressNotify) OnChanged?.Invoke(); }

    public static int DeferredCount => _deferred.Count;
    public static void ClearDeferred() => _deferred.Clear();

    // Holds a debt row until its origin world book is confirmed loaded and writable; deduplicates by (originWorld, who, x, y).
    public static bool Defer(string originWorld, string who, int x, int y, int obj, int depth, string source,
        DigFillWhyKind whyKind, string whyDetail, bool placed = false, long createdUnix = 0, Action onApplied = null)
    {
        originWorld = originWorld ?? "";
        who = who ?? "";
        long cu = createdUnix > 0 ? createdUnix : UnixNow();
        for (int i = 0; i < _deferred.Count; i++)
        {
            var d = _deferred[i];
            if (d.X == x && d.Y == y
                && string.Equals(d.OriginWorld, originWorld, StringComparison.Ordinal)
                && string.Equals(d.Who, who, StringComparison.Ordinal))
            {
                d.Obj = obj; d.Depth = depth; d.Source = source ?? "";
                d.WhyKind = whyKind; d.WhyDetail = whyDetail ?? ""; d.Placed = placed;
                if (d.CreatedUnix <= 0) d.CreatedUnix = cu;
                if (d.OnApplied == null && onApplied != null) d.OnApplied = onApplied;
                return false;
            }
        }
        _deferred.Add(new DeferredItem
        {
            OriginWorld = originWorld, Who = who, X = x, Y = y, Obj = obj, Depth = depth,
            Source = source ?? "", WhyKind = whyKind, WhyDetail = whyDetail ?? "",
            Placed = placed, CreatedUnix = cu, OnApplied = onApplied,
        });
        return true;
    }

    // Drains deferred rows matching the confirmed loaded world (including rows created before any world id was confirmed).
    public static List<DeferredItem> TakeDeferredFor(string worldId)
    {
        var taken = new List<DeferredItem>();
        if (string.IsNullOrEmpty(worldId) || _deferred.Count == 0) return taken;
        for (int i = _deferred.Count - 1; i >= 0; i--)
        {
            var d = _deferred[i];
            if (string.IsNullOrEmpty(d.OriginWorld) || string.Equals(d.OriginWorld, worldId, StringComparison.Ordinal))
            {
                taken.Add(d);
                _deferred.RemoveAt(i);
            }
        }
        taken.Reverse();
        return taken;
    }

    public static DigFillDebt Of(string who) { who = who ?? ""; if (!_of.TryGetValue(who, out var d)) _of[who] = d = new DigFillDebt(); return d; }
    public static void ClearAll() { _of.Clear(); _world = ""; }
    public static void SyncWorld(string world)
    {
        world = world ?? "";
        if (string.IsNullOrEmpty(world) || _world == world) return;
        if (!string.IsNullOrEmpty(_world)) _of.Clear();
        _world = world;
    }

    public static List<(string who, Item item)> CaptureAll()
    {
        var list = new List<(string who, Item item)>();
        foreach (var kv in _of)
        {
            foreach (var it in kv.Value.Items)
            {
                list.Add((kv.Key, new Item
                {
                    X = it.X, Y = it.Y, Obj = it.Obj, Depth = it.Depth, Tries = it.Tries,
                    Since = it.Since, CreatedUnix = it.CreatedUnix, Source = it.Source ?? "",
                    WhyKind = it.WhyKind, WhyDetail = it.WhyDetail ?? "",
                    Told = it.Told, Placed = it.Placed,
                }));
            }
        }
        return list;
    }

    // Merges disk-loaded items into live memory without firing change notifications.
    // Returns true if memory had keys absent from disk OR won over an older/different disk row on the same key.
    public static bool MergeLoaded(IEnumerable<(string who, Item item)> rows)
    {
        if (rows == null) return false;
        bool memDiffers = false;
        var loadedKeys = new HashSet<(string who, int x, int y)>();
        _suppressNotify = true;
        try
        {
            foreach (var r in rows)
            {
                if (r.item == null) continue;
                string w = r.who ?? "";
                loadedKeys.Add((w, r.item.X, r.item.Y));
                var d = Of(w);
                Item existing = null;
                foreach (var cur in d.Items) if (cur.X == r.item.X && cur.Y == r.item.Y) { existing = cur; break; }
                if (existing == null)
                {
                    d.Items.Add(r.item);
                }
                else if (r.item.CreatedUnix > existing.CreatedUnix)
                {
                    existing.Obj = r.item.Obj; existing.Depth = r.item.Depth; existing.Tries = r.item.Tries;
                    existing.Source = r.item.Source ?? ""; existing.WhyKind = r.item.WhyKind; existing.WhyDetail = r.item.WhyDetail ?? "";
                    existing.Placed = r.item.Placed; existing.Told = r.item.Told; existing.CreatedUnix = r.item.CreatedUnix;
                }
                else if (existing.CreatedUnix > r.item.CreatedUnix
                    || existing.Obj != r.item.Obj
                    || existing.Told != r.item.Told
                    || existing.Tries != r.item.Tries
                    || existing.Placed != r.item.Placed)
                {
                    memDiffers = true;
                }
            }
            foreach (var kv in _of)
                foreach (var cur in kv.Value.Items)
                    if (!loadedKeys.Contains((kv.Key, cur.X, cur.Y))) { memDiffers = true; break; }
        }
        finally { _suppressNotify = false; }
        return memDiffers;
    }

    // Assigns CreatedUnix once to any loaded row missing a positive timestamp so TTL always applies on disk.
    public static int NormalizeMissingCreatedUnix(long nowUnix)
    {
        int n = 0;
        foreach (var kv in _of)
            foreach (var it in kv.Value.Items)
                if (it.CreatedUnix <= 0) { it.CreatedUnix = nowUnix; n++; }
        return n;
    }

    public static List<(string who, Item item)> PruneExpiredAll(long nowUnix, bool suppressNotify = false)
    {
        var expired = new List<(string who, Item item)>();
        foreach (var kv in _of)
        {
            var d = kv.Value;
            for (int i = d.Items.Count - 1; i >= 0; i--)
            {
                var it = d.Items[i];
                if (it.CreatedUnix > 0 && nowUnix - it.CreatedUnix > (long)DigFillRules.DebtSeconds)
                {
                    expired.Add((kv.Key, it));
                    d.Items.RemoveAt(i);
                }
            }
        }
        if (expired.Count > 0 && !suppressNotify) NotifyChanged();
        return expired;
    }

    public readonly List<Item> Items = new List<Item>();
    public int Count => Items.Count;
    // One item per cell: re-registering keeps the original CreatedUnix and Told flag while updating block / reason.
    public void Add(int x, int y, int obj, int depth, string source, DigFillWhyKind whyKind, string whyDetail, bool placed = false, long createdUnix = 0)
    {
        foreach (var it in Items)
        {
            if (it.X == x && it.Y == y)
            {
                it.Obj = obj; it.Depth = depth; it.Source = source ?? ""; it.WhyKind = whyKind; it.WhyDetail = whyDetail ?? ""; it.Placed = placed;
                if (it.CreatedUnix <= 0) it.CreatedUnix = createdUnix > 0 ? createdUnix : UnixNow();
                NotifyChanged();
                return;
            }
        }
        long cu = createdUnix > 0 ? createdUnix : UnixNow();
        Items.Add(new Item { X = x, Y = y, Obj = obj, Depth = depth, Source = source ?? "", WhyKind = whyKind, WhyDetail = whyDetail ?? "", Placed = placed, CreatedUnix = cu });
        NotifyChanged();
    }
    public void Add(int x, int y, int obj, int depth, string source, string why, bool placed = false)
        => Add(x, y, obj, depth, source, DigFillWhyKind.Other, why, placed);
    public void MarkTold(Item it)
    {
        if (it == null || it.Told) return;
        it.Told = true;
        NotifyChanged();
    }
    // the mark on every debt row (AICandidate.targetLabel): the gather rules tell the owed fill rows by it
    public const string RowTag = "basefill";
    public bool Remove(int x, int y)
    {
        bool removed = Items.RemoveAll(i => i.X == x && i.Y == y) > 0;
        if (removed) NotifyChanged();
        return removed;
    }
    public bool Has(int x, int y) { foreach (var i in Items) if (i.X == x && i.Y == y) return true; return false; }
    // the cells found a wall again (filled by a row, by someone else, by the base keeping) are dropped; the count dropped
    public int Settle(Func<(int x, int y), bool> isWall)
    {
        if (isWall == null) return 0;
        int n = Items.RemoveAll(i => isWall((i.X, i.Y)));
        if (n > 0) NotifyChanged();
        return n;
    }

    // Assigns blocks to all owed cells in depth order, delegating to the ranged overload.
    public List<(Item it, int block)> Rows(IList<(int id, int n)> bag, float now, out List<Item> noBlock, out List<Item> expired)
        => Rows(bag, now, 0f, 0f, 0f, 0f, out noBlock, out expired);

    // Assigns blocks to owed cells, skipping cells under the body (< minDist) and prioritizing [minDist, maxDist] (inner-first, then nearer).
    public List<(Item it, int block)> Rows(IList<(int id, int n)> bag, float now, float bodyX, float bodyY, float minDist, float maxDist, out List<Item> noBlock, out List<Item> expired)
    {
        var rows = new List<(Item, int)>(); noBlock = new List<Item>(); expired = new List<Item>();
        long nowUnix = UnixNow();
        foreach (var it in Items)
        {
            if (it.CreatedUnix > 0)
            {
                if (nowUnix - it.CreatedUnix > (long)DigFillRules.DebtSeconds) expired.Add(it);
            }
            else if (float.IsNaN(it.Since)) it.Since = now;
            else if (now - it.Since > DigFillRules.DebtSeconds) expired.Add(it);
        }
        if (expired.Count > 0)
        {
            foreach (var it in expired) Items.Remove(it);
            NotifyChanged();
        }
        var left = new List<(int id, int n)>(); if (bag != null) left.AddRange(bag);
        float minSq = minDist > 0f ? minDist * minDist : 0f;
        float maxSq = maxDist > 0f ? maxDist * maxDist : float.MaxValue;
        float DistSq(Item a) { float dx = a.X - bodyX, dy = a.Y - bodyY; return dx * dx + dy * dy; }
        var near = new List<Item>();
        var far = new List<Item>();
        foreach (var it in Items)
        {
            float d2 = DistSq(it);
            if (d2 < minSq) continue;
            if (d2 <= maxSq) near.Add(it); else far.Add(it);
        }
        int Cmp(Item a, Item b)
        {
            int d = a.Depth.CompareTo(b.Depth);
            if (d != 0) return d;
            return DistSq(a).CompareTo(DistSq(b));
        }
        near.Sort(Cmp);
        far.Sort(Cmp);
        var order = new List<Item>(near.Count + far.Count);
        order.AddRange(near);
        order.AddRange(far);
        foreach (var it in order)
        {
            int b = DigFillRules.PickBlock(it.Obj, left);
            if (b < 0) { noBlock.Add(it); continue; }
            for (int i = 0; i < left.Count; i++) if (left[i].id == b) { left[i] = (b, left[i].n - 1); break; }
            rows.Add((it, b));
        }
        return rows;
    }

    // Computes per-block-id counts to reserve in the bag for active (non-expired) debt items (inner-first).
    public Dictionary<int, int> KeepCounts(IList<(int id, int n)> availWallBag)
    {
        var keep = new Dictionary<int, int>();
        if (Items.Count == 0 || availWallBag == null || availWallBag.Count == 0) return keep;
        long nowUnix = UnixNow();
        var left = new List<(int id, int n)>(availWallBag);
        var order = new List<Item>(Items.Count);
        foreach (var it in Items)
        {
            if (it.CreatedUnix > 0 && nowUnix - it.CreatedUnix > (long)DigFillRules.DebtSeconds) continue;
            order.Add(it);
        }
        order.Sort((a, b) => a.Depth.CompareTo(b.Depth));
        foreach (var it in order)
        {
            int b = DigFillRules.PickBlock(it.Obj, left);
            if (b < 0) continue;
            for (int i = 0; i < left.Count; i++) if (left[i].id == b) { left[i] = (b, left[i].n - 1); break; }
            keep[b] = (keep.TryGetValue(b, out int n) ? n : 0) + 1;
        }
        return keep;
    }
    // Removes an owed cell without incrementing Tries when the fill ended with TargetGone.
    public bool ResolveIfTargetGone(int x, int y, SkillEnd end)
        => DigFillRules.DebtAlreadyResolved(end) && Remove(x, y);

    // 검수 1 중3: a debt row's place ended failed — the tile cannot take it (another object on it, water, no stand: tileFault) or the
    // DebtTries-th failure: the item is dropped (true; the caller tells upward once). Not an owed cell: false
    public bool Failed(int x, int y, bool tileFault)
    {
        foreach (var it in Items)
        {
            if (it.X != x || it.Y != y) continue;
            it.Tries++;
            if (tileFault || it.Tries >= DigFillRules.DebtTries)
            {
                Items.Remove(it);
                NotifyChanged();
                return true;
            }
            NotifyChanged();
            return false;
        }
        return false;
    }
    public static string FormatWhy(DigFillWhyKind kind, string detail)
    {
        string d = detail ?? "";
        switch (kind)
        {
            case DigFillWhyKind.OpenIsEnough:
                return "길을 여는 걸음이라 지나간 뒤 메움";
            case DigFillWhyKind.DoneOnTile:
                return "걸음이 끝날 때 열린 채(몸이 그 칸에 있거나 목표 칸)";
            case DigFillWhyKind.WalkStopped:
                return "걸음이 끊김: " + d;
            case DigFillWhyKind.PlaceFailed:
                return "놓기 실패: " + d;
            default:
                return d;
        }
    }
    public static string FormatDropWhy(DigFillDropKind kind, int seconds, int tries, string detail)
    {
        string d = detail ?? "";
        switch (kind)
        {
            case DigFillDropKind.Expired:
                return $"{seconds}초 안에 메우지 못함";
            case DigFillDropKind.StaleTries:
            case DigFillDropKind.TriesFailed:
                return $"{tries}번 놓지 못함({d})";
            case DigFillDropKind.PlaceFailed:
                return $"놓을 수 없음({d})";
            default:
                return d;
        }
    }
    public static string DropEvent(int x, int y, string why, bool placed = false)
        => $"{DigFillRules.WallWord()} ({x},{y})를 메우지 못하고 빚에서 지움 — {why}";
    public static string RowDesc(int x, int y, string blockName, string why, bool placed = false)
        => $"{DigFillRules.WallWord()} ({x},{y}) 메우기 — 파고 지나간 뒤 열어 둔 칸{(string.IsNullOrEmpty(why) ? "" : "(" + why + ")")}을 {blockName}(으)로 다시 막음";
    public static string RowDesc(int x, int y, string blockName, DigFillWhyKind whyKind, string whyDetail, bool placed = false)
        => RowDesc(x, y, blockName, FormatWhy(whyKind, whyDetail), placed);
    public static string NoBlockEvent(int x, int y, string why, bool placed = false)
        => $"{DigFillRules.WallWord()} ({x},{y})를 파고 지나간 뒤 메우지 못함{(string.IsNullOrEmpty(why) ? "" : "(" + why + ")")} — 메울 벽 블록이 가방에 없음";
    public static string NoBlockEvent(int x, int y, DigFillWhyKind whyKind, string whyDetail, bool placed = false)
        => NoBlockEvent(x, y, FormatWhy(whyKind, whyDetail), placed);
}
