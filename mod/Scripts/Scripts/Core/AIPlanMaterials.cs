// AIPlanMaterials — P1 (a plan walked once on a virtual bag) and P2 (preparation steps put in) (실행층 정비 ① 설계 5-1 · 5-2,
// 커밋 5). Unity-free (core-tests P1). Facts for the upper LLM and the preparation the user decided (decision 2): a plan that
// cannot be filled is taken all the same (사용자 결정 11-12) — nothing here refuses, cuts or rewrites the answer's steps; P2
// only puts preparation steps in (take, smelt put + take) before the step that lacks. A take step they fill keeps its words and
// moves only the rest of its count (PlanStep.Covered; nothing left: passed over).
//
// Two values per item (goalcount, AIGoalCount.Have, 개정 2·3): the material count (the whole bag buffer + the chests beside
// the step's station: Have.Material = AICraft.MaterialCount's range) and the completion total of a total step (Have.Total:
// the bag without worn gear, broken things and the cursor slot; chests only with goalcount-chests.on — not yet).
// The walk (5-1 걷는 법): gather +NeedToAdd (total) or +count (more); craft N calls of the real recipe (estimated without the
// station), the bag first then the station's chests; smelt put −material (bag, then the station's chests), +count in the
// station; smelt take moves the station's share to the bag; take moves from a chest; recover_grave adds the grave's list;
// give / drop / place −count from the bag only; store −count / all / down to keep. Never below 0: a short step does what it can
// (its direct shortage); what a later step lacks because an earlier one made less is a chained shortage, not summed again.
// 공용생활 (share-design-craft-review R3 · R4 · R7 · R8, design.md 10절 1~4): the walk is the one count of what a plan draws
// from shared stock — every draw from the chests beside a station, a station's share or a chest is recorded per step
// (PlanWalkResult.ShareWalk: AIShare derives the claims from it, its LaterDraw is 'my later steps' share', R4), and an item
// another member holds (PlanWorld.ShareHeld) is drawn no further than the walk's budget (PlanWorld.Share, copied per walk:
// what I may use there now — chests, Now — or with what is still coming — a station take, Station). What this plan's own put
// added to a station is mine: taken first, outside the budget, recorded planAdded. The bag less what I owe others (Owed).
// Without a budget (no share, or no other member holds the item) every count is as before.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class PlanCraftCost { public List<(string item, int amount)> Costs = new List<(string, int)>(); public int OutPerCall = 1; public bool Estimated; }
public sealed class PlanSmeltCost { public string Station = "", Input = ""; public int Per = 1; public float Seconds; }
// K3 실기 결함 2 (k3n-noore t=1178.4): the real recipe of an item at a named station as last read there (AICraft.StepRecipe with the station
// in view). Away from it (27 tiles off after a K3 trip, the anvil out of view) the walk read only an estimate (레시피 추정) and P2 / C5 fill
// no estimated row (Fill: !d.Estimated), so the blocked craft found 'no way to fill' with the ore in the bag and the furnace known. A
// station's recipe does not change: the one read there stands for it (until the character's state is reset). Named stations only.
public sealed class PlanRecipeSeen
{
    public const int Max = 256;
    readonly Dictionary<string, PlanCraftCost> _seen = new Dictionary<string, PlanCraftCost>(StringComparer.Ordinal);
    public int Count => _seen.Count;
    static bool Named(string where) => !string.IsNullOrEmpty(where) && where.StartsWith("station:", StringComparison.Ordinal);
    static PlanCraftCost Copy(PlanCraftCost c) { var r = new PlanCraftCost { OutPerCall = c.OutPerCall }; r.Costs.AddRange(c.Costs); return r; }
    // a recipe read for real at where (an estimate, an empty one or no named station: nothing kept)
    public void Note(string item, string where, PlanCraftCost read)
    {
        if (read == null || read.Estimated || read.Costs.Count == 0 || string.IsNullOrEmpty(item) || !Named(where)) return;
        string k = item + "|" + where;
        if (_seen.Count >= Max && !_seen.ContainsKey(k)) _seen.Clear();
        _seen[k] = Copy(read);
    }
    // the recipe last read there (a copy, not estimated), or null
    public PlanCraftCost Recall(string item, string where) => !string.IsNullOrEmpty(item) && Named(where) && _seen.TryGetValue(item + "|" + where, out var c) ? Copy(c) : null;
    public void Clear() => _seen.Clear();
}
public sealed class PlanChest { public string Key = ""; public int X, Y; public bool Active = true; public Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal); }
// the draw source of the part of the chests beside a station that is no shared place (impl-5-share-review S1): recorded with no
// place (StepTake counts it; AIShare.InSharedPlace makes no claim of it)
public static class PlanDrawSource { public const string Outside = "outside"; }

// What the world holds for one walk (the brain fills it; tests build it by hand).
public sealed class PlanWorld
{
    public Dictionary<string, int> BagMaterial = new Dictionary<string, int>(StringComparer.Ordinal);   // Have(...).Material without chests: the whole bag buffer
    public Dictionary<string, int> BagTotal = new Dictionary<string, int>(StringComparer.Ordinal);      // Have(...).Total: the completion total
    public Dictionary<string, int> NearStation = new Dictionary<string, int>(StringComparer.Ordinal);   // "station|item": the chests beside that station (the button's)
    public List<PlanChest> Chests = new List<PlanChest>();                                              // known chests (memory of opened ones), for take and P2
    public HashSet<string> Unseen = new HashSet<string>(StringComparer.Ordinal);                         // "x,y": known chests no one read inside
    public Dictionary<string, int> StationShare = new Dictionary<string, int>(StringComparer.Ordinal);  // "station|output": out now + still to come
    public Dictionary<string, float> StationLeft = new Dictionary<string, float>(StringComparer.Ordinal); // "station|output": seconds until all out
    public Func<string, string, PlanCraftCost> Craft = (item, where) => null;      // the recipe (null: unknown)
    public Func<string, string, PlanSmeltCost> Smelt = (output, where) => null;    // the smelt recipe at that station (where null: the nearest known station that makes it)
    public Func<string, Dictionary<string, int>> Grave = where => null;           // recover_grave: the grave's lost list
    public Func<string, bool> Host = _ => false;                                    // count_is default (true: a host /ai goal's default more) — plan steps are the upper LLM's
    public float ChestRange = 10f;                                                  // AICraft.CraftChestRange
    // 공용생활 (R7 · R3): what I may draw of shared stock (null: no limit, as before), the items another member holds (only
    // those are limited), and what of my bag is owed to others (left out of the bag)
    public ShareBudget Share;
    public Func<string, bool> ShareHeld = _ => false;
    public Dictionary<string, int> Owed = new Dictionary<string, int>(StringComparer.Ordinal);
    // impl-5-share-review S1 (공용 커밋 7: AIShare.NearShared · InSharedPlace): the shares are only in the shared base's board-known
    // places. NearShared(item, station, near): how many of the near units beside that station lie in such chests (null: all of
    // them, as before); SharedPlace("chest:x,y" | station key): a shared place (null: every place). The rest is always usable.
    public Func<string, string, int, int> NearShared;
    public Func<string, bool> SharedPlace;
    // 실기 craftbase-1 s7 (chest:-32,30 'no route'): a chest the executor knows a way to (null: every chest) — P2 / C5 put a take
    // only from such a chest; one with the item and no way is said (PlanFillResult.NoRoute)
    public Func<PlanChest, bool> ChestRoute;
    // Returns true for steps inserted by code (null means all steps are user/upper-origin).
    public Func<PlanStep, bool> ByCode;
    // the chests a take with that where takes from, as the executor picks them (AIInventory.ChestWhere over the report's chest stock):
    // (where, item) → is this chest one of them (null: every known chest, as before); TakeLabel: the scope's name for the words
    // (null: "아는 상자"). A take naming one chest uses only that chest.
    public Func<string, string, Func<PlanChest, bool>> TakeIn;
    public Func<string, string> TakeLabel;
    // (store where, take where, item) → a store with that where puts the item only into chests a take with that where takes from, so
    // an earlier store step of the plan supplies a later take. Both wheres come as the executor reads them (a chest named in the places
    // form "chest:<ID>@x,y" as "chest:x,y", AIInventoryRules.ChestWhere). null: no store supplies a take
    public Func<string, string, string, bool> StoreFeeds;
    // the sum part of the base a station belongs to (station key, item) → "본 기지 상자 합 CopperOre 22" when that base's chests hold
    // more of item than the chests beside the station (null / "": no such words)
    public Func<string, string, string> StationBaseSum;
    // (place where, item) → how many of item a place there picks up from the ground when the bag has none (AIPlaceGoal.GoDrop), and the
    // base they lie in (a place name for the walk: what one step picks up is not there for the next)
    public Func<string, string, (string place, int count)> Ground = (where, item) => ("", 0);
    // Optional craft far-chest hooks (null preserves legacy behavior in unit tests):
    // CraftAnchorTile resolves (item, where) to the craft tile when where omits coordinates (null or "hand");
    // CraftIsHand reports whether (item, where) crafts by hand (moves away from initial 10-tile chests when walking to a far chest);
    // CraftChestAllowed restricts far chests to the craft's own base; CraftBagFits checks carried + main-bag output room for totalOutput.
    public Func<string, string, (int x, int y)?> CraftAnchorTile;
    public Func<string, string, bool> CraftIsHand;
    public Func<PlanStep, PlanChest, bool> CraftChestAllowed;
    public Func<PlanStep, IReadOnlyList<(string item, int count)>, int, bool> CraftBagFits;
}

public sealed class PlanShortRow
{
    public int Step; public string StepText = "", Item = "";
    public int Need, Have, Missing;
    public string HaveText = "";
    public bool Chained; public int FromStep = -1;
    public string More = "";       // a more step: "이 단계에서 더 만들 수 n — 가방에 이미 m"
    public bool Estimated;         // the craft's recipe is an estimate (station out of view): said, never filled by P2 (검수 반영 15)

    public static PlanShortRow CopyOf(PlanShortRow src)
    {
        if (src == null) return null;
        return new PlanShortRow
        {
            Step = src.Step,
            StepText = src.StepText ?? "",
            Item = src.Item ?? "",
            Need = src.Need,
            Have = src.Have,
            Missing = src.Missing,
            HaveText = src.HaveText ?? "",
            Chained = src.Chained,
            FromStep = src.FromStep,
            More = src.More ?? "",
            Estimated = src.Estimated,
        };
    }
}

public sealed class PlanShortFacts
{
    private static readonly IReadOnlyList<PlanShortRow> EmptyRows = Array.AsReadOnly(new PlanShortRow[0]);
    private static readonly IReadOnlyList<(string Item, int Missing)> EmptyItems = Array.AsReadOnly(new (string, int)[0]);
    private static readonly IReadOnlyList<(string Item, string Note)> EmptyNotes = Array.AsReadOnly(new (string, string)[0]);
    private static readonly IReadOnlyList<int> EmptyInts = Array.AsReadOnly(new int[0]);

    public IReadOnlyList<PlanShortRow> Direct { get; }
    public IReadOnlyList<(string Item, int Missing)> DirectByItem { get; }
    public IReadOnlyList<PlanShortRow> Chained { get; }
    public IReadOnlyList<(string Item, string Note)> SmeltNotes { get; }
    public IReadOnlyList<int> NotAllButEnough { get; }
    public bool HasShort => Direct.Count > 0 || Chained.Count > 0;

    public PlanShortFacts(
        IReadOnlyList<PlanShortRow> direct,
        IReadOnlyList<(string Item, int Missing)> directByItem,
        IReadOnlyList<PlanShortRow> chained,
        IReadOnlyList<(string Item, string Note)> smeltNotes,
        IReadOnlyList<int> notAllButEnough)
    {
        Direct = CopyRows(direct);
        DirectByItem = CopyPairs(directByItem);
        Chained = CopyRows(chained);
        SmeltNotes = CopyNotes(smeltNotes);
        NotAllButEnough = CopyInts(notAllButEnough);
    }

    public static PlanShortFacts FromWalk(PlanWalkResult walk)
    {
        if (walk == null || !walk.Short) return null;
        var byItem = new List<(string, int)>(walk.DirectByItem.Count);
        foreach (var kv in walk.DirectByItem) byItem.Add((kv.Key ?? "", kv.Value));
        var smeltNotes = new List<(string, string)>(walk.SmeltNote.Count);
        foreach (var kv in walk.SmeltNote) smeltNotes.Add((kv.Key ?? "", kv.Value ?? ""));
        return new PlanShortFacts(walk.Direct, byItem, walk.Chained, smeltNotes, walk.NotAllButEnough);
    }

    public static PlanShortFacts CopyOf(PlanShortFacts src)
        => src == null ? null : new PlanShortFacts(src.Direct, src.DirectByItem, src.Chained, src.SmeltNotes, src.NotAllButEnough);

    private static IReadOnlyList<PlanShortRow> CopyRows(IReadOnlyList<PlanShortRow> src)
    {
        if (src == null || src.Count == 0) return EmptyRows;
        var list = new List<PlanShortRow>(src.Count);
        for (int i = 0; i < src.Count; i++)
            if (src[i] != null) list.Add(PlanShortRow.CopyOf(src[i]));
        return list.Count == 0 ? EmptyRows : Array.AsReadOnly(list.ToArray());
    }

    private static IReadOnlyList<(string Item, int Missing)> CopyPairs(IReadOnlyList<(string Item, int Missing)> src)
    {
        if (src == null || src.Count == 0) return EmptyItems;
        var arr = new (string, int)[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = (src[i].Item ?? "", src[i].Missing);
        return Array.AsReadOnly(arr);
    }

    private static IReadOnlyList<(string Item, string Note)> CopyNotes(IReadOnlyList<(string Item, string Note)> src)
    {
        if (src == null || src.Count == 0) return EmptyNotes;
        var arr = new (string, string)[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = (src[i].Item ?? "", src[i].Note ?? "");
        return Array.AsReadOnly(arr);
    }

    private static IReadOnlyList<int> CopyInts(IReadOnlyList<int> src)
    {
        if (src == null || src.Count == 0) return EmptyInts;
        var arr = new int[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = src[i];
        return Array.AsReadOnly(arr);
    }
}

public sealed class PlanWalkResult
{
    public readonly List<PlanShortRow> Direct = new List<PlanShortRow>(), Chained = new List<PlanShortRow>();
    public readonly SortedDictionary<string, int> DirectByItem = new SortedDictionary<string, int>(StringComparer.Ordinal);
    public readonly List<int> NotAllButEnough = new List<int>();   // a short step whose shortage does not reach a later step
    public readonly SortedDictionary<string, string> SmeltNote = new SortedDictionary<string, string>(StringComparer.Ordinal);  // short smelt outputs: "제련 가능 n(광석 m, …)"
    public int FirstShort = -1;
    public bool Short => Direct.Count > 0 || Chained.Count > 0;
    // 공용생활 (R7 · R8 · R4): the draws from shared stock per step (plan step numbers), what the walked steps take from the bag
    // (LaterBagUse) and the items a step of unknown cost may use; the budget left after the walk (Fill fills from it)
    public readonly ShareWalk ShareWalk = new ShareWalk();
    public ShareBudget ShareLeft;
    // impl-5-share-review S2 (C): each station's share ("station|output") left after the walked steps' own takes — what P2 may still take
    public readonly Dictionary<string, int> StationRest = new Dictionary<string, int>(StringComparer.Ordinal);
    // Remaining chest stock after walked takes, per-step craft bag stock, and uncommitted shared near-chest draws for short craft calls.
    public List<PlanChest> ChestRest = new List<PlanChest>();
    public readonly Dictionary<(int step, string item), int> CraftBagAtStep = new Dictionary<(int, string), int>();
    public readonly Dictionary<(int step, string item), int> CraftUncommittedNear = new Dictionary<(int, string), int>();
}

public enum PlanInsertWhyKind { InStation = 1, Smelt = 2, Chest = 3 }

/// <summary>One ground of a P2 insert: what a station still holds and its seconds until all out (InStation), the material and
/// station of a smelt and its seconds (Smelt), or the chest a take draws from (Chest), each with its count.</summary>
public sealed class PlanInsertWhyPart
{
    public PlanInsertWhyKind Kind { get; }
    public int Count { get; }
    public float Seconds { get; }
    public string Item { get; }     // Smelt: the material
    public string Place { get; }    // Smelt: the station; Chest: the chest key

    PlanInsertWhyPart(PlanInsertWhyKind kind, int count, float seconds, string item, string place)
    {
        Kind = kind; Count = count; Seconds = seconds; Item = item ?? ""; Place = place ?? "";
    }

    public static PlanInsertWhyPart InStation(int count, float leftSeconds) => new PlanInsertWhyPart(PlanInsertWhyKind.InStation, count, leftSeconds, "", "");
    public static PlanInsertWhyPart Smelt(string input, int count, string station, float seconds) => new PlanInsertWhyPart(PlanInsertWhyKind.Smelt, count, seconds, input, station);
    public static PlanInsertWhyPart Chest(string chestKey, int count) => new PlanInsertWhyPart(PlanInsertWhyKind.Chest, count, 0f, "", chestKey);

    public string Text
    {
        get
        {
            switch (Kind)
            {
                case PlanInsertWhyKind.InStation: return $"시설 안 {Count}개{(Seconds > 0f ? $", 약 {Seconds:F0}초 뒤 다 나옴" : "")}";
                case PlanInsertWhyKind.Smelt: return $"{Item} {Count}개로, {Place}, 굽는 데 약 {Seconds:F0}초";
                default: return $"상자 chest:{Place}에서 {Count}개";
            }
        }
    }
}

/// <summary>The grounds of one P2 insert in the order found.</summary>
public sealed class PlanInsertWhy
{
    public static readonly PlanInsertWhy Empty = new PlanInsertWhy(null);
    public IReadOnlyList<PlanInsertWhyPart> Parts { get; }
    public bool IsEmpty => Parts.Count == 0;

    public PlanInsertWhy(IReadOnlyList<PlanInsertWhyPart> parts) { Parts = EventLists.Of(parts, null); }

    public string Text
    {
        get
        {
            var l = new List<string>(Parts.Count);
            foreach (var p in Parts) if (p != null) l.Add(p.Text);
            return string.Join("; ", l);
        }
    }
}

/// <summary>A chest that has the item and no known way: its tile, the item and how many it holds.</summary>
public sealed class PlanNoWayChest
{
    public int X { get; }
    public int Y { get; }
    public string Item { get; }
    public int Count { get; }

    public PlanNoWayChest(int x, int y, string item, int count) { X = x; Y = y; Item = item ?? ""; Count = count; }

    // "가는 길 없는 상자 (31,16)에 CopperBar 5"
    public string Text => $"{AIStockScope.NoWayMark} ({X},{Y})에 {Item} {Count}";

    public static string Join(IReadOnlyList<PlanNoWayChest> l)
    {
        var parts = new List<string>(l?.Count ?? 0);
        if (l != null) foreach (var c in l) parts.Add(c?.Text ?? "");
        return string.Join("; ", parts);
    }
}

public sealed class PlanFillResult
{
    public PlanWalkResult Before, After;
    public readonly List<(PlanStep before, List<PlanStep> steps, PlanInsertWhy why)> Inserts = new List<(PlanStep, List<PlanStep>, PlanInsertWhy)>();
    public List<PlanStep> Steps;                                   // the plan with the inserted steps (the answer's own objects kept)
    public readonly HashSet<string> ShortRaw = new HashSet<string>(StringComparer.Ordinal);   // raw materials it lacks (the idle work's ore first)
    public readonly List<PlanNoWayChest> NoRoute = new List<PlanNoWayChest>();   // 실기 craftbase-1 s7: a chest with the item and no known way (no take put in)
    // a take step the inserts fill: how many of its count the steps put in front of it bring (by the plan step, PlanStep.Origin)
    public readonly Dictionary<PlanStep, int> Covered = new Dictionary<PlanStep, int>();
    public bool Inserted => Inserts.Count > 0;
    // the inserts in front of before were put into the plan: its plan step moves only the rest of its count (PlanStep.Covered). A running
    // take walked as its rest (a copy, AIPlanShare.Remaining) is put down for them and starts again: what it moved is in the bag, counted too
    public void Cover(PlanStep before)
    {
        if (before == null || !Covered.TryGetValue(before.Origin, out int n)) return;
        var st = before.Origin;
        int moved = !ReferenceEquals(before, st) && st.Do == "take" ? Math.Max(0, st.Count - before.Count) : 0;
        st.Covered += n + moved;
    }
}

public static class AIPlanMaterials
{
    public const int MaxInserts = 6;
    sealed class Stored { public string item, where; public int left; }
    // a where as the executor reads it: a chest named in the places form "chest:<ID>@x,y" is "chest:x,y" (AIInventoryRules.ChestWhere)
    static string ExecutorWhere(string where) => !string.IsNullOrEmpty(where) && where.StartsWith("chest:", StringComparison.Ordinal) ? AIInventoryRules.ChestWhere(where) : where;
    static string Key(string a, string b) => (a ?? "") + "|" + (b ?? "");
    static int Get(Dictionary<string, int> d, string k) => d != null && k != null && d.TryGetValue(k, out int n) ? n : 0;
    static void Add(Dictionary<string, int> d, string k, int n) { if (k == null) return; d[k] = Math.Max(0, Get(d, k) + n); }
    public static bool StationTile(string where, out int x, out int y)
    {
        x = y = 0;
        if (string.IsNullOrEmpty(where)) return false;
        int at = where.IndexOf('@'); if (at < 0) return false;
        var p = where.Substring(at + 1).Split(',');
        return p.Length == 2 && int.TryParse(p[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out x) && int.TryParse(p[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out y);
    }
    public static string CraftNearWhere(string where, int? anchorX, int? anchorY)
    {
        if (StationTile(where, out _, out _)) return where;
        if (anchorX.HasValue && anchorY.HasValue) return $"tile:{anchorX.Value},{anchorY.Value}";
        return where ?? "";
    }
    static bool Far(PlanChest c, PlanStep at, string station, PlanWorld w)
    {
        int x, y;
        if (!StationTile(station, out x, out y))
        {
            var anchor = at != null && at.Do == "craft" && w.CraftAnchorTile != null ? w.CraftAnchorTile(at.Item, at.Where) : null;
            if (!anchor.HasValue) return true;
            x = anchor.Value.x; y = anchor.Value.y;
        }
        return Math.Sqrt((c.X - x) * (double)(c.X - x) + (c.Y - y) * (double)(c.Y - y)) > w.ChestRange;
    }
    static bool IsTotal(PlanStep s, PlanWorld w) => AIGoalCount.Resolve(s.CountIs, w.Host(s.Do)) == AIGoalCount.Total;

    // ---- P1: the walk. stepBase: the plan step number of steps[0] (the share walk walks the plan from the running step);
    // covered: what Fill's inserts bring of a take step's count beyond the step's own Covered (Fill's rounds)
    public static PlanWalkResult Walk(IList<PlanStep> steps, PlanWorld w, int stepBase = 0, IReadOnlyDictionary<PlanStep, int> covered = null)
    {
        var res = new PlanWalkResult();
        var bag = new Dictionary<string, int>(w.BagMaterial, StringComparer.Ordinal);
        var off = new Dictionary<string, int>(StringComparer.Ordinal);   // worn gear, broken, cursor: in the buffer, not in the total
        foreach (var kv in w.BagMaterial) off[kv.Key] = Math.Max(0, kv.Value - Get(w.BagTotal, kv.Key));
        if (w.Owed != null) foreach (var kv in w.Owed) if (kv.Value > 0 && bag.ContainsKey(kv.Key)) bag[kv.Key] = Math.Max(0, bag[kv.Key] - kv.Value);   // 공용생활 R3 3: what I owe is not mine to use
        var near = new Dictionary<string, int>(w.NearStation, StringComparer.Ordinal);
        var share = new Dictionary<string, int>(w.StationShare, StringComparer.Ordinal);
        var added = new Dictionary<string, int>(StringComparer.Ordinal);   // 공용생활 R7: what this plan's own puts added to a station (mine, outside the budget)
        var budget = w.Share?.Copy(); res.ShareLeft = budget;
        var sw = res.ShareWalk;
        bool Held(string it) => budget != null && it != null && w.ShareHeld != null && w.ShareHeld(it);
        bool Shared(string place) => w.SharedPlace == null || place != null && w.SharedPlace(place);
        // K1: a station take is bounded by that station's pocket too (station: the station key; null for chests)
        int Avail(string it, int n, ShareSource from, string station = null) => Held(it) ? Math.Min(Math.Max(0, n), station != null ? budget.Left(it, from, station) : budget.Left(it, from)) : Math.Max(0, n);
        void Drew(int i, string it, int n, string src, string where, ShareSource from, bool planAdded = false, bool limited = true, string station = null)
        { if (n <= 0) return; if (!planAdded && limited && Held(it)) { if (station != null) budget.Take(it, n, from, station); else budget.Take(it, n, from); } sw.Add(stepBase + i, it, n, src, where, planAdded); }
        // S1: the chests beside a station — the part outside the shared places (NearShared) is always usable and used first
        var nearOut = new Dictionary<string, int>(StringComparer.Ordinal);
        int OutNear(string where, string it)
        {
            string k = Key(where, it); int n = Get(near, k);
            if (!nearOut.TryGetValue(k, out int o)) { o = w.NearShared == null || n <= 0 ? 0 : Math.Max(0, n - Math.Min(n, Math.Max(0, w.NearShared(it, where, n)))); nearOut[k] = o; }
            return Math.Min(o, n);
        }
        int NearAvail(string where, string it) { int n = Get(near, Key(where, it)), o = OutNear(where, it); return o + Avail(it, n - o, ShareSource.Near); }   // the button's draw: the Near pocket
        int NearDraw(int i, string where, string it, int want)
        {
            int o = OutNear(where, it); int t = TakeNear(where, it, want); if (t <= 0) return 0;
            int fromOut = Math.Min(t, o); nearOut[Key(where, it)] = o - fromOut;
            Drew(i, it, fromOut, PlanDrawSource.Outside, "", ShareSource.Now, limited: false);
            Drew(i, it, t - fromOut, ShareDraw.Near, where ?? "", ShareSource.Near);
            return t;
        }
        void BagUse(string it, int n) { if (n > 0 && it != null) sw.LaterBagUse[it] = AIShareRules.SatAdd(sw.LaterBagUse.TryGetValue(it, out int u) ? u : 0, n); }
        string HeldText(string it, int raw, int avail) => raw > avail ? $"(그중 남의 계획 몫 {raw - avail})" : "";
        var chests = new List<PlanChest>();
        var picked = new Dictionary<string, int>(StringComparer.Ordinal);   // what its place steps pick up from the ground so far (w.Ground)
        var stored = new List<Stored>();   // what the plan's store steps put away so far, still there for a later take
        bool StoreFeeds(string storeWhere, string takeWhere, string it) => w.StoreFeeds != null && w.StoreFeeds(ExecutorWhere(storeWhere), ExecutorWhere(takeWhere), it);
        // what the earlier stores that feed this take put away, up to n (taken from them); fed: the sum this walk took so
        int FromStored(string it, string takeWhere, int n)
        {
            int fed = 0;
            foreach (var st in stored)
            {
                if (fed >= n) break;
                if (st.item != it || st.left <= 0 || !StoreFeeds(st.where, takeWhere, it)) continue;
                int t = Math.Min(n - fed, st.left); st.left -= t; fed += t;
            }
            return fed;
        }
        foreach (var c in w.Chests) chests.Add(new PlanChest { Key = c.Key, X = c.X, Y = c.Y, Active = c.Active, Items = new Dictionary<string, int>(c.Items, StringComparer.Ordinal) });
        var deficit = new Dictionary<string, int>(StringComparer.Ordinal); var deficitFrom = new Dictionary<string, int>(StringComparer.Ordinal);
        int Total(string item) => Math.Max(0, Get(bag, item) - Get(off, item));
        bool est = false;
        void Short(int i, PlanStep s, string item, int need, int have, string haveText, string more = "")
        {
            int missing = Math.Max(0, need - have); if (missing <= 0) return;
            int chained = Math.Min(missing, Get(deficit, item));
            if (chained > 0) res.Chained.Add(new PlanShortRow { Step = i, StepText = s.Text, Item = item, Need = need, Have = have, Missing = chained, Chained = true, FromStep = deficitFrom.TryGetValue(item, out int f) ? f : -1, HaveText = haveText });
            if (missing - chained > 0)
            {
                res.Direct.Add(new PlanShortRow { Step = i, StepText = s.Text, Item = item, Need = need, Have = have, Missing = missing - chained, HaveText = haveText, More = more, Estimated = est });
                res.DirectByItem[item] = (res.DirectByItem.TryGetValue(item, out int n) ? n : 0) + missing - chained;
            }
            if (res.FirstShort < 0) res.FirstShort = i;
        }
        void Less(int i, string item, int n) { if (n <= 0 || item == null) return; deficit[item] = Get(deficit, item) + n; deficitFrom[item] = i; }
        int TakeNear(string station, string item, int n) { string k = Key(station, item); int t = Math.Min(n, Get(near, k)); Add(near, k, -t); return t; }

        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i]; if (s == null) continue;
            string item = string.IsNullOrEmpty(s.Item) || s.Item == "null" ? null : s.Item;
            switch (s.Do)
            {
                case "gather":
                    if (item == null) break;
                    Add(bag, item, IsTotal(s, w) ? AIGoalCount.NeedToAdd(AIGoalCount.Total, s.Count, Total(item), 0) : Math.Max(0, s.Count));
                    break;
                case "craft":
                {
                    if (item == null) break;
                    var cost = w.Craft(item, s.Where); if (cost == null || cost.Costs.Count == 0) break;
                    est = cost.Estimated;
                    bool total = IsTotal(s, w);
                    int n = total ? AIGoalCount.NeedToAdd(AIGoalCount.Total, s.Count, Total(item), 0) : Math.Max(0, s.Count);
                    if (n <= 0) break;
                    string craftWhere = s.Where ?? "";
                    if (!StationTile(s.Where, out _, out _) && w.CraftAnchorTile != null)
                    {
                        var anchor = w.CraftAnchorTile(item, s.Where);
                        if (anchor.HasValue) craftWhere = $"tile:{anchor.Value.x},{anchor.Value.y}";
                    }
                    int per = Math.Max(1, cost.OutPerCall), calls = (n + per - 1) / per, can = calls;
                    foreach (var c in cost.Costs) can = Math.Min(can, c.amount <= 0 ? calls : (Get(bag, c.item) + NearAvail(craftWhere, c.item)) / c.amount);
                    can = Math.Max(0, can);
                    foreach (var c in cost.Costs)
                    {
                        int need = calls * c.amount, inBag = Get(bag, c.item), rawNear = Get(near, Key(craftWhere, c.item)), byStation = NearAvail(craftWhere, c.item);
                        res.CraftBagAtStep[(i, c.item)] = inBag;
                        int use = can * c.amount, fromBag = Math.Min(use, inBag);
                        int committedNear = use - fromBag;
                        int outNear = OutNear(craftWhere, c.item);
                        int committedSharedNear = Math.Max(0, committedNear - outNear);
                        int totalNearUsedIfFull = Math.Min(byStation, Math.Max(0, need - inBag));
                        int totalSharedNearIfFull = Math.Max(0, totalNearUsedIfFull - outNear);
                        res.CraftUncommittedNear[(i, c.item)] = Math.Max(0, totalSharedNearIfFull - committedSharedNear);
                        if (AIStockJudge.Short(need, inBag, byStation))
                            Short(i, s, c.item, need, inBag + byStation, $"가방 {inBag}, {AIStockScope.NearCraftLabel} {rawNear}{HeldText(c.item, rawNear, byStation)}{(StationShareText(share, added, c.item) is string st && st != "" ? ", " + st : "")}{(cost.Estimated ? ", 레시피 추정" : "")}",
                                total ? "" : $"이 단계에서 더 만들 수 {n} — 가방에 이미 {Total(item)}");
                        Add(bag, c.item, -fromBag); BagUse(c.item, fromBag);
                        NearDraw(i, craftWhere, c.item, committedNear);
                    }
                    est = false;
                    int made = Math.Min(n, can * per);
                    Add(bag, item, made); Less(i, item, n - made);
                    break;
                }
                case "smelt":
                {
                    if (item == null) break;
                    var sc = w.Smelt(item, s.Where); if (sc == null) break;
                    string station = string.IsNullOrEmpty(s.Where) ? sc.Station : s.Where;
                    string sk = Key(station, item);
                    if (s.Mode == "put")
                    {
                        int per = Math.Max(1, sc.Per), want = Math.Max(0, s.Count), inBag = Get(bag, sc.Input), rawNear = Get(near, Key(station, sc.Input)), byStation = NearAvail(station, sc.Input);
                        int can = Math.Min(want, (inBag + byStation) / per);
                        if (AIStockJudge.Short((long)want * per, inBag, byStation)) Short(i, s, sc.Input, want * per, inBag + byStation, $"가방 {inBag}, {AIStockScope.NearSmeltLabel} {rawNear}{HeldText(sc.Input, rawNear, byStation)}");
                        int use = can * per, fromBag = Math.Min(use, inBag);
                        Add(bag, sc.Input, -fromBag); BagUse(sc.Input, fromBag);
                        NearDraw(i, station, sc.Input, use - fromBag);
                        Add(added, sk, can); Less(i, item, want - can);
                    }
                    else if (s.Mode == "take")
                    {
                        // 공용생활 R7: what this plan's own put added comes first (mine, planAdded), then what was there (the budget's station pocket)
                        bool shared = Shared(station);   // S1: a station outside the shared base is no shared place (as before there)
                        int mineAdded = Get(added, sk), raw = Get(share, sk), orig = shared ? Avail(item, raw, ShareSource.Station, station) : raw, have = mineAdded + orig;
                        int fromAdded = s.Count > 0 ? Math.Min(s.Count, mineAdded) : mineAdded;
                        int fromOrig = s.Count > 0 ? Math.Min(s.Count - fromAdded, orig) : orig;
                        int moved = fromAdded + fromOrig;
                        if (s.Count > 0 && moved < s.Count) Short(i, s, item, s.Count, have, $"시설 안 {mineAdded + raw}{HeldText(item, raw, orig)}");
                        Add(added, sk, -fromAdded); Add(share, sk, -fromOrig); Add(bag, item, moved);
                        Drew(i, item, fromAdded, ShareDraw.Station, station, ShareSource.Station, true); Drew(i, item, fromOrig, ShareDraw.Station, station, ShareSource.Station, limited: shared, station: station);
                    }
                    break;
                }
                case "take":
                {
                    if (item == null) break;
                    // the preparation in front of it already brought part of its count into the bag: it moves only the rest
                    int cover = s.Count > 0 ? s.Covered + (covered != null && covered.TryGetValue(s.Origin, out int cv) ? cv : 0) : 0;
                    if (cover > 0 && s.Count - cover <= 0) break;
                    int want = cover > 0 ? s.Count - cover : Math.Max(1, s.Count), got = 0; var noRoute = new List<string>();
                    // K5 결함 1d: a where of the team.base / places form "chest:<ID>@x,y" names the chest "x,y" too (the executor's goal
                    // the same, AIInventoryRules.ChestWhere)
                    string named = !string.IsNullOrEmpty(s.Where) && s.Where.StartsWith("chest:", StringComparison.Ordinal) ? AIInventoryRules.ChestWhere(s.Where) : null;
                    // Unconfirmed direct-named chest: the executor goes there and opens it without counting a shortage here.
                    bool directNamed = named != null && (w.ByCode == null || !w.ByCode(s));
                    if (directNamed && w.Unseen.Contains(named.Substring(6))) { FromStored(item, s.Where, want); Add(bag, item, want); break; }
                    var later = new List<PlanChest>();
                    void From(PlanChest c, bool late = false)
                    {
                        if (!late && w.ChestRoute != null && Get(c.Items, item) > 0 && !w.ChestRoute(c)) { later.Add(c); return; }
                        if (late) noRoute.Add(NoWayAt(c, item).Text);
                        bool sharedChest = Shared("chest:" + c.Key);
                        int can = sharedChest ? Avail(item, Get(c.Items, item), ShareSource.Now) : Get(c.Items, item);
                        int t = Math.Min(want - got, can); Add(c.Items, item, -t); got += t;
                        Drew(i, item, t, ShareDraw.Chest, "chest:" + c.Key, ShareSource.Now, limited: sharedChest);
                    }
                    var inScope = named == null && w.TakeIn != null ? w.TakeIn(s.Where, item) : null;   // the executor's chests for this where
                    foreach (var c in chests)
                    {
                        if (got >= want) break;
                        if (named != null && named != "chest:" + c.Key) continue;
                        if (inScope != null && !inScope(c)) continue;
                        From(c);
                    }
                    foreach (var c in later) { if (got >= want) break; From(c, true); }
                    // what an earlier store step of this plan puts into the chests this take takes from (the executor finds it there)
                    int fromStore = got < want ? FromStored(item, s.Where, want - got) : 0; got += fromStore;
                    string scope = w.TakeLabel != null ? w.TakeLabel(s.Where) : "아는 상자";   // a named chest too: 꺼낼 상자(where chest:x,y — …)
                    if (fromStore > 0) scope += $"; 앞 store 단계가 넣을 몫 {fromStore}";   // the have count holds it: not the chests' now
                    if (AIStockJudge.Short(want, 0, got)) Short(i, s, item, want, got, noRoute.Count > 0 ? scope + "; " + string.Join("; ", noRoute) : scope);
                    Add(bag, item, got); Less(i, item, want - got);
                    break;
                }
                case "recover_grave":
                {
                    var lost = w.Grave(s.Where);
                    if (lost != null) foreach (var kv in lost) Add(bag, kv.Key, kv.Value);
                    break;
                }
                case "give": case "drop": case "place":
                {
                    if (item == null) break;
                    int want = Math.Max(1, s.Count), have = Get(bag, item), ground = 0; string gk = null;
                    if (s.Do == "place" && have < want) { var g = w.Ground(s.Where, item); gk = Key(g.place, item); ground = Math.Max(0, g.count - Get(picked, gk)); }
                    int use = Math.Min(want, have + ground);
                    if (use < want) Short(i, s, item, want, have + ground, $"가방 {have}{(ground > 0 ? $", 바닥 {ground}" : "")}");
                    if (use > have) Add(picked, gk, use - have);
                    Add(bag, item, -Math.Min(use, have));
                    // a rect / line places one on each of its tiles
                    if (s.Do == "place" && AIPlaces.Parse(s.Where, out var at, out _) && at.IsShape) use = (int)Math.Min(AIPlaces.ShapeCount(at), have);
                    BagUse(item, use);
                    break;
                }
                case "cook": case "maintain":
                    if (!AIInventoryGoalForm.NoItem(s.Second)) sw.UnknownNeed.Add(s.Second);
                    if (item != null) sw.UnknownNeed.Add(item);   // 공용생활 I5: a step of unknown cost may use it — kept out of the tidy
                    break;
                case "farm":
                {
                    // a plant step's seeds: with a count, one seed a tile (what the bag holds of it); without one, the range decides —
                    // an unknown cost, every seed of it kept. No shortage is counted here (the step's own check says it)
                    if (item == null || s.Mode != "plant") break;
                    if (s.Count <= 0) { sw.UnknownNeed.Add(item); break; }
                    int use = Math.Min(s.Count, Get(bag, item));
                    Add(bag, item, -use); BagUse(item, use);
                    break;
                }
                case "store":
                {
                    if (item == null) break;
                    int have = Get(bag, item);
                    int left = s.Keep >= 0 ? Math.Min(have, s.Keep) : s.Count > 0 ? Math.Max(0, have - s.Count) : 0;
                    Add(bag, item, left - have);
                    if (have - left > 0 && !string.IsNullOrEmpty(s.Where)) stored.Add(new Stored { item = item, where = s.Where, left = have - left });
                    break;
                }
            }
        }
        foreach (var kv in share) res.StationRest[kv.Key] = kv.Value;   // S2 (C): what each station still holds after the plan's own takes
        res.ChestRest = chests;
        // a short step whose shortage does not reach a later step: "k단계는 다 못 함, 뒤 단계 재료는 충분" (개정 4)
        foreach (var d in res.Direct)
            if (!res.Chained.Exists(c => c.FromStep == d.Step) && !res.NotAllButEnough.Contains(d.Step) && d.Step < steps.Count - 1) res.NotAllButEnough.Add(d.Step);
        // what smelting could fill of a short result (the facts "제련 가능 n(광석 m, …)")
        foreach (var kv in res.DirectByItem)
        {
            var sc = w.Smelt(kv.Key, null); if (sc == null) continue;
            int raw = Get(w.BagMaterial, sc.Input) + Get(w.NearStation, Key(sc.Station, sc.Input)), shareNow = Get(w.StationShare, Key(sc.Station, kv.Key));
            string baseSum = w.StationBaseSum?.Invoke(sc.Station, sc.Input) ?? "";
            res.SmeltNote[kv.Key] = $"제련 가능 {raw / Math.Max(1, sc.Per)}(가방·{AIStockScope.NearSmeltLabel}의 {sc.Input} {raw}{(shareNow > 0 ? $", 시설 안 {kv.Key} {shareNow}" : "")}{(baseSum != "" ? "; " + baseSum : "")})";
        }
        return res;
    }

    static string StationShareText(Dictionary<string, int> share, Dictionary<string, int> added, string item)
    {
        int n = 0; foreach (var kv in share) if (kv.Key.EndsWith("|" + item, StringComparison.Ordinal)) n += kv.Value;
        if (added != null) foreach (var kv in added) if (kv.Key.EndsWith("|" + item, StringComparison.Ordinal)) n += kv.Value;
        return n > 0 ? $"시설 안 {n}" : "";
    }

    // ---- P2: preparation steps before the step that lacks (5-2). Each round walks the plan with the steps put in so far and
    // fills the first shortage that has a way: a result still in a station → smelt take; a smeltable result whose material is
    // at hand → smelt put + take; a far chest (out of the station's range, or any chest for give / drop / place) → take. A
    // shortage that can be filled only in part is filled as far as it goes; what stays short is said by the walk after.
    // only (impl-5-share-review G7): fill only the rows of that item (R5: the empty take's result), null: any
    public static PlanFillResult Fill(IList<PlanStep> steps, PlanWorld w, int from = 0, int stepBase = 0, string only = null)
    {
        var r = new PlanFillResult { Steps = new List<PlanStep>(steps) };
        r.Before = Walk(r.Steps, w, stepBase);
        var tried = new HashSet<string>(StringComparer.Ordinal);
        // 검수 반영 11: what earlier inserts already use of the material at hand (the station's share: the walk's StationRest, S2)
        var usedRaw = new Dictionary<string, int>(StringComparer.Ordinal);
        var noRoute = new HashSet<string>(StringComparer.Ordinal);
        for (int round = 0; round < MaxInserts; round++)
        {
            var walk = Walk(r.Steps, w, stepBase, r.Covered);
            var fb = walk.ShareLeft;   // 공용생활 R7: what is left of the budget after this walk — the inserts draw no more of an item another holds
            bool Lim(string it) => fb != null && w.ShareHeld != null && w.ShareHeld(it);
            bool Shared(string place) => w.SharedPlace == null || place != null && w.SharedPlace(place);
            PlanShortRow row = null;
            foreach (var d in walk.Direct)
            {
                if (d.Step < from || d.Estimated || (only != null && d.Item != only)) continue;
                var cand = r.Steps[d.Step];
                if (cand.Do == "take" && (w.ByCode == null || !w.ByCode(cand)) && IsNamedChestWhere(cand.Where)) continue;
                if (tried.Contains(d.Item + "|" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(cand))) continue;
                row = d; break;
            }
            if (row == null) break;
            var at = r.Steps[row.Step];
            tried.Add(row.Item + "|" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(at));
            var prep = new List<PlanStep>(); var why = new List<PlanInsertWhyPart>();
            string station = at.Do == "smelt" ? (string.IsNullOrEmpty(at.Where) ? w.Smelt(at.Item, null)?.Station : at.Where) : at.Where;
            bool anyChest = at.Do == "give" || at.Do == "drop" || at.Do == "place";
            var takeDraws = at.Do == "take" ? TakeDraws(at, row.Item, w) : null;   // a take: the chests its own walk already drew from are no preparation
            int need = row.Missing;
            // a smeltable result: what is in a station first, then put + take with the material at hand
            var sc = at.Do == "smelt" ? null : w.Smelt(row.Item, null);
            if (sc != null)
            {
                // impl-5-share-review S2 (C, 1003.4 · 1040.7): what the station still holds after this plan's own takes (earlier inserts
                // included) — not its share at the start; K1: no more than that station's pocket when another holds the item
                string stKey = Key(sc.Station, row.Item);
                int inStation = Math.Max(0, walk.StationRest.TryGetValue(stKey, out int rest) ? rest : Get(w.StationShare, stKey));
                bool stShared = Shared(sc.Station);
                if (Lim(row.Item) && stShared) inStation = Math.Min(inStation, fb.Left(row.Item, ShareSource.Station, sc.Station));
                if (inStation > 0)
                {
                    int k = Math.Min(need, inStation);
                    prep.Add(new PlanStep("smelt", row.Item, k, sc.Station, mode: "take")); need -= k;
                    if (Lim(row.Item) && stShared) fb.Take(row.Item, k, ShareSource.Station, sc.Station);
                    float left = w.StationLeft.TryGetValue(Key(sc.Station, row.Item), out float l) ? l : 0f;
                    why.Add(PlanInsertWhyPart.InStation(inStation, left));
                }
                if (need > 0)
                {
                    // S1: the near units outside the shared places are always usable; only the shared ones are bounded
                    int nearAll = Get(w.NearStation, Key(sc.Station, sc.Input)), nearOut = w.NearShared == null || nearAll <= 0 ? 0 : Math.Max(0, nearAll - Math.Min(nearAll, Math.Max(0, w.NearShared(sc.Input, sc.Station, nearAll))));
                    int nearIn = nearAll; if (Lim(sc.Input)) nearIn = nearOut + Math.Min(nearAll - nearOut, fb.Left(sc.Input, ShareSource.Near));
                    int bagIn = Math.Max(0, Get(w.BagMaterial, sc.Input) - (w.Owed != null && w.Owed.TryGetValue(sc.Input, out int ow) ? ow : 0));
                    int raw = Math.Max(0, bagIn + nearIn - Get(usedRaw, Key(sc.Station, sc.Input)));
                    int k = Math.Min(need, raw / Math.Max(1, sc.Per));
                    if (k > 0)
                    {
                        prep.Add(new PlanStep("smelt", row.Item, k, sc.Station, mode: "put"));
                        prep.Add(new PlanStep("smelt", row.Item, k, sc.Station, mode: "take"));
                        need -= k; Add(usedRaw, Key(sc.Station, sc.Input), k * Math.Max(1, sc.Per));
                        if (Lim(sc.Input)) fb.Take(sc.Input, Math.Max(0, k * Math.Max(1, sc.Per) - bagIn - nearOut), ShareSource.Near);
                        why.Add(PlanInsertWhyPart.Smelt(sc.Input, k * Math.Max(1, sc.Per), sc.Station, k * sc.Seconds));
                        r.ShortRaw.Add(sc.Input);
                    }
                    else r.ShortRaw.Add(sc.Input);
                }
            }
            // a chest out of the station's range (any chest for give / drop / place: the bag is all they use). A chest whose way was not
            // found lately comes after the chests with a way (a past failure only orders; the take step tries it and ends blocked if it fails).
            if (need > 0 && at.Do == "craft")
            {
                var craftCost = w.Craft(at.Item, at.Where);
                if (craftCost != null && craftCost.Costs.Count > 0 && !craftCost.Estimated)
                {
                    var directAt = new Dictionary<string, PlanShortRow>(StringComparer.Ordinal);
                    foreach (var d in walk.Direct)
                    {
                        if (d.Step != row.Step || d.Estimated) continue;
                        directAt[d.Item] = d;
                    }
                    var chainedAt = new Dictionary<string, PlanShortRow>(StringComparer.Ordinal);
                    foreach (var ch in walk.Chained)
                        if (ch.Step == row.Step) chainedAt[ch.Item] = ch;
                    int wantCalls = 1;
                    foreach (var cc in craftCost.Costs)
                    {
                        if (cc.amount > 0 && directAt.TryGetValue(cc.item, out var dr))
                        {
                            wantCalls = Math.Max(1, dr.Need / cc.amount);
                            break;
                        }
                    }
                    bool isHand = (w.CraftIsHand != null && w.CraftIsHand(at.Item, at.Where)) || at.Where == "hand";
                    var simFb = fb?.Copy();
                    var simUsedRaw = new Dictionary<string, int>(usedRaw, StringComparer.Ordinal);
                    var simStationRest = new Dictionary<string, int>(walk.StationRest, StringComparer.Ordinal);
                    if (!isHand && simFb != null && w.ShareHeld != null)
                    {
                        for (int ci = 0; ci < craftCost.Costs.Count; ci++)
                        {
                            string mat = craftCost.Costs[ci].item;
                            if (w.ShareHeld(mat) && walk.CraftUncommittedNear.TryGetValue((row.Step, mat), out int uncommitted) && uncommitted > 0)
                                simFb.Take(mat, uncommitted, ShareSource.Near);
                        }
                    }
                    var neededMats = new List<(string item, int shortAmt)>();
                    bool onlyBlocked = false;
                    int rowSmeltCovered = Math.Max(0, row.Missing - need);
                    for (int ci = 0; ci < craftCost.Costs.Count; ci++)
                    {
                        var cc = craftCost.Costs[ci];
                        if (cc.amount <= 0) continue;
                        int needAll = wantCalls * cc.amount;
                        int haveHere;
                        if (isHand)
                            haveHere = walk.CraftBagAtStep.TryGetValue((row.Step, cc.item), out int bagAt) ? bagAt : 0;
                        else if (directAt.TryGetValue(cc.item, out var dr)) haveHere = dr.Have;
                        else if (chainedAt.TryGetValue(cc.item, out var cr)) haveHere = cr.Have;
                        else haveHere = needAll;
                        int remMat = Math.Max(0, needAll - haveHere);
                        if (cc.item == row.Item)
                        {
                            remMat = Math.Max(0, remMat - rowSmeltCovered);
                        }
                        else if (remMat > 0)
                        {
                            var matSc = w.Smelt(cc.item, null);
                            if (matSc != null)
                            {
                                string stKey = Key(matSc.Station, cc.item);
                                int inSt = Math.Max(0, simStationRest.TryGetValue(stKey, out int sr) ? sr : Get(w.StationShare, stKey));
                                bool stSh = Shared(matSc.Station);
                                bool matLim = simFb != null && w.ShareHeld != null && w.ShareHeld(cc.item);
                                if (matLim && stSh) inSt = Math.Min(inSt, simFb.Left(cc.item, ShareSource.Station, matSc.Station));
                                if (inSt > 0)
                                {
                                    int k = Math.Min(remMat, inSt);
                                    remMat -= k;
                                    simStationRest[stKey] = Math.Max(0, inSt - k);
                                    if (matLim && stSh) simFb.Take(cc.item, k, ShareSource.Station, matSc.Station);
                                }
                                if (remMat > 0)
                                {
                                    int nearAll = Get(w.NearStation, Key(matSc.Station, matSc.Input));
                                    int nearOut = w.NearShared == null || nearAll <= 0 ? 0 : Math.Max(0, nearAll - Math.Min(nearAll, Math.Max(0, w.NearShared(matSc.Input, matSc.Station, nearAll))));
                                    bool inpLim = simFb != null && w.ShareHeld != null && w.ShareHeld(matSc.Input);
                                    int nearIn = inpLim ? nearOut + Math.Min(nearAll - nearOut, simFb.Left(matSc.Input, ShareSource.Near)) : nearAll;
                                    int bagIn = Math.Max(0, Get(w.BagMaterial, matSc.Input) - (w.Owed != null && w.Owed.TryGetValue(matSc.Input, out int ow) ? ow : 0));
                                    int raw = Math.Max(0, bagIn + nearIn - Get(simUsedRaw, Key(matSc.Station, matSc.Input)));
                                    int k = Math.Min(remMat, raw / Math.Max(1, matSc.Per));
                                    if (k > 0)
                                    {
                                        remMat -= k;
                                        Add(simUsedRaw, Key(matSc.Station, matSc.Input), k * Math.Max(1, matSc.Per));
                                        if (inpLim) simFb.Take(matSc.Input, Math.Max(0, k * Math.Max(1, matSc.Per) - bagIn - nearOut), ShareSource.Near);
                                    }
                                }
                            }
                        }
                        if (remMat <= 0) continue;
                        if (only != null && cc.item != only) { onlyBlocked = true; break; }
                        neededMats.Add((cc.item, remMat));
                    }
                    if (!onlyBlocked && neededMats.Count > 0)
                    {
                        var chestPool = walk.ChestRest != null ? walk.ChestRest : w.Chests;
                        var wayFirst = new List<(PlanChest chest, bool hasRoute)>();
                        List<PlanChest> noWayChests = null;
                        foreach (var c in chestPool)
                        {
                            if (!c.Active) continue;
                            if (!Far(c, at, station, w)) continue;
                            if (w.CraftChestAllowed != null && !w.CraftChestAllowed(at, c)) continue;
                            bool hasAnyNeeded = false;
                            for (int ni = 0; ni < neededMats.Count; ni++)
                            {
                                if (Get(c.Items, neededMats[ni].item) > 0) { hasAnyNeeded = true; break; }
                            }
                            if (!hasAnyNeeded) continue;
                            bool ok = w.ChestRoute == null || w.ChestRoute(c);
                            if (ok) wayFirst.Add((c, true));
                            else (noWayChests ?? (noWayChests = new List<PlanChest>())).Add(c);
                        }
                        if (noWayChests != null)
                            foreach (var c in noWayChests) wayFirst.Add((c, false));

                        var simChestUsed = new Dictionary<string, int>(StringComparer.Ordinal);
                        var picks = new List<(PlanChest chest, bool hasRoute, string item, int count)>();
                        var takeTotals = new List<(string item, int count)>();
                        bool canAll = true;
                        for (int ni = 0; ni < neededMats.Count; ni++)
                        {
                            string matItem = neededMats[ni].item;
                            int shortAll = neededMats[ni].shortAmt;
                            int rem = shortAll;
                            foreach (var entry in wayFirst)
                            {
                                if (rem <= 0) break;
                                var c = entry.chest;
                                string ck = Key(c.Key, matItem);
                                int avail = Math.Max(0, Get(c.Items, matItem) - Get(simChestUsed, ck));
                                if (avail <= 0) continue;
                                bool chShared = Shared("chest:" + c.Key);
                                int takeN = Math.Min(rem, avail);
                                if (simFb != null && w.ShareHeld != null && w.ShareHeld(matItem) && chShared)
                                    takeN = Math.Min(takeN, simFb.Left(matItem, ShareSource.Now));
                                if (takeN <= 0) continue;
                                picks.Add((c, entry.hasRoute, matItem, takeN));
                                Add(simChestUsed, ck, takeN);
                                rem -= takeN;
                                if (simFb != null && w.ShareHeld != null && w.ShareHeld(matItem) && chShared)
                                    simFb.Take(matItem, takeN, ShareSource.Now);
                            }
                            if (rem > 0) { canAll = false; break; }
                            takeTotals.Add((matItem, shortAll));
                        }
                        int totalOutput = Math.Max(1, (int)Math.Min(int.MaxValue, (long)wantCalls * Math.Max(1, craftCost.OutPerCall)));
                        if (canAll && picks.Count > 0 && (w.CraftBagFits == null || w.CraftBagFits(at, takeTotals, totalOutput)))
                        {
                            foreach (var p in picks)
                            {
                                if (!p.hasRoute && noRoute.Add(p.chest.Key + "|" + p.item)) r.NoRoute.Add(NoWayAt(p.chest, p.item));
                                bool chShared = Shared("chest:" + p.chest.Key);
                                prep.Add(new PlanStep("take", p.item, p.count, "chest:" + p.chest.Key));
                                if (Lim(p.item) && chShared) fb.Take(p.item, p.count, ShareSource.Now);
                                why.Add(PlanInsertWhyPart.Chest(p.chest.Key, p.count));
                            }
                            if (only == null)
                            {
                                for (int ti = 0; ti < takeTotals.Count; ti++)
                                    tried.Add(takeTotals[ti].item + "|" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(at));
                            }
                            need = 0;
                        }
                    }
                    if (prep.Count == 0 && w.Smelt(row.Item, null) == null)
                        r.ShortRaw.Add(row.Item);
                }
            }
            else if (need > 0 && at.Do != "craft")
            {
                var wayFirst = new List<(PlanChest chest, bool hasRoute)>();
                List<PlanChest> noWayChests = null;
                foreach (var c in w.Chests)
                {
                    if (!c.Active) continue;
                    if (!anyChest && !Far(c, at, station, w)) continue;
                    if (Get(c.Items, row.Item) <= 0) continue;
                    bool ok = w.ChestRoute == null || w.ChestRoute(c);
                    if (ok) wayFirst.Add((c, true));
                    else (noWayChests ?? (noWayChests = new List<PlanChest>())).Add(c);
                }
                if (noWayChests != null)
                    foreach (var c in noWayChests) wayFirst.Add((c, false));
                foreach (var entry in wayFirst)
                {
                    if (need <= 0) break;
                    var c = entry.chest;
                    if (!entry.hasRoute && noRoute.Add(c.Key + "|" + row.Item)) r.NoRoute.Add(NoWayAt(c, row.Item));
                    if (takeDraws != null && takeDraws(c)) continue;
                    bool chShared = Shared("chest:" + c.Key);
                    int k = Math.Min(need, Get(c.Items, row.Item)); if (Lim(row.Item) && chShared) k = Math.Min(k, fb.Left(row.Item, ShareSource.Now)); if (k <= 0) continue;
                    prep.Add(new PlanStep("take", row.Item, k, "chest:" + c.Key)); need -= k;
                    if (Lim(row.Item) && chShared) fb.Take(row.Item, k, ShareSource.Now);
                    why.Add(PlanInsertWhyPart.Chest(c.Key, k));
                }
            }
            if (prep.Count == 0) { if (sc == null && !anyChest) r.ShortRaw.Add(row.Item); continue; }
            r.Steps.InsertRange(row.Step, prep);
            r.Inserts.Add((at, prep, new PlanInsertWhy(why)));
            // a take step: what the preparation brings into the bag is that much of its own count
            if (at.Do == "take" && at.Count > 0 && row.Missing - need > 0) r.Covered[at.Origin] = (r.Covered.TryGetValue(at.Origin, out int cv) ? cv : 0) + row.Missing - need;
        }
        r.After = Walk(r.Steps, w, stepBase, r.Covered);
        foreach (var d in r.After.Direct) { var sc = w.Smelt(d.Item, null); r.ShortRaw.Add(sc != null ? sc.Input : d.Item); }
        return r;
    }

    public static bool IsNamedChestWhere(string where) =>
        !string.IsNullOrEmpty(where) && where.StartsWith("chest:", StringComparison.Ordinal) && AIInventoryRules.ChestWhere(where) != null;

    // Chests a take step draws from during the walk: the named chest alone, or its where scope.
    static Func<PlanChest, bool> TakeDraws(PlanStep s, string item, PlanWorld w)
    {
        string named = !string.IsNullOrEmpty(s.Where) && s.Where.StartsWith("chest:", StringComparison.Ordinal) ? AIInventoryRules.ChestWhere(s.Where) : null;
        if (named == null) return w.TakeIn != null ? w.TakeIn(s.Where, item) : (_ => true);
        return c => "chest:" + c.Key == named;
    }

    // ---- the words (1-1)
    static PlanNoWayChest NoWayAt(PlanChest c, string item) => new PlanNoWayChest(c.X, c.Y, item, Get(c.Items, item));
    public static string FormatShort(PlanShortFacts f)
    {
        if (f == null || !f.HasShort) return null;
        var sb = new StringBuilder("계획 재료 부족 예상: ");
        var parts = new List<string>();
        for (int i = 0; i < f.DirectByItem.Count; i++)
        {
            var kv = f.DirectByItem[i];
            var at = new List<string>();
            for (int j = 0; j < f.Direct.Count; j++)
            {
                var d = f.Direct[j];
                if (d.Item != kv.Item) continue;
                at.Add($"{d.Step + 1}단계 {d.StepText}: {d.Have}/{d.Need}{(d.HaveText != "" ? " — " + d.HaveText : "")}{(d.More != "" ? "; " + d.More : "")}");
            }
            parts.Add($"{kv.Item} {kv.Missing} 모자람({string.Join("; ", at)})");
        }
        sb.Append(parts.Count > 0 ? string.Join(" · ", parts) : "직접 부족 없음");
        if (f.Chained.Count > 0)
        {
            var ch = new List<string>(f.Chained.Count);
            for (int i = 0; i < f.Chained.Count; i++)
            {
                var c = f.Chained[i];
                ch.Add($"{c.StepText}({(c.FromStep >= 0 ? (c.FromStep + 1) + "단계 부족에서 이어짐" : "앞 단계 부족에서 이어짐")})");
            }
            sb.Append(" · 이어진 부족: ").Append(string.Join(", ", ch));
        }
        for (int i = 0; i < f.SmeltNotes.Count; i++) sb.Append($" · {f.SmeltNotes[i].Item} {f.SmeltNotes[i].Note}");
        for (int i = 0; i < f.NotAllButEnough.Count; i++) sb.Append($" · {f.NotAllButEnough[i] + 1}단계는 다 못 함, 뒤 단계 재료는 충분");
        return sb.Append('.').ToString();
    }

    public static string ShortText(PlanWalkResult walk) => FormatShort(PlanShortFacts.FromWalk(walk));

    // Extracts confirmed direct shortages of the current step (index 0 in the walked slice), excluding estimated rows and
    // items that also have direct shortages in later steps so counts stay aligned with ShortText totals.
    public static Dictionary<string, int> CurrentStepDirectMissing(PlanWalkResult walk)
    {
        if (walk == null || !walk.Short || walk.Direct.Count == 0) return null;
        Dictionary<string, int> missing = null;
        HashSet<string> excluded = null;
        for (int i = 0; i < walk.Direct.Count; i++)
        {
            var row = walk.Direct[i];
            if (row == null || string.IsNullOrEmpty(row.Item) || row.Missing <= 0) continue;
            if (row.Step != 0 || row.Estimated)
            {
                if (excluded == null) excluded = new HashSet<string>(StringComparer.Ordinal);
                excluded.Add(row.Item);
                continue;
            }
            if (missing == null) missing = new Dictionary<string, int>(StringComparer.Ordinal);
            missing[row.Item] = (missing.TryGetValue(row.Item, out int prev) ? prev : 0) + row.Missing;
        }
        if (missing == null || missing.Count == 0) return null;
        if (excluded != null)
        {
            foreach (var item in excluded) missing.Remove(item);
        }
        return missing.Count > 0 ? missing : null;
    }
    // a take step passed over: its whole count was counted as filled before it (the plan's count, not a receipt — bag: the bag now)
    public static string CoveredPassText(int step, int steps, PlanStep st, int bag)
        => CoveredPassText(step, steps, StepRefFact.Of(st), st?.Item, st?.Covered ?? 0, bag);
    public static string CoveredPassText(int step, int steps, StepRefFact stepRef, string item, int covered, int bag)
        => $"계획 {step}/{steps}단계 건너뜀: {stepRef?.Text} — 이 단계 몫 {item} {covered}개를 앞 단계에서 채운 것으로 셈해 꺼낼 것이 남지 않음(지금 가방 {item} {Math.Max(0, bag)}개)";
    // a take step part of whose count was counted as filled before it: it takes only the rest
    public static string CoveredRestText(int step, int steps, PlanStep st)
        => CoveredRestText(step, steps, StepRefFact.Of(st), st?.Covered ?? 0, st?.GoalCount ?? 0);
    public static string CoveredRestText(int step, int steps, StepRefFact stepRef, int covered, int restCount)
        => $"계획 {step}/{steps}단계 {stepRef?.Text}: 이 단계 몫 {covered}개를 앞 단계에서 채운 것으로 셈해 남은 {restCount}개만 꺼냄";
    public static void ExtractInserted(IList<(PlanStep before, List<PlanStep> steps, PlanInsertWhy why)> inserts, out List<StepRefFact> stepRefs, out List<PlanInsertWhy> whys)
    {
        stepRefs = new List<StepRefFact>();
        whys = new List<PlanInsertWhy>();
        if (inserts == null) return;
        foreach (var x in inserts)
        {
            if (x.steps != null) foreach (var s in x.steps) stepRefs.Add(StepRefFact.Of(s));
            if (x.why != null && !x.why.IsEmpty) whys.Add(x.why);
        }
    }
    public static string FormatInserted(IReadOnlyList<StepRefFact> stepRefs, IReadOnlyList<PlanInsertWhy> whys)
    {
        if (stepRefs == null || stepRefs.Count == 0) return "";
        var nonEmptyWhys = new List<string>();
        if (whys != null)
            for (int i = 0; i < whys.Count; i++)
                if (whys[i] != null && !whys[i].IsEmpty) nonEmptyWhys.Add(whys[i].Text);
        return $"계획에 준비 단계 {stepRefs.Count}개를 넣음: {string.Join(" → ", StepRefFact.Texts(stepRefs))}{(nonEmptyWhys.Count > 0 ? $" ({string.Join("; ", nonEmptyWhys)})" : "")}";
    }
    public static string InsertText(PlanFillResult f)
    {
        if (f == null || !f.Inserted) return null;
        ExtractInserted(f.Inserts, out var all, out var whys);
        return FormatInserted(all, whys);
    }
    // the log line (설계 8장): PLAN … short (taken, told): <item> need n have m (…) fill=<…> left=n
    public static string LogLine(PlanFillResult f)
    {
        var w = f?.Before; if (w == null || !w.Short) return "short: none";
        var parts = new List<string>();
        foreach (var kv in w.DirectByItem)
        {
            var d = w.Direct.Find(x => x.Item == kv.Key);
            int left = f.After != null && f.After.DirectByItem.TryGetValue(kv.Key, out int l) ? l : 0;
            int fill = kv.Value - left;
            parts.Add($"{kv.Key} need {d.Need} have {d.Have} ({d.HaveText}) fill={(fill > 0 ? fill.ToString() : "none")} left={left}");
        }
        return "short (taken, told): " + string.Join("; ", parts) + (w.Chained.Count > 0 ? $"; chained {w.Chained.Count}" : "");
    }
}

// 5-4 (개정 4): the same step blocked for the same shortage again within 30 minutes — said, never stopped (위쪽 LLM 원칙)
public sealed class BlockRepeat
{
    public const float WindowSeconds = 1800f;
    readonly List<(string key, float at)> _seen = new List<(string, float)>();
    public static string KeyOf(string d, string item, string where, string shortItem) => $"{d}|{item}|{where}|{shortItem}";
    // counts this block; returns n (1 the first time)
    public int Note(string key, float now)
    {
        _seen.RemoveAll(x => now - x.at > WindowSeconds);
        _seen.Add((key, now));
        int n = 0; foreach (var x in _seen) if (x.key == key) n++;
        return n;
    }
    public static string Phrase(int n) => n >= 2 ? $"직전 계획과 같은 단계·같은 부족으로 {n}번째 막힘" : null;
    public void Clear() => _seen.Clear();
}
