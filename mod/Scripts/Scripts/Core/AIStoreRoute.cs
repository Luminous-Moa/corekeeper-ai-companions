// 상자분류정리 K5 (2026-11-16, work/2026-11/2026-11-15-상자분류정리/design.md 4-1 ~ 4-4 · 3-7 · 7-2 K5): every deposit and store follows the
// roles — the pure part. The game side (AIShare.StoreRoute.cs, AIPlanner.StoreRoute.cs) calls it only behind chestsort.on
// (AITestSwitches.ChestSortActive) and only for the main base (SortScope Full) whose table is Live and whose roles are made; off, nothing here
// runs and the plans, the deposits and the LLM's text are as before, byte for byte.
//   DepositChestRoled  4-1 · 4-2: the deposit / tidy chest by RoleRank (ranks 0..5, keep never), the same rank by the old rule (nearer,
//                      Remembered first, more free, key). No roles: exactly the old DepositChest order (8-1 25)
//   Mark / AskOf       4-3-2 1 (8-1 27): an LLM store into the main base is marked when the plan comes (the where stays); its ask at the start
//   StepsOf            4-3-2 2: the route steps (kind route, "store <item> [count] chest:x,y [keep=K] [slot=N]") of an Expand
//   RoomFor            4-3-2 3 (8-1 28): a route step's chest still takes it at its start (else it is expanded again)
//   HostGoalOf         4-3-3 (8-1 29, N5 · 재검수 B'5): the host's /ai goal 보관 goes to the first share, the rest after it (3 at most)
//   NoRoomText         4-3-5: the event line when no chest takes it
//   AIPlanQueue        RouteReplace / RouteInsertAfter / OriginOf / RouteBack (plan_dropped counts the LLM's step, 재검수 B'6) / RouteTell
//                      (the stores of one plan in one line, 검수 C6)
using System;
using System.Collections.Generic;

// one LLM store step put into role chests (or a route step expanded again: the same origin) — what was asked, the expansions, the retries
public sealed class StoreRouteOrigin
{
    public PlanStep Step;                 // the LLM's own step (plan_dropped counts it, never the route steps)
    public StoreAsk Ask;
    public readonly List<ExpandResult> Results = new List<ExpandResult>();   // every expansion of it (the event line reads them)
    public int Retries;                   // 재검수 B'1: expanded again after one of its route steps ended blocked (RetryMax)
    public bool Again;                    // 재검수 B'4: the items over the caps expanded once more
    public bool Told;                     // its results went into the plan's line
    public string Source;                 // 검수 review-k5 F1: the plan it was told in (a line of a plan replaced since never waits)
    public bool OriginNamed;              // true when the original store step explicitly named a chest coordinate
    public bool OriginUnused;             // true when the original named chest carried the [안 씀] role
    public readonly HashSet<string> AvoidedChests = new HashSet<string>(StringComparer.Ordinal);
}

public static class AIStoreRoute
{
    public const string Kind = AIPlanCode.Route;
    public const int RetryMax = 2;        // 재검수 B'1: per original step
    public const int HostMax = 3;         // 재검수 B'5: the host goal set again on the next share, 3 times at most

    // ---------------------------------------------------------------- 4-1 · 4-2 the deposit chest by the roles
    // spots: the deposit candidates as DepositChestIn builds them (KnownChests; Known · Route · Remembered); rows: the base's table rows (the
    // roles' keys and the chests' contents); g: the item's group (0 = none: rank 5 only). rank: the chosen chest's rank (-1: none)
    public static ShareChestSpot DepositChestRoled(IList<ShareChestSpot> spots, Func<int, int, bool> inBase, float fromX, float fromY, int stack, IList<SortChest> rows, ChestRoleTable roles, int g, string item, out int rank, Action<ShareChestSpot> onFull = null)
    {
        rank = -1; ShareChestSpot best = null; int bestSub = 0; float bestD = 0f;
        if (spots == null || inBase == null) return null;
        foreach (var c in spots)
        {
            if (c == null || !c.Known || !c.Route || !inBase(c.X, c.Y)) continue;
            if (AIShareClaims.Room(c, stack) <= 0)
            {
                if (onFull != null && AIChestSort.RoleRank(ViewOf(c, rows, item), roles, g, item, stack, out _, anyRoom: true) >= 0) onFull(c);
                continue;
            }
            int r = AIChestSort.RoleRank(ViewOf(c, rows, item), roles, g, item, stack, out int sub);
            if (r < 0) continue;   // keep (or no room)
            float d = (c.X - fromX) * (c.X - fromX) + (c.Y - fromY) * (c.Y - fromY);
            if (best == null || r < rank || r == rank && (sub < bestSub || sub == bestSub && (d < bestD || d == bestD && (c.Remembered && !best.Remembered || c.Remembered == best.Remembered && (c.Free > best.Free || c.Free == best.Free && string.CompareOrdinal(c.Key, best.Key) < 0)))))
            { best = c; rank = r; bestSub = sub; bestD = d; }
        }
        return best;
    }
    // the spot as a table row: the row's key (the roles') and contents, the spot's own room facts (what the old rule saw)
    static SortChest ViewOf(ShareChestSpot c, IList<SortChest> rows, string item)
    {
        var row = RowAt(rows, c.X, c.Y);
        var v = new SortChest { Key = row?.Key ?? c.Key, X = c.X, Y = c.Y, Opened = c.Opened, Live = true, Slots = c.Slots, Free = c.Free };
        if (row != null) foreach (var kv in row.Items) if (kv.Value > 0) v.Items[kv.Key] = kv.Value;
        if (!string.IsNullOrEmpty(item)) { if (c.HasItem > 0) v.Items[item] = c.HasItem; else v.Items.Remove(item); }
        return v;
    }
    public static SortChest RowAt(IList<SortChest> rows, int x, int y)
    {
        if (rows != null) foreach (var r in rows) if (r != null && r.X == x && r.Y == y) return r;
        return null;
    }
    // 4-2: a deposit that went past g's chests, its spares and its pair chest (rank 5) or into the pair chest (rank 4) — once per group
    public static string DepositOverText(int g, string item, int x, int y, ChestRoleFact role)
    {
        string label = role?.Text ?? "";
        return $"[{ChestGroup.Name(g)}] 상자 가득 — {item}는 chest:{x},{y}({(label == "" ? "여분" : label)} 상자)에 넣음";
    }

    // ---------------------------------------------------------------- 4-3-2 1 marks (8-1 27)
    // an LLM store step (never a take); scopeOf: the scope of the base its where points at (chest:x,y / an area: that tile's base; base /
    // base:area: the main base; none: the base the member stands in, else the main base — the game side's StoreScope)
    public static bool TryTileKey(string where, out string tileKey)
    {
        if (AIPlanCode.TileOf(where, out int x, out int y)) { tileKey = $"{x},{y}"; return true; }
        if (!string.IsNullOrEmpty(where))
        {
            int comma = where.IndexOf(',');
            if (comma > 0 && int.TryParse(where.Substring(0, comma), out int px) && int.TryParse(where.Substring(comma + 1), out int py))
            {
                tileKey = $"{px},{py}";
                return true;
            }
        }
        tileKey = "";
        return false;
    }
    public static bool IsNamedChestWhere(string where)
        => !string.IsNullOrEmpty(where) && where.StartsWith("chest:", StringComparison.Ordinal) && AIPlanCode.TileOf(where, out _, out _);
    public static List<SortChest> FilterAvoided(IList<SortChest> rows, string avoid, ICollection<string> avoidedChests)
    {
        if (rows == null) return null;
        if (string.IsNullOrEmpty(avoid) && (avoidedChests == null || avoidedChests.Count == 0)) return rows as List<SortChest> ?? new List<SortChest>(rows);
        var skip = new HashSet<string>(StringComparer.Ordinal);
        if (TryTileKey(avoid, out string ak)) skip.Add(ak);
        if (avoidedChests != null)
            foreach (var w in avoidedChests)
                if (TryTileKey(w, out string k)) skip.Add(k);
        if (skip.Count == 0) return rows as List<SortChest> ?? new List<SortChest>(rows);
        var filtered = new List<SortChest>(rows.Count);
        foreach (var c in rows) if (c != null && !skip.Contains($"{c.X},{c.Y}")) filtered.Add(c);
        return filtered;
    }
    public static bool Routable(PlanStep st) => st != null && st.Do == "store" && !AIInventoryGoalForm.IsTidy(st);
    public static int Mark(IList<PlanStep> steps, Func<PlanStep, ChestSortScope> scopeOf)
    {
        int n = 0;
        if (steps == null || scopeOf == null) return 0;
        foreach (var st in steps) if (Routable(st) && scopeOf(st) == ChestSortScope.Full) { st.StoreRoute = true; n++; }
        return n;
    }
    // the ask of a store step: the LLM's step, or a route step expanded again (moved: what it put already — a count left; null when nothing is)
    // 검수 review-k5 F2: itemName — the item as the goal path reads it (the game side: AIBrain.TryItemPublic, case and other names → the
    // ObjectID name), so the ask's item is the very name the bag rows (StoreItem.Item) carry and Expand's filter matches; null: as written
    public static StoreAsk AskOf(PlanStep st, IList<SortChest> rows, int moved = 0, Func<string, string> itemName = null)
    {
        if (st == null) return null;
        int count = st.Count > 0 ? st.Count - Math.Max(0, moved) : 0;
        if (st.Count > 0 && count <= 0) return null;
        string item = AIInventoryGoalForm.NoItem(st.Item) ? null : itemName != null ? itemName(st.Item) ?? st.Item : st.Item;
        var a = new StoreAsk { Item = item, Slot = st.Slot, Count = count, Keep = st.Keep, Named = st.Where ?? "" };
        if (st.Where != null && st.Where.StartsWith("chest:", StringComparison.Ordinal) && AIPlanCode.TileOf(st.Where, out int x, out int y)) a.NamedKey = RowAt(rows, x, y)?.Key;
        return a;
    }

    // ---------------------------------------------------------------- 4-3-2 2 the route steps
    public static string WhereOf(RouteStep s) => $"chest:{s.X},{s.Y}";
    public static List<PlanStep> StepsOf(ExpandResult r)
    {
        var l = new List<PlanStep>();
        if (r != null) foreach (var s in r.Steps) l.Add(new PlanStep("store", s.Item, Math.Max(0, s.Count), WhereOf(s), s.Keep, s.Slot));
        return l;
    }
    // what is left of an expansion for one more (재검수 B'4: the items over the 8 steps and the shares the caps cut): the bag rows of those
    // items at the amounts to put now (Over: the whole item as the ask would, Capped: what the caps left)
    public static List<StoreItem> AgainItems(ExpandResult r, IList<StoreItem> bag, StoreAsk ask)
    {
        var l = new List<StoreItem>();
        if (r == null || bag == null) return l;
        foreach (var it in bag)   // the bag now, summed per item (what was put already is out of it)
        {
            if (it == null || it.N <= 0 || !r.Over.Contains(it.Item) && !r.Capped.ContainsKey(it.Item)) continue;
            var same = l.Find(x => x.Item == it.Item);
            if (same != null) same.N += it.N; else l.Add(new StoreItem { Item = it.Item, N = it.N, Stack = it.Stack, Group = it.Group, Slot = -1 });
        }
        foreach (var x in l)
        {
            if (r.Capped.TryGetValue(x.Item, out int c)) { x.N = Math.Min(x.N, c); continue; }   // what the caps left (keep is in it already)
            int n = x.N;
            if (ask != null && ask.Count > 0) n = Math.Min(n, ask.Count);
            if (ask != null && ask.Keep >= 0) n = Math.Min(n, x.N - ask.Keep);
            x.N = n;
        }
        l.RemoveAll(x => x.N <= 0);
        return l;
    }
    // HEAD 지시 (review-k5 L5): a copy of a base's table facts is used again while the table did not change (its version), or until minMs
    // passed since it was made (so a table read every frame copies at most once a minMs)
    public static bool FactsFresh(int seenVer, int ver, long seenMs, long nowMs, long minMs) => seenVer == ver || nowMs >= seenMs && nowMs - seenMs < minMs;
    public static bool HasMore(ExpandResult r) => r != null && (r.Over.Count > 0 || r.Capped.Count > 0);

    // ---------------------------------------------------------------- 4-3-2 3 a route step's chest at its start (8-1 28)
    // need: what the step puts (its count, or the bag less its keep); stack: the item's (0 = 1). A chest gone from the table: false; a chest not
    // seen: true (its room is not known; the errand finds out); seen: its room takes all of need
    public static bool RoomFor(IList<SortChest> rows, string where, string item, int stack, int need)
    {
        if (!AIPlanCode.TileOf(where, out int x, out int y)) return true;
        var c = RowAt(rows, x, y);
        if (c == null) return false;
        if (!c.Opened) return true;
        return AIChestSort.Room(c, item, AIChestSort.StackOrOne(stack)) >= Math.Max(1, need);
    }

    // ---------------------------------------------------------------- 4-3-3 the host's store goal (8-1 29)
    // the goal of share i of a host store's expansion: the chest, its count, and keep only on the last share (a count alone before it)
    public static void HostGoalOf(RouteStep s, bool last, out string where, out int count, out int keep)
    {
        where = s == null ? "" : WhereOf(s); count = s == null ? 0 : Math.Max(0, s.Count); keep = s != null && last ? s.Keep : -1;
        if (s != null && !last && count <= 0) count = 1;
    }
    // the shares after the first that the host goal goes on with (HostMax at most; the rest is said as left)
    public static List<RouteStep> HostNext(ExpandResult r)
    {
        var l = new List<RouteStep>();
        if (r == null) return l;
        for (int i = 1; i < r.Steps.Count && l.Count < HostMax; i++) l.Add(r.Steps[i]);
        return l;
    }

    // ---------------------------------------------------------------- 4-3-5 the line when no chest takes it
    // "store: CopperOre 12 넣을 상자 없음 — [광물]·여분·[블록]·나머지 기지 상자 모두 가득(표는 막힘 3분 전 읽음): (2,-12)[광물] · (5,-12)[광물] ·
    // (8,-4)여분 · 외 2곳. 이 가운데 하나에 빈 칸이 생기거나 상자를 더 놓으면 넣을 수 있음 — 가방에 둠. 상자를 더 놓을 수 있는지는 team.base 규칙
    // 줄의 빈 상자 수를 봄" — a fact known before any walk (the base's table), so nothing walks; age: how long before the block the table was
    // read. Not cut: the chests are FullAtMax at most and the items the first and a count
    // the chests the table saw full for it (": (2,-12)[광물] · (5,-12)[광물] · (8,-4)여분 · 외 2곳"; "" none)
    public static string FormatFullChests(IReadOnlyList<(int X, int Y, ChestRoleFact Role)> fullChests, int fullAtAll)
    {
        if (fullChests == null || fullChests.Count == 0) return "";
        var l = new string[fullChests.Count];
        for (int i = 0; i < fullChests.Count; i++) l[i] = $"({fullChests[i].X},{fullChests[i].Y}){fullChests[i].Role?.Text ?? ""}";
        return ": " + string.Join(" · ", l) + (fullAtAll > fullChests.Count ? $" · 외 {fullAtAll - fullChests.Count}곳" : "");
    }

    public static string FormatNoRoom(StoreNoRoomSnap snap)
    {
        if (snap == null) return "";
        string what = snap.Left.Count == 0
            ? "넣을 것"
            : snap.Left.Count == 1
                ? $"{snap.Left[0].Item} {snap.Left[0].Count}"
                : $"{snap.Left[0].Item} {snap.Left[0].Count} 외 {snap.Left.Count - 1}종";
        string full = snap.Group >= 1 ? $"[{ChestGroup.Name(snap.Group)}]·여분·[{ChestGroup.Name(AIChestSort.Pair(snap.Group))}]·나머지 기지 상자 모두 가득" : "기지 상자 모두 가득";
        string at = snap.Full.Text;
        string age = snap.TableAge.Text;
        return $"store: {(snap.IsHost ? "호스트 요청 — " : "")}{what} 넣을 상자 없음 — {full}{(age == "" ? "" : $"(표는 막힘 {age} 읽음)")}{at}. {(at == "" ? "" : "이 가운데 하나에 ")}빈 칸이 생기거나 상자를 더 놓으면 넣을 수 있음 — 가방에 둠";
    }

    public static string NoRoomText(ExpandResult r, Func<string, int> groupOf, bool host, ChestTableAge age)
        => FormatNoRoom(StoreNoRoomSnap.From(r, groupOf, host, age));
}

// How old a base's chest table was at a time: the read time and the time it was asked at. Not read: no age ("").
public sealed class ChestTableAge
{
    public static readonly ChestTableAge None = new ChestTableAge(false, 0, 0);

    public bool Read { get; }
    public long ReadMs { get; }
    public long AtMs { get; }

    public ChestTableAge(bool read, long readMs, long atMs)
    {
        Read = read;
        ReadMs = readMs;
        AtMs = atMs;
    }

    public long Seconds => Math.Max(0, (AtMs - ReadMs) / 1000);
    // "3초 전" / "2분 전"; "" when the table was never read
    public string Text
    {
        get
        {
            if (!Read) return "";
            long s = Seconds;
            return s < 60 ? $"{s}초 전" : $"{s / 60}분 전";
        }
    }
}

// The chests the table saw full for a store (their tile and role, FullAtMax at most) and how many there were.
public sealed class StoreFullChests
{
    private static readonly IReadOnlyList<(int X, int Y, ChestRoleFact Role)> EmptyChests = Array.AsReadOnly(new (int, int, ChestRoleFact)[0]);
    public static readonly StoreFullChests None = new StoreFullChests(null, 0);

    public IReadOnlyList<(int X, int Y, ChestRoleFact Role)> Chests { get; }
    public int All { get; }

    public StoreFullChests(IReadOnlyList<(int X, int Y, ChestRoleFact Role)> chests, int all)
    {
        if (chests == null || chests.Count == 0) Chests = EmptyChests;
        else
        {
            var copy = new (int, int, ChestRoleFact)[chests.Count];
            for (int i = 0; i < chests.Count; i++) copy[i] = (chests[i].X, chests[i].Y, chests[i].Role ?? ChestRoleFact.None);
            Chests = Array.AsReadOnly(copy);
        }
        All = all;
    }

    public static StoreFullChests Of(ExpandResult r)
    {
        if (r == null || r.FullAt.Count == 0) return None;
        var l = new List<(int, int, ChestRoleFact)>(r.FullAt.Count);
        for (int i = 0; i < r.FullAt.Count; i++) l.Add((r.FullAt[i].x, r.FullAt[i].y, r.FullAt[i].role));
        return new StoreFullChests(l, r.FullAtAll);
    }

    // ": (2,-12)[광물] · (5,-12)[광물] · (8,-4)여분 · 외 2곳"; "" none
    public string Text => AIStoreRoute.FormatFullChests(Chests, All);
}

// Immutable snapshot of a base store expansion blocked by full chests.
public sealed class StoreNoRoomSnap : IEventPayload
{
    private static readonly IReadOnlyList<(string Item, int Count)> EmptyLeft = Array.AsReadOnly(new (string, int)[0]);

    public bool IsHost { get; }
    public IReadOnlyList<(string Item, int Count)> Left { get; }
    public int Group { get; }
    public ChestTableAge TableAge { get; }
    public StoreFullChests Full { get; }

    public StoreNoRoomSnap(
        bool isHost,
        IReadOnlyList<(string Item, int Count)> left,
        int group,
        ChestTableAge tableAge,
        StoreFullChests full)
    {
        IsHost = isHost;
        if (left == null || left.Count == 0) Left = EmptyLeft;
        else
        {
            var copy = new (string, int)[left.Count];
            for (int i = 0; i < left.Count; i++) copy[i] = (left[i].Item ?? "", left[i].Count);
            Left = Array.AsReadOnly(copy);
        }
        Group = group;
        TableAge = tableAge ?? ChestTableAge.None;
        Full = full ?? StoreFullChests.None;
    }

    public static StoreNoRoomSnap From(ExpandResult r, Func<string, int> groupOf, bool host, ChestTableAge age)
    {
        var items = new List<(string, int)>();
        string first = null;
        if (r != null)
        {
            foreach (var kv in r.Left)
            {
                if (first == null) first = kv.Key;
                items.Add((kv.Key, kv.Value));
            }
        }
        int g = first == null || groupOf == null ? 0 : groupOf(first);
        return new StoreNoRoomSnap(host, items, g, age, StoreFullChests.Of(r));
    }
}

// 4-3-2 2 · 재검수 B'6 · 검수 C6: the queue's side — a store step's place taken by its route steps (code kind route), their origin, the plan's line
public sealed partial class AIPlanQueue
{
    // route step → its origin (every route step, also of a stopped plan — plan_dropped reads them); pruned at each replace
    public readonly Dictionary<PlanStep, StoreRouteOrigin> RouteOf = new Dictionary<PlanStep, StoreRouteOrigin>();
    // the origins of this plan whose line waits (the stores of one plan go out as one event line); RouteSource: whose plan
    public readonly List<StoreRouteOrigin> RouteSaid = new List<StoreRouteOrigin>();
    public string RouteSource;

    // the step at index (a marked store, or a route step expanded again) gives its place to steps — Index stays on the first of them
    public bool RouteReplace(int index, IList<PlanStep> steps, StoreRouteOrigin origin)
    {
        if (!Active || steps == null || steps.Count == 0 || origin == null || index < 0 || index >= _steps.Count) return false;
        var old = _steps[index];
        _steps.RemoveAt(index); ByCode.Remove(old); CodeKind.Remove(old); RouteOf.Remove(old);
        _steps.InsertRange(index, steps);
        foreach (var s in steps) { ByCode.Add(s); CodeKind[s] = AIPlanCode.Route; RouteOf[s] = origin; }
        if (index < Index) Index += steps.Count - 1;
        RoutePrune();
        return true;
    }
    // 재검수 B'4: the route steps of one more expansion right after the step at index
    public bool RouteInsertAfter(int index, IList<PlanStep> steps, StoreRouteOrigin origin)
    {
        if (!Active || steps == null || steps.Count == 0 || origin == null) return false;
        InsertBefore(index + 1, steps, AIPlanCode.Route);
        foreach (var s in steps) RouteOf[s] = origin;
        return true;
    }
    public StoreRouteOrigin OriginOf(PlanStep st) => st != null && KindOf(st) == AIPlanCode.Route && RouteOf.TryGetValue(st, out var o) ? o : null;
    // 재검수 B'6: the steps as the upper LLM wrote them — a run of route steps of one origin is its original step (once); others as they are
    public List<PlanStep> RouteBack(IList<PlanStep> l)
    {
        var r = new List<PlanStep>(); StoreRouteOrigin last = null;
        if (l == null) return r;
        foreach (var s in l)
        {
            if (s != null && RouteOf.TryGetValue(s, out var o) && o?.Step != null) { if (!ReferenceEquals(o, last) && !r.Contains(o.Step)) r.Add(o.Step); last = o; continue; }
            last = null; r.Add(s);
        }
        return r;
    }
    public PlanStep RouteOriginStep(PlanStep st) => st != null && RouteOf.TryGetValue(st, out var o) && o?.Step != null ? o.Step : st;
    // st is the last route step of its origin in the plan (no later step of the same origin)
    public bool RouteLast(PlanStep st)
    {
        var o = OriginOf(st); if (o == null) return false;
        for (int i = _steps.IndexOf(st) + 1; i >= 1 && i < _steps.Count; i++) if (RouteOf.TryGetValue(_steps[i], out var x) && ReferenceEquals(x, o) && KindOf(_steps[i]) == AIPlanCode.Route) return false;
        return true;
    }
    // a later step still to be put into role chests (a marked store, or a route step of another origin) — the line waits for it
    public bool RouteLater(PlanStep st)
    {
        int at = _steps.IndexOf(st); var mine = OriginOf(st);
        for (int i = at + 1; at >= 0 && i < _steps.Count; i++)
        {
            var s = _steps[i]; string k = KindOf(s);
            if (k == null && s.StoreRoute) return true;
            if (k == AIPlanCode.Route && !ReferenceEquals(OriginOf(s), mine)) return true;
        }
        return false;
    }
    // 검수 C6: an origin done — its results wait for the plan's one line; flush: the line of every origin waiting (and they are told).
    // 검수 review-k5 F1: a line of another plan is never dropped — it waits until the next flush (the game side flushes before every report)
    public void RouteTell(StoreRouteOrigin o)
    {
        if (o == null || o.Told) return;
        if (o.Source == null) o.Source = Source;
        RouteSource = Source;
        if (!RouteSaid.Contains(o)) RouteSaid.Add(o);
    }
    // 검수 review-k5 F1: the lines told wait only while this very plan runs and a step from the running one on is still to go into role
    // chests (a marked store not expanded yet, a route step of an origin not told) — else they are to be said now (stopped, ended, replaced)
    public bool RouteWaiting()
    {
        if (RouteSaid.Count == 0 || !Active) return false;
        foreach (var o in RouteSaid) if (!o.Told && o.Source != Source) return false;
        for (int i = Math.Max(0, Index); i < _steps.Count; i++)
        {
            var s = _steps[i]; string k = KindOf(s);
            if (k == null && s.StoreRoute && i > Index) return true;
            if (k == AIPlanCode.Route) { var o = OriginOf(s); if (o != null && !o.Told && !RouteSaid.Contains(o)) return true; }
        }
        return false;
    }
    public List<ExpandResult> RouteFlush()
    {
        var l = new List<ExpandResult>();
        foreach (var o in RouteSaid) { if (o.Told) continue; o.Told = true; l.AddRange(o.Results); }
        RouteSaid.Clear();
        return l;
    }
    // review-k5b M3: the world left / the planner reset — the lines told and the route origins go (never into the next session's first report)
    public void RouteForget() { RouteSaid.Clear(); RouteOf.Clear(); RouteSource = null; }
    void RoutePrune()
    {
        var keep = new HashSet<PlanStep>(_steps); if (StoppedAt != null) keep.Add(StoppedAt); if (StoppedRest != null) foreach (var s in StoppedRest) keep.Add(s); if (Held != null) foreach (var s in Held.Steps) keep.Add(s);
        var gone = new List<PlanStep>(); foreach (var k in RouteOf.Keys) if (!keep.Contains(k)) gone.Add(k);
        foreach (var k in gone) RouteOf.Remove(k);
    }
}

// Tracks cumulative chest slot usage and added stackable counts across store assignments within one planning pass.
public sealed class ChestSlotReserve
{
    private readonly Dictionary<string, int> _usedSlots = new Dictionary<string, int>(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _added = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

    public int UsedSlots(string chestKey)
        => !string.IsNullOrEmpty(chestKey) && _usedSlots.TryGetValue(chestKey, out int u) ? u : 0;

    public int AddedItem(string chestKey, string item)
        => !string.IsNullOrEmpty(chestKey) && !string.IsNullOrEmpty(item)
           && _added.TryGetValue(chestKey, out var items) && items.TryGetValue(item, out int n) ? n : 0;

    public bool HasReservation(string chestKey)
        => !string.IsNullOrEmpty(chestKey)
           && ((_usedSlots.TryGetValue(chestKey, out int u) && u > 0)
               || (_added.TryGetValue(chestKey, out var items) && items.Count > 0));

    public void Apply(ShareChestSpot spot, string item)
    {
        if (spot == null || string.IsNullOrEmpty(spot.Key)) return;
        if (spot.Opened)
            spot.Free = Math.Max(0, spot.Free - UsedSlots(spot.Key));
        int add = AddedItem(spot.Key, item);
        if (add > 0)
            spot.HasItem = (int)Math.Min(int.MaxValue, (long)Math.Max(0, spot.HasItem) + add);
    }

    // Records slot consumption for an assignment made against an Apply-adjusted spot; unopened chests remain unknown-room.
    public void Reserve(ShareChestSpot spot, string item, int count, int stack)
    {
        if (spot == null || string.IsNullOrEmpty(spot.Key) || count <= 0) return;
        int s = Math.Max(1, stack);
        if (spot.Opened)
        {
            int has = Math.Max(0, spot.HasItem);
            int onExisting = has > 0 && s > 1 ? (s - has % s) % s : 0;
            int overflow = Math.Max(0, count - onExisting);
            int needSlots = overflow > 0 ? (overflow + s - 1) / s : 0;
            if (needSlots > 0)
                _usedSlots[spot.Key] = UsedSlots(spot.Key) + needSlots;
        }
        if (!string.IsNullOrEmpty(item) && s > 1)
        {
            if (!_added.TryGetValue(spot.Key, out var items))
                _added[spot.Key] = items = new Dictionary<string, int>(StringComparer.Ordinal);
            items[item] = (int)Math.Min(int.MaxValue, (long)(items.TryGetValue(item, out int cur) ? cur : 0) + count);
        }
    }
}
