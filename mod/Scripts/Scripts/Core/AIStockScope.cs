// AIStockScope — the chest stock of one report in named scopes. A snapshot (AIChestStock, from AIBase.KnownChests) is a list of
// StockChest; a scope picks chests of it and sums their items into a StockPart. Each scope has one key and one visible name
// (the constants below; brief.md '상자 수의 범위' says what each counts):
//   base:<id>   본 기지 상자 합 / 전초기지 tile:x,y 상자 합 — the chests of that base; a chest with no way is left out (walked to)
//   know        아는 상자 합(남의 몫 포함) — every known chest (a take with no where); no way left out
//   take:<w>    꺼낼 상자(where w) — the chests a take with that where takes from; no way left out
//   near:<at>   시설 / 제작대 / 내 곁 10칸 안 상자 — the nearest NearMax within NearRange of a station or me; no way counted (the
//               recipe button draws from them without walking)
//   mine        내가 쓸 수 있는 수 (team.shared) and its chest part 상자 몫 (maintenance) — counted by AIShare.Usable, named here
// A chest no one read inside is in no count: it is listed (Unseen) by place. A chest left out for no way is listed (NoWay).
// AIStockJudge is the one judgement of a need against the bag and one scope's count (the craft block, the plan check, the
// bridge's fact line read the same table, Tools/core-tests/fixtures/stock-judge-table.json). Unity-free (core-tests STK).
using System;
using System.Collections.Generic;
using System.Text;

public sealed class StockChest        // one known chest of the snapshot
{
    public string Key = "";           // "chest:InventoryChest@31,16"
    public int X, Y;
    public string BaseId = "";        // "base" | "tile:x,y" | "" (outside every base)
    public bool FromTable, Opened, Stale, Fresh;
    public int Free, Slots;
    public string Tag = "";           // the chest's role tag ("[장비]"; "" when none)
    public ChestRoleFact Role = ChestRoleFact.None;
    public bool InView, JustLooked, GoalTargeted;
    public Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);   // internal names → count
    public ChestWay Way;              // AIChestWay.Of(tile)
}

public sealed class StockPart         // what one scope holds of every item
{
    public string Scope = "";         // "base:base", "know", "take:base:main", "near:station:Furnace@6,-7"
    public string Label = "";         // the visible scope name (AIStockScope constants)
    public Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);
    public int Summed;                // chests counted
    public List<StockChest> In = new List<StockChest>();       // the chests counted (Summed of them)
    public List<StockChest> Unseen = new List<StockChest>();   // chests in scope whose contents no one read
    public List<StockChest> NoWay = new List<StockChest>();    // chests of the scope left out of Items: a walk found no way
    public bool Stale;                                          // base scopes: the table's stale mark of that base
    public int Count(string item) => item != null && Items.TryGetValue(item, out int n) ? n : 0;
}

public readonly struct StockCount
{
    public readonly int N;
    public readonly IReadOnlyList<StockChest> NoWay, Unseen;   // NoWay: the chests left out holding the item
    public readonly string Label;
    public StockCount(int n, IReadOnlyList<StockChest> noWay, IReadOnlyList<StockChest> unseen, string label)
    { N = n; NoWay = noWay ?? new List<StockChest>(); Unseen = unseen ?? new List<StockChest>(); Label = label ?? ""; }
}

public static class AIStockScope
{
    // ---- the scope names (one name, one scope)
    public const string BaseMainLabel = "본 기지 상자 합";
    public const string OutpostLabelHead = "전초기지 ";          // + "tile:x,y 상자 합"
    public const string SumTail = " 상자 합";
    public const string KnowLabel = "아는 상자 합(남의 몫 포함)";
    public const string TakeLabelHead = "꺼낼 상자(where ";
    public const string NearSmeltLabel = "시설 10칸 안 상자";
    public const string NearCraftLabel = "제작대 10칸 안 상자";
    public const string NearHandLabel = "내 곁 10칸 안 상자";
    public const string MineLabel = "내가 쓸 수 있는 수";
    public const string MineChestLabel = "상자 몫";
    public const string OutsideLabel = "기지 밖 상자";
    public const string NoWayMark = "가는 길 없는 상자";
    public const string UnseenMark = "안을 모르는 상자";
    public const float NearRange = AISmeltRules.ChestRange;   // = AICraft.CraftChestRange (the server's nearby chests of a recipe button, 10)
    public const int NearMax = 20;        // = AICraft.CraftChestMax
    public const int UnseenShown = 3;     // places named; the rest counted

    // ---- the scope keys
    public const string KnowKey = "know";
    public static string BaseKey(string baseId) => "base:" + (baseId ?? "");
    public static string TakeKey(string where) => "take:" + (where ?? "");
    public static string NearKey(string at) => "near:" + (at ?? "");

    public static string BaseLabel(string baseId, bool main) => main ? BaseMainLabel : OutpostLabelHead + baseId + SumTail;
    // Scope label for a take with an explicit where target.
    public static string TakeLabel(string where) => TakeLabelHead + where + ")";
    public enum NearKind { Smelt, Craft, Hand }
    public static string NearLabel(NearKind k) => k == NearKind.Smelt ? NearSmeltLabel : k == NearKind.Craft ? NearCraftLabel : NearHandLabel;

    // Returns true when a chest belongs to the active stock scope (shared base, in view, or just looked).
    public static bool IsActiveChest(string baseId, bool inView, bool justLooked) =>
        !string.IsNullOrEmpty(baseId) || inView || justLooked;

    // Returns true when an outside-base chest should be included in the regular report.
    public static bool IsOutsideReportChest(string baseId, bool inView, bool justLooked, bool goalTargeted) =>
        string.IsNullOrEmpty(baseId) && (inView || justLooked || goalTargeted);

    // Builds the know scope from active chests only.
    public static StockPart BuildKnow(IEnumerable<StockChest> chests, Func<int, int, bool> inView, Func<int, int, bool> justLooked)
    {
        var active = new List<StockChest>();
        if (chests != null)
        {
            foreach (var c in chests)
            {
                if (c == null) continue;
                bool v = inView != null && inView(c.X, c.Y);
                bool j = justLooked != null && justLooked(c.X, c.Y);
                if (IsActiveChest(c.BaseId, v, j)) active.Add(c);
            }
        }
        return Part(KnowKey, KnowLabel, active, true);
    }

    // The part of a scope: the chests given summed by item. walk: a chest with no way is left out of the sum (listed in NoWay);
    // else it is summed. A chest not opened is listed in Unseen and summed by no one.
    public static StockPart Part(string scope, string label, IEnumerable<StockChest> chests, bool walk)
    {
        var p = new StockPart { Scope = scope ?? "", Label = label ?? "" };
        if (chests == null) return p;
        foreach (var c in chests)
        {
            if (c == null) continue;
            if (!c.Opened) { p.Unseen.Add(c); continue; }
            if (walk && c.Way.NoWay) { p.NoWay.Add(c); continue; }
            p.Summed++; p.In.Add(c);
            foreach (var kv in c.Items) if (kv.Value > 0) p.Items[kv.Key] = (p.Items.TryGetValue(kv.Key, out int n) ? n : 0) + kv.Value;
        }
        return p;
    }
    // The chests a recipe button at (x, y) draws from: within NearRange, the NearMax nearest (the server's rule)
    public static List<StockChest> Near(IEnumerable<StockChest> chests, float x, float y)
    {
        var l = new List<(StockChest c, float d)>();
        if (chests != null)
            foreach (var c in chests)
            {
                if (c == null) continue;
                float dx = c.X - x, dy = c.Y - y, d = (float)Math.Sqrt(dx * dx + dy * dy);
                if (d <= NearRange) l.Add((c, d));
            }
        l.Sort((a, b) => a.d != b.d ? a.d.CompareTo(b.d) : string.CompareOrdinal(a.c.Key, b.c.Key));
        if (l.Count > NearMax) l.RemoveRange(NearMax, l.Count - NearMax);
        return l.ConvertAll(t => t.c);
    }
    // One item of a part: its count, the no-way chests holding it, the unseen chests of the scope
    public static StockCount Count(StockPart p, string item)
    {
        if (p == null) return new StockCount(0, null, null, "");
        var noWay = p.NoWay.FindAll(c => c.Items.TryGetValue(item ?? "", out int n) && n > 0);
        return new StockCount(p.Count(item), noWay, p.Unseen, p.Label);
    }
    // the chests of a part holding the item: the counted ones, then those left out for no way
    public static List<StockChest> Holding(StockPart p, string item)
    {
        var l = new List<StockChest>();
        if (p == null || item == null) return l;
        foreach (var c in p.In) if (c.Items.TryGetValue(item, out int n) && n > 0) l.Add(c);
        foreach (var c in p.NoWay) if (c.Items.TryGetValue(item, out int n) && n > 0) l.Add(c);
        return l;
    }
    // The no-way chests' total of one item
    public static int NoWayCount(StockCount c, string item)
    {
        int n = 0; foreach (var x in c.NoWay) if (x.Items.TryGetValue(item ?? "", out int k)) n += Math.Max(0, k);
        return n;
    }

    // ---- words
    public static string At(StockChest c) => $"({c.X},{c.Y})";
    // the chests' keys and places only, copied
    public static List<StockChest> PlacesOf(IReadOnlyList<StockChest> chests)
    {
        var res = new List<StockChest>();
        if (chests != null) foreach (var c in chests) if (c != null) res.Add(new StockChest { Key = c.Key, X = c.X, Y = c.Y, BaseId = c.BaseId });
        return res;
    }
    // "안을 모르는 상자 2개((8,-6) (-32,-1))" — at most UnseenShown places, the rest counted ("… 외 2개")
    // tail: words after a place (a named chest found with no way: AIStockWords.UnseenNoWay)
    public static string UnseenWords(IReadOnlyList<StockChest> unseen, Func<StockChest, string> tail = null)
    {
        if (unseen == null || unseen.Count == 0) return "";
        var at = new List<string>();
        for (int i = 0; i < unseen.Count && i < UnseenShown; i++) at.Add(At(unseen[i]) + (tail?.Invoke(unseen[i]) ?? ""));
        return $"{UnseenMark} {unseen.Count}개({string.Join(" ", at)}{(unseen.Count > UnseenShown ? $" 외 {unseen.Count - UnseenShown}개" : "")})";
    }
    // "가는 길 없는 상자 (31,16)에 5" / two: "(31,16)에 5·(2,3)에 1"
    public static string NoWayWords(IReadOnlyList<StockChest> noWay, string item)
    {
        if (noWay == null || noWay.Count == 0) return "";
        var parts = new List<string>();
        foreach (var c in noWay) parts.Add($"{At(c)}에 {(c.Items.TryGetValue(item ?? "", out int n) ? n : 0)}");
        return $"{NoWayMark} {string.Join("·", parts)}";
    }
}

public static class AIStockJudge
{
    public enum Kind { Met, Take, Short }
    public readonly struct Verdict
    {
        public readonly Kind Kind; public readonly int Lack; public readonly string Unseen;
        public Verdict(Kind k, int lack, string unseen) { Kind = k; Lack = lack; Unseen = unseen ?? ""; }
        // "→ 충족" / "→ 꺼내면 충족" / "→ 3개 모자람", then " · 안을 모르는 상자 n개(…)" when the scope has one (not when the bag alone meets it)
        public string Words => (Kind == Kind.Met ? "→ 충족" : Kind == Kind.Take ? "→ 꺼내면 충족" : $"→ {Lack}개 모자람") + (Unseen != "" ? " · " + Unseen : "");
    }
    // need against the bag first, then the bag and the scope's count; an unseen chest of the scope is said (it may hold some)
    public static Verdict Judge(int need, int bag, StockCount c)
    {
        need = Math.Max(0, need); bag = Math.Max(0, bag); int n = Math.Max(0, c.N);
        if (bag >= need) return new Verdict(Kind.Met, 0, "");
        string unseen = AIStockScope.UnseenWords(c.Unseen);
        if (bag + n >= need) return new Verdict(Kind.Take, 0, unseen);
        return new Verdict(Kind.Short, need - bag - n, unseen);
    }
    // the same judgement with a bare count (no unseen chest to say); large counts held to int
    public static Verdict Judge(long need, long bag, long n) => Judge(Clamp(need), Clamp(bag), new StockCount(Clamp(n), null, null, ""));
    // short for sure: the bag and the scope's count together are under the need
    public static bool Short(long need, long bag, long n) => Judge(need, bag, n).Kind == Kind.Short;
    static int Clamp(long v) => (int)Math.Max(0, Math.Min(int.MaxValue, v));
}
