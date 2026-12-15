// 기지 자원 동기화 K5b N3 (사용자 결정, 2026-11-16, work/2026-11/2026-11-16-basestock-n3고침.md): an LLM store with no where whose item
// holds another member's share (owed for others) goes only into a chest of a shared base — the deposit's own pick (AIShare.DepositChestIn)
// — and never into a chest outside the bases (live-k5b S2b: Grok's 'store CopperBar' went to (-87,55) outside the base, 'the owed stays',
// and the next publish cut Claude's 4 to the bag's 0). No base chest it can reach: the step does not walk and ends at once ('미룸', as
// 상자분류정리 D-S1 does); the items stay in the bag, so the ledger keeps them (CapOwed cuts to the bag only), and the deposit's own path
// puts them in once a base chest is reachable (DepositSteps(true): a new plan's front, before a step leaves the base, the idle work).
// A store of my own only (no owed for others of its item) is as before. Not behind basestock.on: the fault is 공용생활's (3fe2668a).
// The rules are pure; the game side is AIShare.OwedStore.cs and AIPlanner.OwedStore.cs.
//   Pick       the step's turn: as before / into the base chest the deposit picks / held (no walk). A store that failed before is tried
//              again whenever it is asked (the failure memory only orders the base chests: AIShare.DepositChestIn)
//   HeldText   the step's end words (D-S1 DoneText's form: 'not put yet' first, 'no store again needed' last)
using System;
using System.Collections.Generic;
using System.Linq;

public enum OwedStorePick { AsBefore, ToBaseChest, Held, Split }
public enum OwedStoreHeldKind { SingleNoChest = 0, SingleTableFull = 1, SingleRouteFail = 2, ListNoChest = 3, CheckError = 4 }

// Immutable snapshot of why an owed store step was held instead of walking outside shared bases.
public sealed class OwedStoreHeldFact : IEventPayload
{
    private static readonly IReadOnlyList<(string Item, int Held, int Own)> EmptyList = Array.AsReadOnly(new (string, int, int)[0]);

    public OwedStoreHeldKind Kind { get; }
    public string SingleItem { get; }
    public int SingleHeld { get; }
    public int SingleOwn { get; }
    public IReadOnlyList<(string Item, int Held, int Own)> List { get; }
    public ChestTableAge TableAge { get; }
    public StoreFullChests FullAt { get; }
    public OwedTriedChests Tried { get; }

    public OwedStoreHeldFact(
        OwedStoreHeldKind kind,
        string singleItem = "",
        int singleHeld = 0,
        int singleOwn = 0,
        IReadOnlyList<(string Item, int Held, int Own)> list = null,
        ChestTableAge tableAge = null,
        StoreFullChests fullAt = null,
        OwedTriedChests tried = null)
    {
        Kind = kind;
        SingleItem = singleItem ?? "";
        SingleHeld = singleHeld;
        SingleOwn = singleOwn;
        if (list == null || list.Count == 0)
        {
            List = EmptyList;
        }
        else
        {
            var copy = new (string, int, int)[list.Count];
            for (int i = 0; i < list.Count; i++) copy[i] = (list[i].Item ?? "", list[i].Held, list[i].Own);
            List = Array.AsReadOnly(copy);
        }
        TableAge = tableAge ?? ChestTableAge.None;
        FullAt = fullAt ?? StoreFullChests.None;
        Tried = tried ?? OwedTriedChests.None;
    }

    public static readonly OwedStoreHeldFact Error = new OwedStoreHeldFact(OwedStoreHeldKind.CheckError);
}

// One base chest a held store would have tried, as memory knew it then (Known false: not in memory).
public sealed class OwedTriedChest
{
    public int X { get; }
    public int Y { get; }
    public bool Known { get; }
    public bool Opened { get; }
    public long OpenedUnix { get; }
    public int Free { get; }
    public int Has { get; }

    public OwedTriedChest(int x, int y, bool known, bool opened = false, long openedUnix = 0, int free = 0, int has = 0)
    {
        X = x;
        Y = y;
        Known = known;
        Opened = opened;
        OpenedUnix = openedUnix;
        Free = free;
        Has = has;
    }
}

// The base chests a held store would try in the deposit's order: the first ones each found no way (with what memory saw in them
// at NowUnix) and how many more were not measured. None: not asked (no words).
public sealed class OwedTriedChests
{
    private static readonly IReadOnlyList<OwedTriedChest> EmptyChests = Array.AsReadOnly(new OwedTriedChest[0]);
    public static readonly OwedTriedChests None = new OwedTriedChests(false, "", 0, null, 0);

    public bool Asked { get; }
    public string Item { get; }
    public long NowUnix { get; }
    public IReadOnlyList<OwedTriedChest> Chests { get; }
    public int NotMeasured { get; }

    private OwedTriedChests(bool asked, string item, long nowUnix, IList<OwedTriedChest> chests, int notMeasured)
    {
        Asked = asked;
        Item = item ?? "";
        NowUnix = nowUnix;
        if (chests == null || chests.Count == 0) Chests = EmptyChests;
        else
        {
            var copy = new OwedTriedChest[chests.Count];
            for (int i = 0; i < chests.Count; i++) copy[i] = chests[i] ?? new OwedTriedChest(0, 0, false);
            Chests = Array.AsReadOnly(copy);
        }
        NotMeasured = notMeasured;
    }

    public static OwedTriedChests Of(string item, long nowUnix, IList<OwedTriedChest> chests, int notMeasured)
        => new OwedTriedChests(true, item, nowUnix, chests, notMeasured);

    // " — 길을 못 찾은 기지 상자: (2,-12)(빈 칸 있다고 봄, 미룸 5분 전 봄) · …"; none tried: " — 빈 칸 있다고 본 기지 상자 없음"; not asked: ""
    public string Text
    {
        get
        {
            if (!Asked) return "";
            if (Chests.Count == 0) return " — 빈 칸 있다고 본 기지 상자 없음";
            var l = new List<(int x, int y, string seen)>(Chests.Count);
            foreach (var c in Chests)
                l.Add((c.X, c.Y, c.Known ? AIStockWords.SeenWords(c.Opened, c.OpenedUnix, true, c.Free, Item, c.Has, NowUnix, "미룸") : ""));
            return " — " + AIStockWords.OtherChestsWords(l, "길을 못 찾은 기지 상자") + (NotMeasured > 0 ? $" · 그 밖에 길을 재 보지 않은 기지 상자 {NotMeasured}곳" : "");
        }
    }
}

public sealed class OwedStoreFacts
{
    public string Do;         // the step's verb
    public bool CodeStep;     // a step code put in (deposit / tidy / route: a kind) — never this rule
    public string Where;      // the step's where as written
    public string Item;       // the step's item (a known item; "" / null: none named — as before)
    public int Bag;           // what the bag holds of it now
    public int OwedOthers;    // another's share of it in my bag (ShareRegistry.OwedForOthers)
    public bool BaseChest;    // a chest of a shared base the deposit would put it in now (DepositChestIn: known, a way, room as seen)
}

public static class AIOwedStore
{
    public static bool NoWhere(string where) => string.IsNullOrEmpty(where) || where == "null";
    // 검수 하-1: DepositChestIn finds none for no way or no room as last seen — the words fit both
    public const string NoChestWords = "넣을 수 있는 기지 상자(길과 자리가 있는 것)가 없어 들고 있음";
    public const string RouteFailWords = "넣으러 간 기지 상자에 넣지 못했고 지금 그 기지에 다른 상자가 없어 들고 있음 — 길이 열리거나 빈 칸이 생기면 넣을 수 있음";
    // K5: the base's role and spare chests all full by its table (a fact known before a walk): when the table was read before the deferral
    // ("미룸 3분 전"), the chests (StoreFullChests)
    public static string TableFullWords(ChestTableAge tableAge, StoreFullChests fullAt)
    {
        string age = tableAge?.Text ?? "";
        return $"기지 상자 모두 빈 칸 없다고 봄(상자 표{(age == "" ? "" : $"는 미룸 {age} 읽음")}){fullAt?.Text ?? ""} — 빈 칸이 생기거나 상자를 더 놓으면 넣을 수 있음, 들고 있음";
    }
    // 검수 하-4: the check failed after another's share was known — held, never the old path (it may be a chest outside the bases)
    public const string FailedText = "아직 안 넣음 — 남의 몫이 든 보관을 판단하다 오류가 나서 들고 있음, 기지 상자에 닿으면 넣음 — 이미 미뤄 둠, 다시 store를 부르지 않아도 됨";

    public static string FormatHeldFact(OwedStoreHeldFact f)
    {
        if (f == null || f.Kind == OwedStoreHeldKind.CheckError) return FailedText;
        switch (f.Kind)
        {
            case OwedStoreHeldKind.ListNoChest:
            {
                var list = new List<(string item, int held, int own)>(f.List.Count);
                for (int i = 0; i < f.List.Count; i++) list.Add((f.List[i].Item, f.List[i].Held, f.List[i].Own));
                return HeldText(list);
            }
            case OwedStoreHeldKind.SingleTableFull:
                return HeldText(f.SingleItem, f.SingleHeld, f.SingleOwn, TableFullWords(f.TableAge, f.FullAt));
            case OwedStoreHeldKind.SingleRouteFail:
                return HeldText(f.SingleItem, f.SingleHeld, f.SingleOwn, RouteFailWords);
            case OwedStoreHeldKind.SingleNoChest:
            default:
                return HeldText(f.SingleItem, f.SingleHeld, f.SingleOwn, NoChestWords + f.Tried.Text);
        }
    }

    // 검수 중-2: the start gate's turn (the plan's gate and Apply's step 1): AsBefore → the step starts as it is (false; nothing else — a
    // store with no another's share is never held); ToBaseChest → route, starts; Split → split, starts (its first step); Held → held (true)
    public static bool Gate(OwedStorePick pick, Action route, Action split, Action held)
    {
        if (pick == OwedStorePick.AsBefore) return false;
        if (pick == OwedStorePick.ToBaseChest) { route?.Invoke(); return false; }
        if (pick == OwedStorePick.Split) { split?.Invoke(); return false; }
        held?.Invoke();
        return true;
    }
    // 검수 중-2 E4: the split's steps sent into a base chest (their ends watched) — the first is the original step's object (inPlace)
    public static List<(PlanStep step, string item)> RoutedOf(OwedSplit s, PlanStep inPlace)
    {
        var l = new List<(PlanStep step, string item)>();
        if (s == null) return l;
        for (int i = 0; i < s.Steps.Count; i++)
            if (s.Steps[i].Where != null) l.Add((i == 0 && inPlace != null ? inPlace : s.Steps[i], s.Steps[i].Item));
        return l;
    }

    public static OwedStorePick Pick(OwedStoreFacts f)
    {
        if (f == null || f.Do != "store" || f.CodeStep || !NoWhere(f.Where)) return OwedStorePick.AsBefore;
        if (string.IsNullOrEmpty(f.Item) || f.Item == "null" || f.Item == "none" || f.Bag <= 0 || f.OwedOthers <= 0) return OwedStorePick.AsBefore;
        return f.BaseChest ? OwedStorePick.ToBaseChest : OwedStorePick.Held;
    }

    // what the deposit will put later (DepositSteps: every owed entry of the item, no more than the bag) and what of the step is mine and
    // stays in the bag (the step's amount — count, keep, else the whole bag — less that)
    public static int HeldCount(int owedAll, int bag) => Math.Min(Math.Max(0, owedAll), Math.Max(0, bag));
    public static int OwnLeft(int count, int keep, int bag, int held)
    {
        int put = Math.Max(0, bag);
        if (count > 0) put = Math.Min(put, count);
        if (keep >= 0) put = Math.Min(put, Math.Max(0, bag - keep));
        return Math.Max(0, put - Math.Max(0, held));
    }

    // why: what kept it in the bag (default: no base chest with a way and room as seen)
    public static string HeldText(string item, int held, int own, string why = NoChestWords)
        => $"아직 안 넣음 — {(string.IsNullOrEmpty(why) ? NoChestWords : why)}, 닿으면 넣음: {item} {held}(가방의 남의 몫)"
           + (own > 0 ? $", 내 몫 {own}은 가방에 둠" : "") + " — 이미 미뤄 둠, 다시 store를 부르지 않아도 됨";

    // HEAD 결정 1 (2026-11-16): a store naming no item (the bag's storables) with another's share among them is split per item — an item
    // with no owed for others: 'store <item>' (the old path); one with: its owed count into the base chest the deposit picks
    // ('store <item> <n> chest:x,y') and the rest of it 'store <item>' (the old path; its own gate sees no owed then), or, no base chest,
    // held — nothing of it stored now, my part of it stays in the bag too (N3-mixed). null: not this case (no owed item: as before)
    public static OwedSplit Split(string d, bool codeStep, string where, string item, int slot, IList<OwedBagItem> bag)
    {
        if (d != "store" || codeStep || !NoWhere(where) || !(string.IsNullOrEmpty(item) || item == "null" || item == "none") || slot >= 0 || bag == null) return null;
        if (!bag.Any(b => b != null && b.Bag > 0 && b.OwedOthers > 0)) return null;
        var r = new OwedSplit();
        foreach (var b in bag)
        {
            if (b == null || b.Bag <= 0 || string.IsNullOrEmpty(b.Item)) continue;
            if (b.OwedOthers <= 0) { r.Steps.Add(new PlanStep("store", b.Item, 0)); continue; }
            int held = HeldCount(b.OwedAll, b.Bag);
            if (!string.IsNullOrEmpty(b.BaseChest))
            {
                r.Steps.Add(new PlanStep("store", b.Item, held, b.BaseChest) { WhereByCode = true }); r.Routed.Add(b.Item);
                if (b.Bag > held) r.Steps.Add(new PlanStep("store", b.Item, 0));
                continue;
            }
            r.Held.Add((b.Item, held, Math.Max(0, b.Bag - held)));
        }
        return r;
    }

    // HEAD 결정 2: the host's '/ai goal 보관' naming no item with another's share among the bag — one goal cannot be split, so it does not
    // start (the host is told how: item by item; the held ones' words as well)
    public static string HostSplitText(OwedSplit s)
    {
        if (s == null) return "";
        var owed = new List<string>(s.Routed);
        foreach (var h in s.Held) owed.Add(h.item);
        string held = HeldText(s.Held);
        return $"가방 전체 보관은 시작 안 함 — 남의 몫이 든 품목({string.Join(", ", owed)})은 기지 상자에만 넣어야 해서 한 목표로 나눌 수 없음, '/ai goal 보관 <품목>'으로 하나씩" + (held == "" ? "" : "; " + held);
    }

    public static string HeldText(IList<(string item, int held, int own)> l)
    {
        if (l == null || l.Count == 0) return "";
        var parts = l.Select(x => $"{x.item} {x.held}(가방의 남의 몫){(x.own > 0 ? $", 내 몫 {x.own}은 가방에 둠" : "")}");
        return $"아직 안 넣음 — {NoChestWords}, 닿으면 넣음: {string.Join("; ", parts)} — 이미 미뤄 둠, 다시 store를 부르지 않아도 됨";
    }
}

// 검수 중-2 E5: the routed steps' watch per member (the game keeps one: AIShare.OwedStore.cs), and the host's store set into a base chest
// (its item and where: the blocked words of that goal say it as this rule's store)
public sealed class OwedStoreBook
{
    private readonly Dictionary<string, (string item, string where)> _host = new Dictionary<string, (string item, string where)>(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(PlanStep step, string item)>> _routed = new Dictionary<string, List<(PlanStep step, string item)>>(StringComparer.Ordinal);
    public const int RoutedMax = 32;
    public void Routed(string member, PlanStep st, string item)
    {
        if (st == null) return;
        string m = member ?? "";
        if (!_routed.TryGetValue(m, out var l)) _routed[m] = l = new List<(PlanStep step, string item)>();
        l.RemoveAll(x => ReferenceEquals(x.step, st)); l.Add((st, item ?? ""));
        if (l.Count > RoutedMax) l.RemoveAt(0);
    }
    // a step ended: its watch ends (the item of the routed step, null: not routed)
    public string Ended(string member, PlanStep cur)
    {
        if (cur == null || !_routed.TryGetValue(member ?? "", out var l)) return null;
        int i = l.FindIndex(x => ReferenceEquals(x.step, cur)); if (i < 0) return null;
        var r = l[i]; l.RemoveAt(i);
        return r.item;
    }
    // merge-bs: watched (sent to a base chest, not ended yet)
    public bool IsRouted(string member, PlanStep st) => st != null && _routed.TryGetValue(member ?? "", out var l) && l.Exists(x => ReferenceEquals(x.step, st));
    // the host's store set into a base chest (OwedHostStore), and whether a goal of that item and where is it (a store naming that chest
    // itself reads the same — taken as this rule's)
    public void HostRouted(string member, string item, string where) => _host[member ?? ""] = (item ?? "", where ?? "");
    public bool IsHostRouted(string member, string item, string where) => _host.TryGetValue(member ?? "", out var h) && h.item == (item ?? "") && h.where == (where ?? "");
}

public sealed class OwedBagItem
{
    public string Item; public int Bag, OwedOthers, OwedAll;   // the bag's storable count of it; the ledger's another's share / every owed entry
    public string BaseChest;   // the deposit's base chest key for it (chest:x,y), null: none reachable (asked only when OwedOthers > 0)
}
public sealed class OwedSplit
{
    public readonly List<PlanStep> Steps = new List<PlanStep>();   // in the bag's order; the first takes the original step's place
    public readonly List<string> Routed = new List<string>();      // the items sent into a base chest (their ends watched)
    public readonly List<(string item, int held, int own)> Held = new List<(string item, int held, int own)>();
}

// HEAD 결정 1: the split's steps after the original step are the LLM's own (no code kind: each meets the start gates as an LLM step)
public sealed partial class AIPlanQueue
{
    public void InsertAfterAsOwn(PlanStep st, IList<PlanStep> steps)
    {
        int i = _steps.IndexOf(st);
        if (!Active || i < 0 || steps == null || steps.Count == 0) return;
        _steps.InsertRange(i + 1, steps);
        if (i + 1 <= Index) Index += steps.Count;
    }
}
