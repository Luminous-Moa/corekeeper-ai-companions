using System;
using System.Collections.Generic;

public sealed class ExpeditionLimit
{
    public int OrderId, Maximum;
    public string Item;
    public long Acquired;
}

public enum PlanLimitRejectKind
{
    AmbiguousOwner = 1,
    UnknownItem = 2,
    MaxChanged = 3
}

// Structured rejection reason when explicit plan max_count binding fails.
public sealed class PlanLimitRejection
{
    public PlanLimitRejectKind Kind { get; }
    public string Item { get; }
    public int OrderId { get; }
    public int ExistingMax { get; }

    public PlanLimitRejection(PlanLimitRejectKind kind, string item = "", int orderId = 0, int existingMax = 0)
    {
        Kind = kind;
        Item = item ?? "";
        OrderId = orderId;
        ExistingMax = existingMax;
    }

    public static PlanLimitRejection AmbiguousOwner(string item = "")
        => new PlanLimitRejection(PlanLimitRejectKind.AmbiguousOwner, item: item);

    public static PlanLimitRejection UnknownItem(string item)
        => new PlanLimitRejection(PlanLimitRejectKind.UnknownItem, item: item);

    public static PlanLimitRejection MaxChanged(int orderId, int existingMax, string item = "")
        => new PlanLimitRejection(PlanLimitRejectKind.MaxChanged, item: item, orderId: orderId, existingMax: existingMax);

    public static string ReasonText(PlanLimitRejection r)
    {
        if (r == null) return "";
        switch (r.Kind)
        {
            case PlanLimitRejectKind.AmbiguousOwner:
                return "명시 max_count의 원부탁이 모호함. 따르는 원부탁의 max_order를 지정해야 하며, 원부탁 없이 임의 상한을 만들 수 없음";
            case PlanLimitRejectKind.UnknownItem:
                return "명시 상한 품목을 확인하지 못함: " + r.Item;
            case PlanLimitRejectKind.MaxChanged:
                return "원부탁 #" + r.OrderId + "의 사용자 상한 " + r.ExistingMax + "을 계획으로 변경할 수 없음. 사용자의 명시 조건 변경을 먼저 반영해야 함";
            default:
                return "";
        }
    }

    public static string NoteText(PlanLimitRejection r)
        => "명시 상한의 원래 부탁을 확정하지 못해 계획을 받지 않음: " + ReasonText(r);
}

// Which observed resource opportunities are worth an automatic upper report when the character leaves a site
// (user agreement 2026-11-07: "관련 자원 기회"; scope decision 2026-11-08). Only the report is filtered: every
// opportunity remains available to the script. Relevant = an item of the current goal/plan or its crafting
// materials, or a valuable kind. Revisit cost is not estimated.
public static class AIReportRelevance
{
    public sealed class ItemFacts
    {
        public string Type = "";      // the game's ObjectType name
        public int Rarity;            // the game's Rarity value (Poor -1, Common 0, Uncommon 1, Rare 2, Epic 3, Legendary 4)
        public bool IsOre;
        public int OreToolLevel;
        public string[] Requires = new string[0];   // ObjectID names of the crafting ingredients
    }
    // Game data reader, installed by the runtime (AIPlayerSpikeMod.EarlyInit). Unknown items return null.
    public static Func<string, ItemFacts> Info = _ => null;

    // Valuable kinds:
    //  1. ores unless a higher-level mining tool is owned (Rare+ ores always qualify);
    //  2. ObjectType Valuable (sellable treasures: fossils, trinkets, pearls ...);
    //  3. rarity Rare or higher, except placeable decorations/blocks and non-obtainable objects
    //     (gems such as Ancient Gemstone, boss materials, rare food/plants, rare tools and gear).
    public const int ValuableRarity = 2;
    private static bool IsNotValuableType(string type) => type == "PlaceablePrefab" || type == "NonObtainable";
    public static string ValuableKind(string item, int ownedMiningToolLevel = 0)
    {
        if (string.IsNullOrEmpty(item) || item == "None") return null;
        var info = Info(item);
        if (info == null) return null;
        if (info.IsOre)
        {
            if (info.Rarity >= ValuableRarity) return "광석";
            if (ownedMiningToolLevel > 0 && info.OreToolLevel > 0 && ownedMiningToolLevel > info.OreToolLevel) return null;
            return "광석";
        }
        if (info.Type == "Valuable") return "귀중품";
        if (info.Rarity >= ValuableRarity && !IsNotValuableType(info.Type)) return "희귀도 " + info.Rarity;
        return null;
    }

    // The goal/plan items and the ingredients of their recipes (a few levels: armour -> bar -> ore).
    public static HashSet<string> PlanItems(IEnumerable<string> roots, int depth = 3)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new List<string>();
        foreach (var root in roots) if (!string.IsNullOrEmpty(root) && root != "None" && result.Add(root)) frontier.Add(root);
        for (int level = 0; level < depth && frontier.Count > 0; level++)
        {
            var next = new List<string>();
            foreach (var item in frontier)
            {
                var info = Info(item);
                if (info?.Requires == null) continue;
                foreach (var need in info.Requires) if (!string.IsNullOrEmpty(need) && result.Add(need)) next.Add(need);
            }
            frontier = next;
        }
        return result;
    }

    // why: "계획 품목" or the valuable kind; null when the opportunity is not reported automatically. The upper LLM's
    // changes (user decision 2026-11-08) override the default rule for a kind until it changes them again.
    public static string Why(string item, HashSet<string> planItems, IDictionary<string, bool> valuable = null, int ownedMiningToolLevel = 0)
    {
        if (!string.IsNullOrEmpty(item) && HasItem(planItems, item)) return "계획 품목";
        if (!string.IsNullOrEmpty(item) && TryGetValuableOverride(valuable, item, out bool on)) return on ? "상위 지정 값진 종류" : null;
        return ValuableKind(item, ownedMiningToolLevel);
    }

    private static bool HasItem(HashSet<string> items, string item)
    {
        if (items == null) return false;
        foreach (var x in items) if (string.Equals(x, item, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool TryGetValuableOverride(IDictionary<string, bool> valuable, string item, out bool on)
    {
        on = false;
        if (valuable == null) return false;
        foreach (var kv in valuable)
        {
            if (string.Equals(kv.Key, item, StringComparison.Ordinal)) { on = kv.Value; return true; }
        }
        return false;
    }

    // Opportunity facts are "<item>@x,y" (검수 F4: one per resource).
    public static string ItemOf(string fact)
    {
        string f = fact ?? ""; int at = f.IndexOf('@');
        return at < 0 ? f : f.Substring(0, at);
    }
}

// While a corridor run is moving (2026-11-08 이동·전달 개선 항목6): which resource sightings trigger reevaluation and
// which common resources are offered. Goal/plan items and valuable kinds (AIReportRelevance) wake it on a new sighting;
// a common kind is offered only when its own interval has passed and the kind is seen again. Not choosing an offered
// kind lengthens its interval; choosing it restores the first interval. Values are a proposal for the user's review.
public sealed class TravelResourcePacer
{
    public const float FirstInterval = 30f;   // seconds before a common kind is first offered while moving
    public const float Growth = 2f;           // offered but not chosen: interval x Growth
    public const float MaxInterval = 480f;    // ... up to 8 minutes
    public const int SameSightingTiles = 3;   // a relevant item within this many tiles of one already announced is the same sighting
    public const bool ResetOnGoalChange = true;   // a new goal/plan revision restarts every kind at FirstInterval
    private sealed class Kind { public float Interval = FirstInterval, NextAt; public bool Due, Offered; }
    private readonly Dictionary<string, Kind> kinds = new Dictionary<string, Kind>(StringComparer.Ordinal);
    private readonly HashSet<string> learned = new HashSet<string>(StringComparer.Ordinal);
    public const int MaxSightingsPerItem = 256;   // 검수 S4: remembered relevant tiles per item (oldest dropped)
    private readonly Dictionary<string, List<(int x, int y)>> announced = new Dictionary<string, List<(int, int)>>(StringComparer.Ordinal);
    private int revision = int.MinValue;

    public void Sync(int goalRevision)
    {
        if (goalRevision == revision) return;
        bool first = revision == int.MinValue; revision = goalRevision;
        if (!first && ResetOnGoalChange) { kinds.Clear(); announced.Clear(); }
    }
    // A kind that has been an actual gather choice (so a sighting of it can be offered).
    public void Learn(string item) { if (!string.IsNullOrEmpty(item) && item != "None") learned.Add(item); }
    public float IntervalOf(string item) => kinds.TryGetValue(item, out var k) ? k.Interval : FirstInterval;

    // Sightings while moving. Returns the call reasons (empty: no call).
    public List<string> Observe(float now, IEnumerable<(string item, int x, int y)> visible, Func<string, string> relevantWhy)
    {
        var reasons = new List<string>(); var seenCommon = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in visible)
        {
            if (string.IsNullOrEmpty(v.item) || v.item == "None") continue;
            string why = relevantWhy(v.item);
            if (why != null)
            {
                if (!announced.TryGetValue(v.item, out var seen)) announced[v.item] = seen = new List<(int, int)>();
                bool same = seen.Exists(a => Math.Abs(a.x - v.x) + Math.Abs(a.y - v.y) <= SameSightingTiles);
                if (!seen.Contains((v.x, v.y))) { seen.Add((v.x, v.y)); if (seen.Count > MaxSightingsPerItem) seen.RemoveAt(0); }
                if (!same) reasons.Add($"새로 보인 관련 자원 {v.item}({why}) @{v.x},{v.y}");   // the same vein/pile extends the sighting
                continue;
            }
            if (!learned.Contains(v.item) || !seenCommon.Add(v.item)) continue;
            if (!kinds.TryGetValue(v.item, out var k)) { kinds[v.item] = new Kind { NextAt = now + FirstInterval }; continue; }
            if (!k.Due && now >= k.NextAt) { k.Due = true; reasons.Add($"흔한 자원 {v.item} 다시 보임(간격 {k.Interval:F0}초 지남)"); }
        }
        return reasons;
    }
    // Whether a common kind may be in the choices while moving. An unseen kind starts its interval now.
    public bool Offerable(string item, float now)
    {
        if (!kinds.TryGetValue(item, out var k)) { kinds[item] = new Kind { NextAt = now + FirstInterval }; return false; }
        return k.Due;
    }
    public void Sent(IEnumerable<string> offeredItems)
    {
        foreach (var item in offeredItems) if (item != null && kinds.TryGetValue(item, out var k) && k.Due) k.Offered = true;
    }
    public void Answered(float now, string chosenItem)
    {
        foreach (var pair in kinds)
        {
            var k = pair.Value; if (!k.Offered) continue;
            k.Interval = pair.Key == chosenItem ? FirstInterval : Math.Min(MaxInterval, k.Interval * Growth);
            k.NextAt = now + k.Interval; k.Due = false; k.Offered = false;
        }
    }
}

// The upper LLM's valuable-kind changes on disk (user decision 2026-11-08): per character and world, next to
// travel-memory.json as valuable-kinds.json: {"version":1,"kinds":{"CopperOre":false,"TinOre":true}}. A missing,
// unreadable or other-version file means no changes (the default rule: tool-level filtered ores, Valuable, Rare+).
public static class ValuableStore
{
    public const int Version = 1;
    public const string FileName = "valuable-kinds.json";
    private static readonly System.Text.RegularExpressions.Regex Entry =
        new System.Text.RegularExpressions.Regex("\"([A-Za-z][A-Za-z0-9_]{0,63})\"\\s*:\\s*(true|false)");
    public static string Write(IDictionary<string, bool> kinds)
    {
        var keys = new List<string>(kinds.Keys); keys.Sort(StringComparer.Ordinal);
        var parts = new List<string>(); foreach (var k in keys) parts.Add("\"" + k + "\":" + (kinds[k] ? "true" : "false"));
        return "{\"version\":" + Version + ",\"kinds\":{" + string.Join(",", parts) + "}}";
    }
    public static bool TryRead(string text, out Dictionary<string, bool> kinds)
    {
        kinds = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        if (!t.StartsWith("{") || !t.EndsWith("}") || !System.Text.RegularExpressions.Regex.IsMatch(t, "\"version\"\\s*:\\s*" + Version + "\\s*,")) return false;
        int k = t.IndexOf("\"kinds\"", StringComparison.Ordinal); if (k < 0) return false;
        int open = t.IndexOf('{', k), close = t.IndexOf('}', open < 0 ? k : open);
        if (open < 0 || close < 0) return false;
        string body = t.Substring(open + 1, close - open - 1).Trim();
        if (body.Length == 0) return true;
        int matched = 0;
        foreach (System.Text.RegularExpressions.Match m in Entry.Matches(body)) { kinds[m.Groups[1].Value] = m.Groups[2].Value == "true"; matched++; }
        if (matched != body.Split(',').Length) { kinds.Clear(); return false; }   // a damaged entry: treat the file as broken
        return true;
    }
}

// 토큰 절감 ③ (2026-11-08): compact texts of the expedition record.
public static class AIFieldText
{
    // The closing sentence of every discovery observation of a gather group; written once where results are joined.
    public const string DiscoveryTail = " 현재 선택 묶음에는 추가하지 않음. 원래 작업을 계속하고, 다음에 고를 때 다시 봄.";
    public const int ResultObservations = 3, ResultChars = 480;
    // The last result: the run's end and its last few observations, the repeated tail once. Over ResultChars the oldest observations
    // go whole first (counted with those before them in '앞선 관측 n건 생략'); the reason is never cut, and stays alone when it is over
    // by itself.
    public static string Result(string name, string reason, IList<string> observations)
    {
        int from = Math.Max(0, observations.Count - ResultObservations);
        string text = ResultFrom(name, reason, observations, from);
        while (text.Length > ResultChars && from < observations.Count) text = ResultFrom(name, reason, observations, ++from);
        return text;
    }
    // the result with the observations from index from on (the ones before counted)
    static string ResultFrom(string name, string reason, IList<string> observations, int from)
    {
        var last = new List<string>(); bool tail = false;
        for (int i = from; i < observations.Count; i++)
        {
            string o = observations[i] ?? "";
            if (o.Contains(DiscoveryTail)) { tail = true; o = o.Replace(DiscoveryTail, ""); }
            last.Add(o);
        }
        string rest = (from > 0 ? "; 앞선 관측 " + from + "건 생략" : "") + (last.Count > 0 ? "; " + string.Join(" / ", last) : "") + (tail ? DiscoveryTail : "");
        return name + ": " + reason + rest;
    }
    // The chosen work as a short name (the full description is in the choices).
    public static string Choice(string kind, string item, int x, int y, int resources)
    {
        string what = kind == "gather_group" ? "묶음 채집" : kind == "mine" || kind == "edgemat" ? "캐기" : kind == "root" ? "뿌리 캐기"
            : kind == "break" ? "부수기" : kind == "pickup" || kind == "edgepickup" ? "줍기" : kind == "farm" ? "수확" : kind == "dig" ? "파들어가기" : kind;
        return what + " " + item + (resources > 1 ? " " + resources + "곳" : " (" + x + "," + y + ")");
    }
}

// Facts and navigation only. The model retains every choice about side work, completion and return.
public sealed class ExpeditionLedger
{
    private readonly Dictionary<string, long> acquired = new Dictionary<string, long>(StringComparer.Ordinal);
    private readonly Dictionary<string, int> previous = new Dictionary<string, int>(StringComparer.Ordinal);
    private bool observed;
    public const int MaxReviewed = 256;
    private readonly HashSet<string> reported = new HashSet<string>(StringComparer.Ordinal);
    private readonly List<string> reviewed = new List<string>();
    private readonly Dictionary<int, List<string>> reports = new Dictionary<int, List<string>>();
    // 잃은 광석 (2026-11-13): what came into the bag while nothing was being gathered (the own grave opened, a pick-up on the
    // way, a hand-over) — what a down took of a step's gain comes back this way (StepLoss)
    private readonly Dictionary<string, long> returned = new Dictionary<string, long>(StringComparer.Ordinal);
    public long Acquired(string item) => acquired.TryGetValue(item, out long n) ? n : 0;
    public long Returned(string item) => returned.TryGetValue(item, out long n) ? n : 0;
    public void ObserveInventory(IDictionary<string, int> inventory, bool gathering)
    {
        foreach (var kv in inventory)
        {
            previous.TryGetValue(kv.Key, out int before);
            if (observed && gathering && kv.Value > before)
                acquired[kv.Key] = Acquired(kv.Key) + (long)kv.Value - before;
            else if (observed && kv.Value > before)
                returned[kv.Key] = Returned(kv.Key) + (long)kv.Value - before;
        }
        previous.Clear(); foreach (var kv in inventory) previous[kv.Key] = kv.Value;
        observed = true;
    }
    private bool HasReviewed(string fact)
    {
        for (int i = 0; i < reviewed.Count; i++)
            if (string.Equals(reviewed[i], fact, StringComparison.Ordinal)) return true;
        return false;
    }
    public bool ShouldReport(string fact) => !string.IsNullOrEmpty(fact) && !HasReviewed(fact) && reported.Add(fact);
    public bool Reviewed(string fact) => HasReviewed(fact);
    public int ReviewedCount => reviewed.Count;
    public void Sent(int id, IEnumerable<string> facts) { reports[id] = new List<string>(facts); }
    public void Accepted(int id)
    {
        if (!reports.TryGetValue(id, out var facts)) return;
        foreach (var fact in facts)
        {
            if (!HasReviewed(fact))
            {
                reviewed.Add(fact);
                while (reviewed.Count > MaxReviewed) reviewed.RemoveAt(0);
            }
        }
        reports.Remove(id);
    }
    public void Lost(int id) { reports.Remove(id); }
}

// Removes completed goal references and missing order entries from expedition state dictionaries.
public static class ExpeditionPruning
{
    public static void KeepOnlyGoal<TGoal, TVal>(Dictionary<TGoal, TVal> map, TGoal current) where TGoal : class
    {
        if (map == null || map.Count == 0) return;
        if (map.Count == 1 && current != null && map.ContainsKey(current)) return;
        if (current != null && map.TryGetValue(current, out var keep))
        {
            map.Clear();
            map[current] = keep;
        }
        else
        {
            map.Clear();
        }
    }

    public static void PruneOldWork<TGoal, TVal>(Dictionary<TGoal, TVal> map, Queue<TGoal> order, TGoal current, int maxEntries) where TGoal : class
    {
        if (map == null || order == null || maxEntries < 1) return;
        while (map.Count > maxEntries && order.Count > 0)
        {
            var oldest = order.Dequeue();
            if (ReferenceEquals(oldest, current))
            {
                order.Enqueue(oldest);
                if (map.Count <= 1) break;
                continue;
            }
            map.Remove(oldest);
        }
    }

    public static void PruneMissingOrders<TVal>(Dictionary<string, TVal> map, Func<int, bool> orderExists)
    {
        if (map == null || map.Count == 0 || orderExists == null) return;
        bool hasDead = false;
        foreach (var key in map.Keys)
        {
            int bar = key.IndexOf('|');
            if (bar > 0 && int.TryParse(key.Substring(0, bar), out int id) && !orderExists(id))
            {
                hasDead = true;
                break;
            }
        }
        if (!hasDead) return;
        var kept = new List<KeyValuePair<string, TVal>>(map.Count);
        foreach (var kv in map)
        {
            int bar = kv.Key.IndexOf('|');
            if (bar > 0 && int.TryParse(kv.Key.Substring(0, bar), out int id) && !orderExists(id))
                continue;
            kept.Add(kv);
        }
        map.Clear();
        for (int i = 0; i < kept.Count; i++) map[kept[i].Key] = kept[i].Value;
    }
}

// 잃은 광석 (2026-11-13, 사용자 "잃은 광석은 확보가 아니지. 회수해야 확보한거지"; 실기 6판 live-result-6 찾은 것 5): a gather step's
// secured count is what the ledger saw gathered since the step started (it never goes down: the ore smelted or eaten on the
// way stays secured) less what a down took of that gain and has not come back into the bag yet. Owed: the step's gain lost
// at downs (at most what it had secured then); ReturnedAt: the ledger's Returned when it was last owed — what comes into
// the bag outside gathering after that (the own grave opened) pays it back. What comes back through a gathering choice (a
// pick-up) the ledger counts as gathered again, so the owed part is not paid twice.
public sealed class StepLoss
{
    public long Owed, ReturnedAt;
    public long Outstanding(long returnedNow) => Math.Max(0, Owed - Math.Max(0, returnedNow - ReturnedAt));
    // a down took `lost` of the item; `securedBefore` the step's secured count just before it
    public void Down(long lost, long securedBefore, long returnedNow)
    {
        Owed = Outstanding(returnedNow) + Math.Min(Math.Max(0, lost), Math.Max(0, securedBefore));
        ReturnedAt = returnedNow;
    }
    public static long Secured(long gained, StepLoss loss, long returnedNow) => gained - (loss == null ? 0 : loss.Outstanding(returnedNow));
}

// Observed identity only. A target becomes an executable choice after its normal producer checks the current route.
public sealed class ExpeditionTarget
{
    public readonly string Key, Branch, Item, Description, Order, SourceKind;
    public readonly int X, Y;
    public readonly object Source;
    public readonly IReadOnlyList<string> Yields;
    public readonly bool ToolShort;   // a wall the held tool cannot break (the choice's own estimate)
    public ExpeditionTarget(string key, string branch, string item, int x, int y, string description, object source = null, string sourceKind = "", IReadOnlyList<string> yields = null, bool toolShort = false)
    {
        Key = key; Branch = branch; Item = item; X = x; Y = y; Description = description; Source = source;
        SourceKind = sourceKind ?? "";
        Yields = yields;
        ToolShort = toolShort;
        Order = ((long)x - int.MinValue).ToString("X8") + ((long)y - int.MinValue).ToString("X8") + ":" + key;
    }
}

// A single build catalogs cheap identities of the observed gather and travel targets for its owner, world and goal revision.
public sealed class ExpeditionQuery
{
    public readonly string Owner, World;
    public readonly int GoalRevision;
    private readonly Dictionary<string, ExpeditionTarget> targets = new Dictionary<string, ExpeditionTarget>(StringComparer.Ordinal);
    private readonly HashSet<string> deferred = new HashSet<string>(StringComparer.Ordinal);
    private readonly HashSet<string> evaluatedFound = new HashSet<string>(StringComparer.Ordinal);
    public IEnumerable<ExpeditionTarget> Targets => targets.Values;
    public int Count => targets.Count;
    // the goal targets this build left out as dead ends noted before it began, each with its part of the "갈 수 없는 대상" line, and
    // that line as the build said it (AIExpedition.ExcludedGoalNote; null: not said in this build)
    public List<(ExpeditionTarget Target, string Part)> LeftOut; public string LeftOutNote;
    // The label of a target whose choice has none of its own: its item and cell, and the tool-short words for such a wall.
    public const string ToolShortWords = "도구 부족";
    public static string StructLabel(string item, int x, int y, bool toolShort)
        => $"{(string.IsNullOrEmpty(item) || item == "None" ? "대상" : item)} ({x},{y})" + (toolShort ? " " + ToolShortWords : "");
    // 3차 실기 t1415-1479 (A): targets whose way was already planned and found missing (the runtime's memory, keyed by the
    // stable candidate key) are left out, and the goal ways count only targets that may still be offered. null: nothing known.
    public Func<string, bool> Excluded;
    public bool IsExcluded(string key) => Excluded != null && key != null && Excluded(key);
    // a target that is not an observed target outside the direct choices now (a direct choice, or a concrete choice no longer
    // among the candidates); set by the runtime while it composes the choices. null: none.
    public Func<string, bool> NotLeaf;
    public bool IsHidden(string key) => IsExcluded(key) || NotLeaf != null && key != null && NotLeaf(key);
    // The goal's items and the word for each ("목표 품목" / "목표 재료" / "보조 목표"); empty without a goal.
    private readonly Dictionary<string, string> goal = new Dictionary<string, string>(StringComparer.Ordinal);
    public void SetGoal(IDictionary<string, string> roles)
    {
        goal.Clear();
        if (roles != null) foreach (var kv in roles) if (!string.IsNullOrEmpty(kv.Key) && kv.Key != "None" && !goal.ContainsKey(kv.Key)) goal[kv.Key] = kv.Value ?? "목표";
    }
    public bool HasGoal => goal.Count > 0;
    public string GoalRole(string item) => item != null && goal.TryGetValue(item, out var r) ? r : null;
    public const string SecondaryGoalRole = "보조 목표";
    public const string RememberedOreLabel = "기억한 광석 ";
    // The item a target leads to for the goal rule: a gather target's item, or the item named by a walk / dig label
    // ("보이는 채집 대상 X (…)", "기억한 광석 X (…)"); null when it is not one of the goal's items.
    public string GoalItemOf(ExpeditionTarget t)
    {
        if (t == null || goal.Count == 0) return null;
        string item = t.Branch == "gather" ? t.Item : LabelItem(t.Description);
        return item != null && goal.ContainsKey(item) ? item : null;
    }
    public bool IsMainGoal(ExpeditionTarget t)
    {
        string item = GoalItemOf(t);
        return item != null && goal.TryGetValue(item, out string role) && role != SecondaryGoalRole;
    }
    public bool IsPendingMainGoal(string key)
        => !string.IsNullOrEmpty(key) && deferred.Contains(key) && !IsHidden(key) && targets.TryGetValue(key, out var t) && IsMainGoal(t);
    public void MarkDeferred(string key) { if (!string.IsNullOrEmpty(key)) deferred.Add(key); }
    public void ClearDeferred(string key) { if (!string.IsNullOrEmpty(key)) { deferred.Remove(key); evaluatedFound.Remove(key); } }
    public void MarkEvaluatedFound(string key) { if (!string.IsNullOrEmpty(key)) evaluatedFound.Add(key); }
    // Evaluated routes that survived into live browse leaves stay deferred; direct or dropped routes leave pending.
    public void SettleEvaluated(ICollection<string> liveLeaves, Action<string> onDropped = null)
    {
        if (evaluatedFound.Count == 0) return;
        foreach (var key in evaluatedFound)
        {
            if (liveLeaves != null && liveLeaves.Contains(key)) continue;
            deferred.Remove(key);
            onDropped?.Invoke(key);
        }
        evaluatedFound.Clear();
    }
    // True when a deferred main-goal route remains unevaluated (or a live browse leaf) and unhidden in this build.
    public bool HasPendingMainGoalTarget
    {
        get
        {
            foreach (var key in deferred)
                if (IsPendingMainGoal(key)) return true;
            return false;
        }
    }
    public static string LabelItem(string label)
    {
        string l = label ?? "", rest = null;
        if (l.StartsWith(VisibleLabel, StringComparison.Ordinal)) rest = l.Substring(VisibleLabel.Length);
        else if (l.StartsWith(RememberedOreLabel, StringComparison.Ordinal)) rest = l.Substring(RememberedOreLabel.Length);
        if (rest == null) return null;
        int sp = rest.IndexOf(' '); if (sp > 0) rest = rest.Substring(0, sp);
        return rest == "" ? null : rest;
    }
    public const string VisibleLabel = "보이는 채집 대상 ";
    // 재실기 고칠 것 2: a wall in view whose stand tile is not reachable and that is not a goal item (never a goal way)
    public const string WallLabel = "보이는 벽 ";
    // Targets that may still be offered (not known dead ends).
    public int OfferableCount { get { int n = 0; foreach (var t in targets.Values) if (!IsExcluded(t.Key)) n++; return n; } }
    // Per goal item: the offerable targets of a branch that lead to it.
    public Dictionary<string, int> GoalWays(string branch, ICollection<string> skipKeys = null)
    {
        var res = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in targets.Values)
        {
            if (t.Branch != branch || IsHidden(t.Key) || skipKeys != null && skipKeys.Contains(t.Key)) continue;
            string g = GoalItemOf(t); if (g == null) continue;
            res.TryGetValue(g, out int n); res[g] = n + 1;
        }
        return res;
    }
    public ExpeditionQuery(string owner = "", string world = "", int goalRevision = 0)
    {
        Owner = owner; World = world; GoalRevision = goalRevision;
    }
    public void Add(string key, string branch, string item, int x, int y, string description, object source = null, string sourceKind = "", IReadOnlyList<string> yields = null, bool toolShort = false)
    {
        if (string.IsNullOrEmpty(key)) throw new ArgumentException("A target needs its stable candidate key", nameof(key));
        if (branch != "gather" && branch != "travel") throw new ArgumentException("Unknown expedition branch", nameof(branch));
        if (!targets.ContainsKey(key)) targets.Add(key, new ExpeditionTarget(key, branch, item ?? "", x, y, description ?? key, source, sourceKind, yields, toolShort));
    }
    public bool Contains(string key) => key != null && targets.ContainsKey(key);
    public ExpeditionTarget Find(string key) => key != null && targets.TryGetValue(key, out var t) ? t : null;
}

// 사실 수정 2026-11-09 (재실기 #333·#342·#468·#470): the resume choice repeated the suspended choice's own description,
// written when that choice was built (e.g. "시설로 가기 — … 화면 밖 … 아는 길 38칸" while the AI stood 2 tiles from the
// furnace, which the live options showed). The text now says how old that description is, and a walk whose stand tile
// the AI already reached is not offered again (the live options at the target say the state now). 검수 고칠 것-1: the age
// counts from when the original work was chosen (its description is from then), kept across a resume.
// Structured resume target carrying only typed fields (no stale candidate wording).
public sealed class ResumeTarget
{
    public string Kind = "";
    public string Key = "";
    public string Label = "";
    public string Item = "";
    public bool HasTile;
    public int X;
    public int Y;
    public bool DigWall;
    public int Count;
    public float ChosenAt;
}

public static class ExpeditionResumeText
{
    public const float ArrivedTiles = 1.5f;
    public static string Desc(ResumeTarget target, WayValue? way, float ageSec)
    {
        if (target == null) return "";
        string where = target.HasTile ? $" @({target.X},{target.Y})" : "";
        string wayPart = way.HasValue ? ", 지금 기준 " + WayWords.Describe(way.Value) : target.HasTile ? ", 지금 길 모름" : "";
        return $"원작업 재개 — {target.Label}{where} ({Age(ageSec)} 전 보류{wayPart}). 이미 처리한 대상은 실제 상태를 다시 확인. 원래 부탁·누적량 유지.";
    }
    public static bool WalkArrived(string kind, bool digWall, int tx, int ty, float px, float py)
    {
        if (kind != "dig" || digWall) return false;
        float dx = tx - px, dy = ty - py;
        return Math.Sqrt(dx * dx + dy * dy) <= ArrivedTiles;
    }
    static string Age(float s) { long n = (long)Math.Max(0, Math.Round(s)); return n < 60 ? $"{n}초" : $"{n / 60}분 {n % 60}초"; }
}

// 선택지 사실 결함 ②③⑧ (2026-11-10, 진단 work/2026-11/2026-11-10-선택지사실-진단/diagnosis.md 결함 2·5·7·9): the
// expedition line and the goal line say when a fact was true and what a count counts.
public static class ExpeditionReportText
{
    static string Age(float s) { long n = (long)Math.Max(0, Math.Round(s)); return n < 60 ? $"{n}초" : $"{n / 60}분 {n % 60}초"; }
    // ② the upper LLM's last reason: its age, and when the step changed since, the step it was given for
    public static string Guidance(string why, float ageSec, bool sameStep, string thenStep)
    {
        if (string.IsNullOrEmpty(why)) return "";
        return sameStep ? $"({Age(ageSec)} 전 상위 판단, 수치는 그때 기준) {why}"
            : $"({Age(ageSec)} 전 앞 단계 '{thenStep}' 때의 상위 판단 — 지금 단계 아님, 수치는 그때 기준) {why}";
    }
    public static string Resume(ResumeTarget target, WayValue? way, float ageSec)
    {
        if (target == null) return "현재 작업 맥락 유지";
        string where = target.HasTile ? $" @({target.X},{target.Y})" : "";
        string wayPart = way.HasValue ? ", 지금 기준 " + WayWords.Describe(way.Value) : target.HasTile ? ", 지금 길 모름" : "";
        return $"{target.Label}{where} ({Age(ageSec)} 전 보류{wayPart})";
    }
    // ③ the work records: the current step first ("지금:"), the finished ones only by their count
    public static string Work(string currentText, IList<(string goal, long acquired, int count)> earlier)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(currentText)) parts.Add("지금: " + currentText);
        foreach (var e in earlier) parts.Add($"지난 단계 {e.goal}: 확보 {e.acquired}/{e.count}");
        return string.Join(" / ", parts);
    }
}
