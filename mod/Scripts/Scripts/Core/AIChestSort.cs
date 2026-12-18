// 기지 공용 상자 분류 정리 K1 (2026-11-15, work/2026-11/2026-11-15-상자분류정리/design.md 개정 3 · 7-2 K1): the pure rules only —
// no game connection, nothing calls them yet (K3 · K4 · K5 · K7 hook them behind chestsort.on). The base test is a function
// (Func<int,int,bool> inBase, InBase single definition); no basestock type is used, so this compiles on f1e55448.
//   1-2   Group(ItemFacts): the six groups (장비 → 음식 → 광물 → 블록 → 재료 → 설치물), None only when the facts were not read
//   2-2   Bundles(k) for k < 6, Pair(g), Assign: the first roles (k < 6 bundles, k ≥ 6 majority), only on a fresh table of Live rows
//   2-3   OnAdded (the placing member's g, a bundle split, else spare) · OnRemoved (second → first, pair, spare → 설치물 → most free) ·
//         TakeSpare (overflow / an empty spare given g)
//   2-4   ScopeOf: Full (main base) · CapOnly (outpost) · None
//   3-1   PlaceAllowed (+ WantOf, ChestPlacingBoard '놓는 중 1개', ChestPlaceHold, LaterPlaces): place / craft one more chest or not
//   4-2   RoleRank / RoleOrder: ranks 0..5 (an item of no group from 5), keep never
//   4-3   Expand (a store step into item × chest steps, count / keep split, 8 steps), RouteText (the store: event line)
//   5     Plan (what one sort trip takes), SortMemo (ping-pong 10 min), SortLease (one sorter per base, 60 s), Audit (SORT-AUDIT)
//   6     RuleLine (the team.base rule line, only when on and Full)
// 안 쓰는 물건 정리 X3 (2026-11-17-안쓰는물건정리 design.md 3장, 묶음 ②): [안 씀] — a keep chest marked Unused (Keep stays true, so every keep
// rule holds: never a deposit / sort target, not counted as empty). Read as [안 씀] only while ChestRoleTable.UnusedOn (unused active); off it
// is a [뺌] chest and the mark is only kept (saved again, 3-5). On: its gear is always in place, any other item is misplaced (K7 moves it out),
// a gear store naming it goes there (Expand), the audit says its gear apart, the rule line tells what it is (Q8)
using System;
using System.Collections.Generic;
using System.Text;

public static class ChestGroup
{
    public const int None = 0, Mineral = 1, Block = 2, Material = 3, Food = 4, Gear = 5, Placeable = 6, Count = 6;
    static readonly string[] _name = { "분류 없음", "광물", "블록", "재료", "음식", "장비", "설치물" };
    static readonly string[] _short = { "없음", "광물", "블록", "재료", "음식", "장비", "설치" };
    public static string Name(int g) => g >= 0 && g <= Count ? _name[g] : "?";
    public static string Short(int g) => g >= 0 && g <= Count ? _short[g] : "?";
}

// ObjectCategoryTag numbers (D\Pug.Base\ObjectCategoryTag.cs; the game side checks them against the enum, /ai sort facts)
public static class ChestTags
{
    public const int Wood = 2, Stone = 3, Ore = 11, Seed = 16, PetEgg = 28, Sand = 29;
    public static bool Has(ulong mask, int tag) => tag >= 0 && tag < 64 && (mask & (1UL << tag)) != 0;
}

// 1-1: what the game says of one item (read by AIChestSortFacts on the game side, or from a kgdump row in core-tests)
public struct ItemFacts
{
    public bool Known;            // the item's ObjectInfo was read
    public string Name;           // ObjectID name (the last aid only)
    public int ObjectType, TileType;
    public ulong Tags; public bool TagsKnown;   // the prefab's ObjectCategoryTagsCD.tagsBitMask
    public bool IsSeed, Heals, SmeltIn, SmeltOut, IsChest, IsStation, IsExplosive;
    public int Stack;             // stack size (1 = does not stack)
}

public enum ChestSortScope { None, CapOnly, Full }

// one base chest as the table knows it (the row type of K1; K5 maps basestock rows to it)
public sealed class SortChest
{
    public string Key = ""; public int X, Y;
    public bool Opened = true, Live = true;   // contents seen; the table row is Live (not a Seed row from memory)
    public bool NearStation, NearPot;         // within the button's 10 tiles of a processing / crafting station; beside a cooking pot
    public int Slots = 18, Free = 18;
    public long ChangedMs;                    // K4 (5-4): the read time its contents were last seen to change (0: not seen to change)
    public Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);
    public int Has(string item) => item != null && Items.TryGetValue(item, out int n) ? n : 0;
    public bool Empty { get { if (!Opened) return false; foreach (var kv in Items) if (kv.Value > 0) return false; return true; } }
}

// 2-1: one chest's role — its rank in each group (0 = not that group); none = spare (여분); Keep = left out by the host
public sealed class ChestRole
{
    public readonly int[] R = new int[ChestGroup.Count + 1];
    public bool Keep; public string By = "code"; public long Unix;
    public bool Unused;   // 안 쓰는 물건 정리 X3: [안 씀] (with Keep; read only while ChestRoleTable.UnusedOn)
    public bool Has(int g) => g >= 1 && g <= ChestGroup.Count && R[g] > 0;
    public bool Spare { get { if (Keep) return false; for (int g = 1; g <= ChestGroup.Count; g++) if (R[g] > 0) return false; return true; } }
    public int First { get { for (int g = 1; g <= ChestGroup.Count; g++) if (R[g] > 0) return g; return 0; } }
}

// 2-1: the roles of one base's chests (K4 keeps one per base in chest-roles.json)
public sealed class ChestRoleTable
{
    public readonly Dictionary<string, ChestRole> Map = new Dictionary<string, ChestRole>(StringComparer.Ordinal);
    public bool Assigned;   // the first roles were made (k = 1 too: no roles, nothing sorted)
    // K4 (2-3): every chest key the roles last saw at the base (spares too — a spare has no Map entry), so a new / gone row is known
    public readonly HashSet<string> Seen = new HashSet<string>(StringComparer.Ordinal);
    public ChestRole Get(string key) => key != null && Map.TryGetValue(key, out var r) ? r : null;
    public ChestRole Of(string key) { var r = Get(key); if (r == null) { r = new ChestRole(); Map[key] = r; } return r; }
    public bool Keep(string key) => Get(key)?.Keep == true;
    // 안 쓰는 물건 정리 X3 (design 3-1 · 3-5): unused active — set by the game side every second (AITestSwitches.Refresh); core-tests set it.
    // Off: an Unused row is a plain keep chest ([뺌]), its mark kept for the next on
    public static bool UnusedOn;
    public bool IsUnused(string key) => UnusedOn && Get(key) is ChestRole r && r.Keep && r.Unused;
    // the [안 씀] chests' keys in their label order (ordinal key); none while off
    public List<string> UnusedKeys()
    {
        var l = new List<string>(); if (!UnusedOn) return l;
        foreach (var kv in Map) if (kv.Value.Keep && kv.Value.Unused) l.Add(kv.Key);
        l.Sort(StringComparer.Ordinal); return l;
    }
    public bool Spare(string key) { var r = Get(key); return r == null || r.Spare; }
    public int Rank(string key, int g) { var r = Get(key); return r != null && g >= 1 && g <= ChestGroup.Count ? r.R[g] : 0; }
    public bool Roled { get { foreach (var kv in Map) if (!kv.Value.Keep) for (int g = 1; g <= ChestGroup.Count; g++) if (kv.Value.R[g] > 0) return true; return false; } }
    public int MaxRank(int g) { int m = 0; foreach (var kv in Map) if (!kv.Value.Keep && kv.Value.R[g] > m) m = kv.Value.R[g]; return m; }
    // the report's word for a chest: [광물], [광물2], [광물·블록] (a bundle), [뺌], 여분
    public string Label(string key) => RoleOf(key).Text;
    // the chest's role as a value: spare, left out, [안 씀] and its place among them, or its groups and the last group's rank
    public ChestRoleFact RoleOf(string key)
    {
        var r = Get(key);
        if (r == null || r.Spare) return ChestRoleFact.Spare;
        if (r.Keep) return IsUnused(key) ? ChestRoleFact.UnusedAt(UnusedKeys().IndexOf(key) + 1) : ChestRoleFact.Keep;   // X3: [안 씀], [안 씀2] …
        var groups = new List<int>(); int rank = 1;
        for (int g = 1; g <= ChestGroup.Count; g++) if (r.R[g] > 0) { groups.Add(g); rank = r.R[g]; }
        return ChestRoleFact.Groups(groups, rank);
    }
}

public enum ChestRoleKind { None = 0, Spare = 1, Keep = 2, Unused = 3, Groups = 4 }

// A chest's role as the table gave it at that time. None: no role word (no roles, not a sorted base); the rest render as ChestRoleTable.Label.
public sealed class ChestRoleFact
{
    private static readonly IReadOnlyList<int> NoGroups = Array.AsReadOnly(new int[0]);
    public static readonly ChestRoleFact None = new ChestRoleFact(ChestRoleKind.None, 0, null, 1);
    public static readonly ChestRoleFact Spare = new ChestRoleFact(ChestRoleKind.Spare, 0, null, 1);
    public static readonly ChestRoleFact Keep = new ChestRoleFact(ChestRoleKind.Keep, 0, null, 1);

    public ChestRoleKind Kind { get; }
    public int UnusedNo { get; }                 // Unused: its place among the [안 씀] chests (1 = the first)
    public IReadOnlyList<int> GroupList { get; } // Groups: the groups it holds, in group order
    public int Rank { get; }                     // Groups: the rank of the last group (shown when it holds one group)

    private ChestRoleFact(ChestRoleKind kind, int unusedNo, IList<int> groups, int rank)
    {
        Kind = kind;
        UnusedNo = unusedNo;
        if (groups == null || groups.Count == 0) GroupList = NoGroups;
        else { var copy = new int[groups.Count]; groups.CopyTo(copy, 0); GroupList = Array.AsReadOnly(copy); }
        Rank = rank;
    }

    public static ChestRoleFact UnusedAt(int no) => new ChestRoleFact(ChestRoleKind.Unused, no, null, 1);
    public static ChestRoleFact Groups(IList<int> groups, int rank) => new ChestRoleFact(ChestRoleKind.Groups, 0, groups, rank);
    public static ChestRoleFact Group(int group, int rank = 1) => Groups(new[] { group }, rank);

    public string Text
    {
        get
        {
            switch (Kind)
            {
                case ChestRoleKind.Spare: return "여분";
                case ChestRoleKind.Keep: return "[뺌]";
                case ChestRoleKind.Unused: return UnusedNo <= 1 ? "[안 씀]" : $"[안 씀{UnusedNo}]";
                case ChestRoleKind.Groups:
                {
                    var parts = new string[GroupList.Count];
                    for (int i = 0; i < GroupList.Count; i++) parts[i] = ChestGroup.Name(GroupList[i]);
                    return "[" + string.Join("·", parts) + (parts.Length == 1 && Rank > 1 ? Rank.ToString() : "") + "]";
                }
                default: return "";
            }
        }
    }
}

// 3-4 / 3-1: what one place (or craft) of a chest is asked with
// 검수 review-k12 A3: Stack is the item's stack size (ItemFacts.Stack from the game side's facts reader); 0 = not given → counted as 1 (only free slots are room)
public sealed class ChestWant { public string Item = ""; public int Group; public int N; public int Stack; }
// 가방 남김 기본값 후속 (review.md 중요-1): a chest known to hold a chest item, as the game reads it (AIChestSort.StoredOk)
public sealed class StoredChestRow { public string Item = ""; public int X, Y, N, MayTake; public bool InMain, NoRoute, HostUsing; }
public sealed class ChestPlaceFacts
{
    public bool IsChest, Host, Test, Craft, InBase;
    public bool Widen;                      // 기지 넓히기 1차 X5 (plan-6 HEAD 덧붙임 ②): the widen store asks (want = the dug blocks to put in)
    public int Count;                       // the asked count (the goal's / the step's)
    public string Item = "InventoryChest";
    public List<SortChest> Chests = new List<SortChest>();   // the base's chests (the table's rows inside InBase)
    public ChestRoleTable Roles;            // null or no roles = a base with no roles (outpost, a one-chest main base, K3 before K4)
    public List<ChestWant> Want = new List<ChestWant>();      // WantOf: the later store steps, else the bag's surplus (no gear)
    public int Placing;                     // another member's '놓는 중 1개' at this base (counted as one empty chest)
    public bool TableLive;                  // design 3-1 / 8-1 17a (HEAD 결정): the base's table read, not stale, every row Live — else the check passes
    public string BaseId = "";
    // 안 쓰는 물건 정리 X7a (design 3-3, 결정 Q5 (a)): the 안씀 pieces waiting at this base for room (UnusedWaitBoard; 0 with chest sorting inactive) — no
    // [안 씀] chest with room and no empty chest: one chest may be placed, and it becomes [안 씀] (Group AIUnusedMove.PlacedMark)
    public int UnusedWaiting;
    public bool Roled => Roles != null && Roles.Roled;
}
public sealed class ChestPlaceDecision
{
    public bool Allow = true; public bool Checked;   // Checked: a chest inside a base was judged (else nothing changes)
    public bool Pass;                                // 17a: a chest in a base whose table is not Live yet — allowed unchecked, the count as asked
    public int Count; public int Group = -1;         // Count 0 or 1 when Checked; Group: the new chest's role (-1 none)
    public string Assign;                            // an empty spare given the wanted group (its key), or null
    public int AssignGroup = -1;                     // review-k12 C9: the group the Assign spare gets (Group is only the new chest's role)
    public string Why = "", Log = "";
    public ChestSkipNote Fact;
    public int Empty, Unknown;
    public string BaseId = "";                       // K3: the base judged (ChestPlaceFacts.BaseId; "" when nothing was judged)
}

// 4-3: one store step (LLM or host) to be put into role chests
public sealed class StoreAsk
{
    public string Item;          // null / "" = no item named (every storable); with Slot ≥ 0 the item of that bag slot
    public int Slot = -1;        // 검수 review2 B'2: a store naming a bag slot
    public int Count;            // 0 = none given
    public int Keep = -1;        // -1 = none given (count and keep may both be given: both hold, 검수 review2 새2)
    public string Named = "";    // the original where (chest:… / base / "")
    public string NamedKey;      // the chest key the where named, or null
    public bool ForceUnused;     // true when the original store targeted an [안 씀] chest (preserved across avoid/re-expansions)
}
// 검수 review2 B'3: what a store may put — the game side's storable list (AIBase.Storable: no tools, weapons, food …), one row per bag
// slot, with its group and stack size (not the raw bag)
public sealed class StoreItem { public string Item = ""; public int N; public int Stack; public int Group; public int Slot = -1; }   // Stack 0 = not given → 1 (review-k12 A3)
public sealed class RouteStep { public string Item = ""; public int Count; public int Keep = -1; public int Slot = -1; public string Chest = ""; public int X, Y, Rank, Group; public ChestRoleFact Role = ChestRoleFact.None; public string Label => Role.Text; }
// 검수 review2 새3: why nothing was expanded — then the step must not run as a 'base' store (any chest, keep chests too): it ends blocked
// NoRoles (review-k12 B1): the roles not made yet, or a base with no roles (one chest): Expand makes none (the first roles are Assign's,
// once, by majority) — the old path, as NoTable
public enum ExpandStatus { Ok, NothingToStore, NoRoom, NoTable, NoRoles }
// review-k12 B2 (design 4-3-2 2 · 8-1 26): what the step-start gate does with an ExpandResult
public enum ExpandNext { Run, OldPath, Blocked, Done }
public sealed class ExpandResult
{
    public ExpandStatus Status = ExpandStatus.Ok;
    public List<RouteStep> Steps = new List<RouteStep>();
    public bool Unchanged;                                   // one chest, one share, the chest named: not expanded
    public List<string> Over = new List<string>();           // items past the 8-step cap (not put by this store)
    public Dictionary<string, int> Left = new Dictionary<string, int>(StringComparer.Ordinal);   // what no chest takes (stays in the bag)
    // NoRoom: the chests the first item no chest takes would go to by the roles, all full by the table (their rank order, FullAtMax at
    // most) and how many there are — the blocked words name them
    public List<(int x, int y, ChestRoleFact role)> FullAt = new List<(int x, int y, ChestRoleFact role)>(); public int FullAtAll;
    public const int FullAtMax = 3;
    // K5 (review-k12 B5): what the caps (3 chests an item, 8 steps) left of an item while a chest still had room — not 'no room'; the
    // caller expands it once more after the steps (재검수 B'4), as Over
    public Dictionary<string, int> Capped = new Dictionary<string, int>(StringComparer.Ordinal);
    public List<(string key, int g)> RoleChanges = new List<(string key, int g)>();   // 검수 review2 새1: spares a share made g's next chest (the caller saves them when the put is confirmed)
    public string Named = ""; public string NamedKey; public ChestRoleFact NamedRole = ChestRoleFact.None;   // the named chest's role as the table gave it
    public string NamedLabel => NamedRole.Text;
    // Run: start the steps · OldPath (NoTable / NoRoles): the step as it was, its where as named, no event (HEAD 결정) · Blocked (NoRoom):
    // the step ends blocked, never as a 'base' store · Done (NothingToStore): the step is done
    public ExpandNext Next => AIChestSort.NextOf(this);
    // 안 쓰는 물건 정리 X7a (HEAD 결정, impl-2 넣기 위험): a gear store named into [안 씀] found no [안 씀] chest with room — NoRoom says so
    public bool UnusedFull;
    public string Why => Status == ExpandStatus.NothingToStore ? "넣을 것 없음" : Status == ExpandStatus.NoRoom ? (UnusedFull ? "넣을 상자 없음 — [안 씀] 상자에 자리 없음" : "넣을 상자 없음 — 용도·넘침 상자 모두 가득(표)")
        : Status == ExpandStatus.NoTable ? "상자 표 없음 — 지목대로" : Status == ExpandStatus.NoRoles ? "상자 용도 없음 — 지목대로" : "";
}

// 5: one sort trip — out of one chest, the misplaced stacks whose role chest has room
public sealed class SortTake { public string Item = ""; public int N, Slots, Group; public string To = "";
    public int Slot = -1, Variation = -1, Dur = -1; public string GearKey = "";   // 안 쓰는 물건 정리 X7b (5-2): a marked piece's chest slot and the three (-1: a plain take by name)
}
public sealed class SortMove { public string From = ""; public List<SortTake> Takes = new List<SortTake>(); public int Misplaced; public string Why = "";
    public int UnusedNoRoom;   // 안 쓰는 물건 정리 X7b: marked pieces with no [안 씀] room
    public int MineSkipped, NearSkipped;   // review-k7b N1: misplaced slots left for another member (a gear kind I have in hand) / for later (an enemy near)
}
public sealed class SortPlanFacts
{
    public List<SortChest> Chests = new List<SortChest>(); public ChestRoleTable Roles;
    public Func<string, int> GroupOf, StackOf;
    public int BagFree; public float FromX, FromY; public long NowMs;
    public HashSet<string> SkipChests = new HashSet<string>(StringComparer.Ordinal);   // 5-4: others' plan wheres, takes in flight, host change < 30 s, open by others
    public HashSet<string> SkipPairs = new HashSet<string>(StringComparer.Ordinal);    // 5-4: "chestKey|item" with a deposit-for / backed share there
    public SortMemo Memo;
    public bool NoGear;   // K7 (5-1 · 검수 B10): a fight on or an enemy near — no gear is taken (FindWeapon would take a carried weapon)
    // K7 검수 review-k7 F1 · review-k7b N1: the gear kinds of the sorter's own that a carry could be mistaken for — a weapon / tool in its hand
    // or its chosen hand, and other gear (armor, accessories) in its bag; worn slots and a weapon / tool only in the bag are not (the carry
    // check counts the bag), so the gear every member has is still sorted
    public HashSet<string> MineGear = new HashSet<string>(StringComparer.Ordinal);
    // 안 쓰는 물건 정리 X7b (design 5-2): the main base's chest pieces marked 안씀 — carried into [안 씀] before any misplaced item (empty: as before)
    public List<GearMark> UnusedMarks = new List<GearMark>();
}
public sealed class SortAudit { public int Chests, Empty, Unknown, Misplaced; public readonly int[] ByRole = new int[ChestGroup.Count + 1];
    public readonly List<string> Unused = new List<string>();   // X3 (design 3-2 Audit): "x,y/<gear slots>" of each [안 씀] chest (left out of the rest)
}

public static partial class AIChestSort
{
    // ---------------------------------------------------------------- constants (design 10-3 H2 · H3 · H4)
    public const int Many = 6;                  // k ≥ 6: one first chest per group, the rest by majority
    public const int UnclassifiedFillPercent = 70; // unclassified/spare chest fill ratio below this blocks adding another chest
    public const long PlacingMs = 60_000;       // 2-3 '놓는 중 1개'
    public const long LeaseMs = 60_000;         // 5-4 one sorter per base
    public const long PingPongMs = 600_000;     // 5-3 the same (item, chest) not moved again within 10 min
    public const int TripSlots = 6, BagSpare = 2;   // 5-3 min(6 slots, bag free − 2)
    public const int ExpandCap = 8, ChestsPerItem = 3;   // 4-3-2
    public const int RouteTextMax = 100, RouteItems = 3;  // 4-3-5
    // K7 (5-3 · 5-4 · 5-7, design 10-3 H4): the sort's caps and rests
    public const int TripsPerIdle = 10, MinBagFree = 3;   // one idle work: 10 trips (or IdleCapMs); bag free < 3: no sort
    public const long IdleCapMs = 180_000, RestMs = 300_000, FailRestMs = 120_000;   // 3 min a idle work, then 5 min rest; 2 failures in a row: 120 s
    public const long HostQuietMs = 30_000;   // 5-4: a chest whose contents changed within 30 s with no member's put / take to explain it
    public const long ExplainMs = 6_000;      // a member's put / take this long before the read that saw the change explains it (2 s reads + lag)
    public const long FreshMs = 10_000;       // 5-7: the base's table read within 10 s
    public const float EnemyNearTiles = 12f;  // 5-1 (검수 B10): an enemy this near — no gear is taken

    // ---------------------------------------------------------------- 1-2 the groups
    public static bool IsGearType(int t) => t >= 100 && t <= 108 || t >= 500 && t <= 503 || t >= 600 && t <= 610 || t >= 1200 && t <= 1250 || t == 1600;
    public const int TypeNonUsable = 0, TypePlaceable = 800, TypeEatable = 1100, TypeValuable = 1300, TypeUnique = 1400;
    static bool NameOre(string n) => !string.IsNullOrEmpty(n) && (n.EndsWith("Ore", StringComparison.Ordinal) || n.EndsWith("Bar", StringComparison.Ordinal));
    static bool NameWood(string n) => !string.IsNullOrEmpty(n) && (n.EndsWith("Wood", StringComparison.Ordinal) || n.EndsWith("Plank", StringComparison.Ordinal));
    public static int Group(ItemFacts f)
    {
        if (!f.Known) return ChestGroup.None;
        int t = f.ObjectType;
        if (IsGearType(t)) return ChestGroup.Gear;                               // gear first (a fishing rod is gear)
        if (t == TypeEatable || f.IsSeed) return ChestGroup.Food;
        // 검수 review-k12 A1: wood / stone / sand and pet eggs before the smelt facts — TableSaw (Wood → Plank) and EggIncubator (egg →
        // cracked egg) are ProcessResources stations too, so a smelt fact alone never makes them minerals (SmeltSets narrows it as well)
        if (t == TypeNonUsable && ChestTags.Has(f.Tags, ChestTags.PetEgg)) return ChestGroup.Material;
        if (t == TypeNonUsable && (ChestTags.Has(f.Tags, ChestTags.Wood) || ChestTags.Has(f.Tags, ChestTags.Stone) || ChestTags.Has(f.Tags, ChestTags.Sand) || NameWood(f.Name))) return ChestGroup.Block;
        if (t == TypeNonUsable && (f.SmeltIn || f.SmeltOut || ChestTags.Has(f.Tags, ChestTags.Ore) || NameOre(f.Name))) return ChestGroup.Mineral;
        if (t == TypePlaceable && f.TileType != 0) return ChestGroup.Block;
        if (t == TypeNonUsable || t == TypeValuable || t == TypeUnique) return ChestGroup.Material;
        return ChestGroup.Placeable;
    }

    // 검수 review-k12 A1: the smelt facts only from the ProcessResources stations that smelt ore — a station counts when one of its
    // recipes takes an item of the ore tile type (TileType.ore 129: CopperOre … RelluciteOre in the game). The game's seven
    // (Player.log SMELT catalog): Furnace · SmelterKiln · FuryForge count; TableSaw (Wood tt 131 → Plank), EggIncubator (eggs tt 0),
    // GlassSmelter (no input), SantasLittleHelper do not.
    public const int TileOre = 129;
    public sealed class ProcessRecipe { public string Output = ""; public List<(string item, int tileType)> Inputs = new List<(string, int)>(); }
    public static void SmeltSets(IEnumerable<IList<ProcessRecipe>> stations, ISet<string> ins, ISet<string> outs)
    {
        if (stations == null) return;
        foreach (var st in stations)
        {
            if (st == null) continue;
            bool ore = false;
            foreach (var r in st) if (r != null) foreach (var i in r.Inputs) if (i.tileType == TileOre) ore = true;
            if (!ore) continue;
            foreach (var r in st)
            {
                if (r == null) continue;
                outs?.Add(r.Output);
                foreach (var i in r.Inputs) ins?.Add(i.item);
            }
        }
    }

    // ---------------------------------------------------------------- 2-2 · 2-3 bundles and pairs
    static readonly int[][][] _bundles =
    {
        null, null,
        new[] { new[] { 1, 2, 3 }, new[] { 4, 5, 6 } },
        new[] { new[] { 1, 2, 3 }, new[] { 4 }, new[] { 5, 6 } },
        new[] { new[] { 1, 3 }, new[] { 2 }, new[] { 4 }, new[] { 5, 6 } },
        new[] { new[] { 1 }, new[] { 2 }, new[] { 3, 6 }, new[] { 4 }, new[] { 5 } },
    };
    // k = 1: null (no sort); 2..5: the bundle table; ≥ 6: one group each
    public static int[][] Bundles(int k)
    {
        if (k >= 2 && k < Many) return _bundles[k];
        if (k < 2) return null;
        var all = new int[ChestGroup.Count][]; for (int g = 1; g <= ChestGroup.Count; g++) all[g - 1] = new[] { g }; return all;
    }
    // 광물↔블록, 재료↔설치물, 음식→설치물, 장비→설치물
    public static int Pair(int g) { switch (g) { case 1: return 2; case 2: return 1; case 3: return 6; case 6: return 3; case 4: case 5: return 6; default: return 0; } }

    public static int StackOrOne(int stack) => stack >= 1 ? stack : 1;   // review-k12 A3: a stack size not given is 1 (no room on stacks)
    public static int Slots(int n, int stack) { stack = Math.Max(1, stack); return n <= 0 ? 0 : (int)((n + (long)stack - 1) / stack); }
    static int Stack(Func<string, int> stackOf, string item) => stackOf == null ? 1 : StackOrOne(stackOf(item));   // review-k12 A3: not given = 1
    public static int GroupSlots(SortChest c, int g, Func<string, int> groupOf, Func<string, int> stackOf)
    {
        int s = 0; if (c == null) return 0;
        foreach (var kv in c.Items) if (kv.Value > 0 && (groupOf?.Invoke(kv.Key) ?? 0) == g) s += Slots(kv.Value, Stack(stackOf, kv.Key));
        return s;
    }
    public static int UsedSlots(SortChest c, Func<string, int> stackOf)
    {
        int s = 0; if (c == null) return 0;
        foreach (var kv in c.Items) if (kv.Value > 0) s += Slots(kv.Value, Stack(stackOf, kv.Key));
        return s;
    }
    static bool Near(SortChest c, int[] groups)
    {
        foreach (int g in groups)
        {
            if ((g == ChestGroup.Mineral || g == ChestGroup.Material || g == ChestGroup.Block) && c.NearStation) return true;
            if (g == ChestGroup.Food && c.NearPot) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- 2-2 the first roles
    // rows: the base's table rows (inside InBase); fresh: the table was read and is not stale. Null when not fresh or any row is not
    // Live (검수 B5: a Seed row would make a filled chest a spare). prior: its keep marks are kept (keep chests are not counted, k).
    public static ChestRoleTable Assign(IList<SortChest> rows, bool fresh, ChestRoleTable prior, Func<string, int> groupOf, Func<string, int> stackOf, long unix = 0)
    {
        if (!fresh || rows == null) return null;
        foreach (var c in rows) if (c == null || !c.Live) return null;
        var t = new ChestRoleTable { Assigned = true };
        var chests = new List<SortChest>();
        foreach (var c in rows)
        {
            if (prior != null && prior.Keep(c.Key)) { var k = t.Of(c.Key); k.Keep = true; k.Unused = prior.Get(c.Key).Unused; k.By = prior.Get(c.Key).By; k.Unix = prior.Get(c.Key).Unix; continue; }   // X3 (검수 B1): Unused kept too
            chests.Add(c);
        }
        int n = chests.Count;
        var bundles = Bundles(n);
        if (bundles == null) return t;   // k ≤ 1: no roles
        // (chest, bundle) pairs by the slots the bundle's groups take in the chest, greedy from the biggest; ties: near the station /
        // pot for its groups, more slots, key order, bundle order
        var pairs = new List<(SortChest c, int b, int slots)>();
        foreach (var c in chests) for (int b = 0; b < bundles.Length; b++)
            {
                int s = 0; foreach (int g in bundles[b]) s += GroupSlots(c, g, groupOf, stackOf);
                pairs.Add((c, b, s));
            }
        pairs.Sort((x, y) =>
        {
            int d = y.slots.CompareTo(x.slots); if (d != 0) return d;
            d = Near(y.c, bundles[y.b]).CompareTo(Near(x.c, bundles[x.b])); if (d != 0) return d;
            d = y.c.Slots.CompareTo(x.c.Slots); if (d != 0) return d;
            d = string.CompareOrdinal(x.c.Key, y.c.Key); if (d != 0) return d;
            return x.b.CompareTo(y.b);
        });
        var takenC = new HashSet<string>(StringComparer.Ordinal); var takenB = new HashSet<int>();
        // first the pairs with content, then the bundles with none of their items anywhere get an empty chest (same order)
        foreach (var p in pairs)
        {
            if (p.slots <= 0 || takenC.Contains(p.c.Key) || takenB.Contains(p.b)) continue;
            Give(t, p.c.Key, bundles[p.b], 1, unix); takenC.Add(p.c.Key); takenB.Add(p.b);
        }
        foreach (var p in pairs)
        {
            if (takenB.Contains(p.b) || takenC.Contains(p.c.Key) || !p.c.Empty) continue;
            Give(t, p.c.Key, bundles[p.b], 1, unix); takenC.Add(p.c.Key); takenB.Add(p.b);
        }
        if (n < Many)
        {
            // k < 6: every chest gets a bundle — a chest left (it had content of none of the bundles left) takes one in the same order
            foreach (var p in pairs)
            {
                if (takenB.Contains(p.b) || takenC.Contains(p.c.Key)) continue;
                Give(t, p.c.Key, bundles[p.b], 1, unix); takenC.Add(p.c.Key); takenB.Add(p.b);
                ContentFirst(t, p.c, chests, groupOf, stackOf, unix);   // 실기 live-result C4: its own content's group first
            }
            return t;
        }
        // k ≥ 6, rule 2: a chest with content where one group takes at least half of its used slots → that group's next chest
        var next = new List<(SortChest c, int g, int slots)>();
        foreach (var c in chests)
        {
            if (takenC.Contains(c.Key)) continue;
            int used = UsedSlots(c, stackOf); if (used <= 0) continue;   // rule 4: empty → spare
            int bestG = 0, best = 0;
            for (int g = 1; g <= ChestGroup.Count; g++) { int s = GroupSlots(c, g, groupOf, stackOf); if (s > best) { best = s; bestG = g; } }
            if (bestG > 0 && best * 2 >= used) next.Add((c, bestG, best));   // else rule 3: mixed → spare
        }
        next.Sort((x, y) => { int d = x.g.CompareTo(y.g); if (d != 0) return d; d = y.slots.CompareTo(x.slots); return d != 0 ? d : string.CompareOrdinal(x.c.Key, y.c.Key); });
        foreach (var x in next) Give(t, x.c.Key, new[] { x.g }, t.MaxRank(x.g) + 1, unix);
        return t;
    }
    // 실기 live-result C4 (2026-11-16; 2-2 k < 6 says nothing of a chest whose content's bundle another chest took): a chest given a bundle
    // none of its content is in takes its biggest content group too — from the chest holding that group first, when that chest holds less of
    // it and keeps another group (never left with no role). CopperOre 30 · TinOre 10 in -85,38 beside the blocks of -83,38: [광물] moves to
    // -85,38 ([광물·장비·설치물]), -83,38 keeps [블록·재료] — nothing misplaced
    static void ContentFirst(ChestRoleTable t, SortChest c, List<SortChest> chests, Func<string, int> groupOf, Func<string, int> stackOf, long unix)
    {
        int bestG = 0, best = 0;
        for (int g = 1; g <= ChestGroup.Count; g++) { int s = GroupSlots(c, g, groupOf, stackOf); if (s > best) { best = s; bestG = g; } }
        if (bestG == 0 || t.Rank(c.Key, bestG) > 0) return;
        SortChest d = null; foreach (var o in chests) if (o.Key != c.Key && t.Rank(o.Key, bestG) == 1 && !t.Keep(o.Key)) { d = o; break; }
        if (d == null || GroupSlots(d, bestG, groupOf, stackOf) >= best) return;
        int others = 0; var dr = t.Of(d.Key); for (int g = 1; g <= ChestGroup.Count; g++) if (g != bestG && dr.R[g] > 0) others++;
        if (others == 0) return;
        dr.R[bestG] = 0; var cr = t.Of(c.Key); cr.R[bestG] = 1; cr.By = "code"; cr.Unix = unix;
    }
    static void Give(ChestRoleTable t, string key, int[] groups, int rank, long unix)
    {
        var r = t.Of(key); foreach (int g in groups) r.R[g] = rank; r.By = "code"; r.Unix = unix;
    }

    // ---------------------------------------------------------------- 2-3 a chest appears / goes
    // a new chest (a new table row): placingG ≥ 1 (the member's '놓는 중' g, ChestPlacingBoard.Placed) → that group's next chest;
    // else while the base still has bundles (a chest with two or more groups) → the group taking the fewest slots in such a chest
    // moves to it; else spare. A table with no roles yet (k was 1) is assigned again (rows: all the base's rows, the new one included).
    public static ChestRoleTable OnAdded(ChestRoleTable t, IList<SortChest> rows, string key, int placingG, Func<string, int> groupOf, Func<string, int> stackOf, long unix = 0)
    {
        if (t == null || key == null) return t;
        if (t.Get(key) != null && !t.Spare(key)) return t;
        if (placingG >= 1 && placingG <= ChestGroup.Count)
        {
            var r = t.Of(key); r.R[placingG] = t.MaxRank(placingG) + 1; r.By = "놓기"; r.Unix = unix; return t;
        }
        if (!t.Roled)
        {
            var again = Assign(rows, true, t, groupOf, stackOf, unix);
            return again ?? t;
        }
        SortChest best = null; int bestG = 0, bestS = int.MaxValue;
        foreach (var c in rows)
        {
            var r = t.Get(c.Key); if (r == null || r.Keep || c.Key == key) continue;
            int n = 0; for (int g = 1; g <= ChestGroup.Count; g++) if (r.R[g] > 0) n++;
            if (n < 2) continue;
            for (int g = 1; g <= ChestGroup.Count; g++)
            {
                if (r.R[g] <= 0) continue;
                int s = GroupSlots(c, g, groupOf, stackOf);
                if (s < bestS || s == bestS && (g < bestG || g == bestG && string.CompareOrdinal(c.Key, best.Key) < 0)) { best = c; bestG = g; bestS = s; }
            }
        }
        if (best != null)
        {
            t.Of(best.Key).R[bestG] = 0;
            var nr = t.Of(key); nr.R[bestG] = 1; nr.By = "code"; nr.Unix = unix;
        }
        else t.Of(key);   // spare
        return t;
    }
    // a chest gone (the table row went): per group it had — the next chests move up; none left → the pair group's first chest takes it,
    // else a spare (empty first, then the most free), else the 설치물 first chest, else the chest with the most free slots.
    // rows: the base's rows left (the gone one not among them).
    public static ChestRoleTable OnRemoved(ChestRoleTable t, IList<SortChest> rows, string key, long unix = 0)
    {
        var gone = t?.Get(key); if (gone == null) return t;
        t.Map.Remove(key);
        if (gone.Keep) return t;
        var live = new List<SortChest>(); foreach (var c in rows ?? new List<SortChest>()) if (c != null && c.Key != key && !t.Keep(c.Key)) live.Add(c);
        for (int g = 1; g <= ChestGroup.Count; g++)
        {
            if (gone.R[g] <= 0) continue;
            var same = new List<SortChest>(); foreach (var c in live) if (t.Rank(c.Key, g) > 0) same.Add(c);
            if (same.Count > 0)
            {
                same.Sort((a, b) => { int d = t.Rank(a.Key, g).CompareTo(t.Rank(b.Key, g)); return d != 0 ? d : string.CompareOrdinal(a.Key, b.Key); });
                for (int i = 0; i < same.Count; i++) t.Of(same[i].Key).R[g] = i + 1;
                continue;
            }
            SortChest to = FirstOf(t, live, Pair(g));
            if (to == null)
            {
                foreach (var c in live) if (t.Spare(c.Key) && (to == null || c.Empty && !to.Empty || c.Empty == to.Empty && (c.Free > to.Free || c.Free == to.Free && string.CompareOrdinal(c.Key, to.Key) < 0))) to = c;
            }
            if (to == null) to = FirstOf(t, live, ChestGroup.Placeable);
            if (to == null) foreach (var c in live) if (to == null || c.Free > to.Free || c.Free == to.Free && string.CompareOrdinal(c.Key, to.Key) < 0) to = c;
            if (to == null) continue;
            var r = t.Of(to.Key); r.R[g] = 1; r.Unix = unix;
        }
        return t;
    }
    static SortChest FirstOf(ChestRoleTable t, List<SortChest> chests, int g)
    {
        if (g < 1) return null;
        SortChest best = null;
        foreach (var c in chests) { int r = t.Rank(c.Key, g); if (r > 0 && (best == null || r < t.Rank(best.Key, g))) best = c; }
        return best;
    }
    // 4-2 rank 3 / 3-1 rule 1: a spare becomes group g's next chest (false when it is not a spare)
    public static bool TakeSpare(ChestRoleTable t, string key, int g, long unix = 0)
    {
        if (t == null || key == null || g < 1 || g > ChestGroup.Count || !t.Spare(key)) return false;
        var r = t.Of(key); r.R[g] = t.MaxRank(g) + 1; r.By = "넘침"; r.Unix = unix; return true;
    }

    // ---------------------------------------------------------------- 2-4 the scope
    public static ChestSortScope ScopeOf(bool active, bool inMain, bool inOutpost) =>
        !active ? ChestSortScope.None : inMain ? ChestSortScope.Full : inOutpost ? ChestSortScope.CapOnly : ChestSortScope.None;

    // ---------------------------------------------------------------- 4-2 the deposit ranks
    public static int Room(SortChest c, string item, int stack) =>
        c == null ? 0 : AIShareClaims.Room(new ShareChestSpot { Opened = c.Opened, Free = c.Free, Slots = c.Slots, HasItem = c.Has(item) }, stack);
    // the rank of one chest for an item of group g (0..5), -1 = never (keep, seen with no room for it). sub orders within the rank:
    // the g chest's rank (0..2), the empty spare first (3), the pair chest's rank (4), the 설치물 chest first then ① has it ② opened ③ not (5).
    // anyRoom: the rank as if the chest had room (the chests an item would go to when all are full)
    public static int RoleRank(SortChest c, ChestRoleTable t, int g, string item, int stack, out int sub, bool anyRoom = false)
    {
        sub = 0;
        if (c == null || t != null && t.Keep(c.Key)) return -1;
        if (!anyRoom && Room(c, item, stack) <= 0) return -1;
        if (g >= 1 && g <= ChestGroup.Count && t != null)
        {
            int rg = t.Rank(c.Key, g);
            if (rg > 0)
            {
                sub = rg;
                if (c.Opened && c.Has(item) > 0) return 0;
                if (c.Opened) return 1;
                return 2;
            }
            if (t.Spare(c.Key)) { sub = c.Empty ? 0 : 1; return 3; }
            int rp = t.Rank(c.Key, Pair(g));
            if (rp > 0) { sub = rp; return 4; }
        }
        bool six = t != null && t.Rank(c.Key, ChestGroup.Placeable) > 0;
        sub = (six ? 0 : 10) + (c.Has(item) > 0 ? 0 : c.Opened ? 1 : 2);
        return 5;
    }
    // the chests in deposit order for one item (within the same role rank, healthy chests sort ahead of way-failed ones)
    public static List<(SortChest c, int rank)> RoleOrder(IList<SortChest> chests, ChestRoleTable t, int g, string item, int stack, float fromX, float fromY, bool anyRoom = false, Func<int, int, int> wayRank = null)
    {
        var l = new List<(SortChest c, int rank, int way, int sub, float d)>();
        if (chests != null) foreach (var c in chests)
            {
                int r = RoleRank(c, t, g, item, stack, out int sub, anyRoom); if (r < 0) continue;
                int w = wayRank != null ? wayRank(c.X, c.Y) : 0;
                l.Add((c, r, w, sub, (c.X - fromX) * (c.X - fromX) + (c.Y - fromY) * (c.Y - fromY)));
            }
        l.Sort((a, b) =>
        {
            int d = a.rank.CompareTo(b.rank); if (d != 0) return d;
            d = a.way.CompareTo(b.way); if (d != 0) return d;
            d = a.sub.CompareTo(b.sub); if (d != 0) return d;
            d = a.d.CompareTo(b.d); if (d != 0) return d;
            d = b.c.Free.CompareTo(a.c.Free); if (d != 0) return d;
            return string.CompareOrdinal(a.c.Key, b.c.Key);
        });
        return l.ConvertAll(x => (x.c, x.rank));
    }

    // ---------------------------------------------------------------- 3-1 place / craft one more chest
    // what the place would be for: the later store steps' items (gear too), else the bag's surplus without gear (검수 B7)
    public static List<ChestWant> WantOf(IList<ChestWant> laterStores, IList<ChestWant> bag)
    {
        var res = new List<ChestWant>();
        if (laterStores != null) foreach (var w in laterStores) if (w != null && w.N > 0) res.Add(w);
        if (res.Count > 0) return res;
        if (bag != null) foreach (var w in bag) if (w != null && w.N > 0 && w.Group != ChestGroup.Gear) res.Add(w);
        return res;
    }
    // 가방 남김 기본값 후속 (2026-11-24, impl.md 위험 3): the bag rows a new chest's want is read from (WantNow's surplus) leave the chest
    // items out — a chest item is placed, not put in a chest, so the chest about to be placed (and any other in the bag) asks for no room.
    // The tidy itself still puts them (TidyPlan over every row); only the place check's want drops them
    public static List<TidyItem> WantRows(IList<TidyItem> bag)
    {
        var res = new List<TidyItem>();
        if (bag != null) foreach (var t in bag) if (t != null && t.Kind != ShareKind.Chest) res.Add(t);
        return res;
    }
    // 가방 남김 기본값 후속 (2026-11-24, impl.md 위험 2): where a chest placed outside a plan comes from (the store goal's place line,
    // the widen store's new block chest) — the bag's; else, chest sorting on, one a base chest is known to hold (taken out, then placed);
    // else made. Off: the bag's, else made — as before (the on table puts chests away; the off table keeps them in the bag)
    public const string FromBag = "bag", FromChest = "take", FromCraft = "craft";
    public static string ChestFrom(int inBag, bool sortOn, bool storedKnown) => inBag > 0 ? FromBag : sortOn && storedKnown ? FromChest : FromCraft;
    // the label of a stored chest's take row (FromChest, the store goal's chest preparation): the bag surface keeps it (it drops the other
    // flat take rows), so the ① rules take it as their chest preparation row
    public const string StoredChestTakeLabel = "넣어 둔 상자 꺼내기";
    // the store goal's place line for the bag's chest: as the place check decides; a chest a store goal's chest preparation took out
    // (PrepChestMark) is placed though the check skips — the slot its take freed may hold the goal's own item by then, so the check finds
    // room — unless the base has an empty chest (or another member's chest on its way)
    public static bool PrepPlaceGo(ChestPlaceDecision d, bool takenOutForPrep) => d == null || !d.Checked || d.Allow || takenOutForPrep && d.Empty == 0;
    // 상자-후보-기지밖 (2026-11-25, work/2026-11/2026-11-25-기지밖상자-정체.md A, 사용자 결정): with chest sorting on, a store naming no chest
    // (where none / base) offers no chest outside every world base (the main base, the outposts) — neither a direct store in view nor a walk
    // to a remembered one: there it had no way to put (the flat store rows are off the choice surface, the chest errand takes the sorted
    // base's role chests only), so it walked and ended '넣을 상자 없음'. A store naming a chest or an area (chest:x,y / area:…) is as asked.
    // The chests are still remembered (and taken from). Off: every chest as before.
    public static bool StoreChestOffered(bool sortOn, bool namedWhere, bool inAnyBase) => !sortOn || namedWhere || inAnyBase;
    // bu02 결함 1a (2026-11-27): a store naming one chest (where chest:x,y) is offered that chest only — in view, as a walk, never another
    // remembered chest (its chest unreachable it walked to a chest outside the base and ended '넣을 상자 없음'); nor a chest placed or taken
    // out for it (a new chest is no chest of the goal). No chest named: every chest as before
    public static bool NamedChestOnly(bool namesChest, int nx, int ny, int x, int y) => !namesChest || nx == x && ny == y;
    // review-bu02fix 사소 4: the kept end of an errand to a chest counts for the goal's named chest by its tile (a where written
    // "chest:-87, 55" names the same chest as "chest:-87,55") and for the goal it started under only (sameGoal)
    public static bool NamedFailFor(bool failHas, int fx, int fy, bool sameGoal, bool whereNamesChest, int wx, int wy)
        => failHas && whereNamesChest && sameGoal && fx == wx && fy == wy;
    // a store's where names a chest or an area (not none, not the base words): StoreChestOffered's namedWhere
    public static bool StoreNamesPlace(string where, bool isBaseWhere) => !string.IsNullOrEmpty(where) && where != "null" && !isBaseWhere;
    // 상자-후보-기지밖 (E, 사용자 결정 "추천대로"): 'a base chest has room' for the store goal's take / place lines and ChestTarget — sorting on and
    // the roles deciding (AIShare.StoreRoledChests true): a role chest takes one of the bag's storable items, the chest items left out
    // (roledPicks > 0; a [장비·설치물] chest with free slots takes no material, so it is no room for them); else the old count (any base chest
    // that may have room). Off: the old count.
    public static bool BaseRoomForStore(bool sortOn, bool roledDecides, int roledPicks, bool oldRoom) => sortOn && roledDecides ? roledPicks > 0 : oldRoom;
    // review.md 중요-1 · 사소-4: a chest known to hold the chest item may be taken from only when it is in the main base, not found with no
    // route lately, not all of it held by another member's plan (ChestTakeAllowed > 0) and not open on the host's screen — one rule for the
    // store goal's take line, ChestTarget and the widen store (and the widen door step's known chests: the same filters as before)
    public static bool StoredOk(StoredChestRow r) => r != null && r.InMain && !r.NoRoute && r.MayTake > 0 && !r.HostUsing;
    // a chest whose way was not found lately may be taken from after the others (a past failure only orders): StoredOk but for the way
    public static bool StoredLater(StoredChestRow r) => r != null && r.NoRoute && r.InMain && r.MayTake > 0 && !r.HostUsing;
    // the source in order: the bag; sorting on → the first stored chest StoredOk passes that was not tried yet, then one StoredLater
    // passes (tried once too), else made (off: made)
    public static string ChestSource(int inBag, bool sortOn, IList<StoredChestRow> stored, ICollection<(int x, int y)> tried, out StoredChestRow pick)
    {
        pick = null;
        if (inBag > 0) return FromBag;
        if (sortOn && stored != null)
            for (int pass = 0; pass < 2; pass++)
                foreach (var r in stored)
                    if ((pass == 0 ? StoredOk(r) : StoredLater(r)) && (tried == null || !tried.Contains((r.X, r.Y)))) { pick = r; return FromChest; }
        return FromCraft;
    }
    // whether ChestSource takes from the chest of row r in its order (the take line's filter): not tried; StoredOk, or StoredLater when no
    // stored chest StoredOk passes that was not tried
    public static bool SourceTakes(StoredChestRow r, IList<StoredChestRow> stored, ICollection<(int x, int y)> tried)
    {
        if (r == null || tried != null && tried.Contains((r.X, r.Y))) return false;
        if (StoredOk(r)) return true;
        if (!StoredLater(r)) return false;
        if (stored != null) foreach (var s in stored) if (StoredOk(s) && (tried == null || !tried.Contains((s.X, s.Y)))) return false;
        return true;
    }
    // 3-1 + 안 쓰는 물건 정리 X7a (결정 Q5 (a), HEAD 결정 11-19 (나) · 고침 2 하-2): the base decision first, as before. Only when it skips (and
    // 안씀 pieces wait) the [안 씀] want is asked: every [안 씀] chest full (or none), no chest unseen and no chest [안 씀] could take empty (an
    // empty spare, or another member's chest on its way — an empty chest with a role is not counted: no role is taken away) → one chest, and
    // it becomes [안 씀] (Group PlacedMark). A place the base already allows (another role full) keeps its own role (its intent is not taken)
    public static int FillPercent(SortChest c)
    {
        if (c == null) return 0;
        int slots = Math.Max(1, c.Slots);
        int used = Math.Max(0, slots - Math.Max(0, c.Free));
        return Math.Min(100, (used * 100) / slots);
    }

    public static bool BelowFillThreshold(SortChest c, int percent = UnclassifiedFillPercent)
    {
        if (c == null) return false;
        int slots = Math.Max(1, c.Slots);
        int used = Math.Max(0, slots - Math.Max(0, c.Free));
        return used * 100 < slots * percent;
    }

    // Formats a chest craft/place judgement without internal prefixes so events, replies, and step end reasons share one text source.
    public static string FormatPlace(ChestSkipNote n)
    {
        if (n == null || n.IsSilent) return "";
        string who = n.Who == ChestPlaceWho.Host ? "호스트 요청 — " : n.Who == ChestPlaceWho.Test ? "시험 명령 — " : "";
        if (n.Kind == ChestPlaceEventKind.PlacingLost)
            return $"{who}place {n.Item} 건너뜀 — 다른 멤버가 이 기지에 상자를 놓는 중. 가방의 {n.Item}는 그대로 둠";
        if (n.Kind == ChestPlaceEventKind.Allowed)
        {
            string act = n.IsCraft ? "만듦" : "놓음";
            if (n.AllowKind == ChestAllowKind.UnusedWait)
                return $"{who}{n.Item} {n.Count}개 {act} — {(n.RoledEmpty > 0 ? $"빈 여분 없고(용도 있는 빈 상자 {n.RoledEmpty}개는 [안 씀]이 받지 않음)" : "빈 상자 없고")} [안 씀] 상자에 자리 없음(안 쓰는 장비 {n.UnusedWaiting}개 기다림). 새 상자는 [안 씀]";
            if (n.AllowKind == ChestAllowKind.GroupFull && n.Group >= 1)
                return $"{who}{n.Item} {n.Count}개 {act} — 빈 상자 없고 [{ChestGroup.Name(n.Group)}]·여분·[{ChestGroup.Name(Pair(n.Group))}] 상자가 모두 가득. 새 상자는 [{ChestGroup.Name(n.Group)}]";
            if (n.AllowKind == ChestAllowKind.UnclassifiedNeed)
                return $"{who}{n.Item} {n.Count}개 {act} — 여유 있는 {(n.RoledBase ? "여분(분류 없는)" : "분류 없는")} 상자 없음(기준 {UnclassifiedFillPercent}%){(n.Group >= 1 ? $". 새 상자는 [{ChestGroup.Name(n.Group)}]" : "")}";
            return $"{who}{n.Item} {n.Count}개 {act} — 빈 상자 없고 기지 상자가 모두 가득({n.FullItem})";
        }
        string verb = n.IsCraft ? "craft" : "place";
        string repeat = n.RepeatCount >= 2 ? $"(이 기지에서 30분 안 {n.RepeatCount}번째)" : "";
        string skipTail = n.IsCraft ? $" 재료를 쓰지 않음. 뒤의 place {n.Item}도 건너뜀" : $" 가방의 {n.Item}는 그대로 둠";
        string reason;
        switch (n.SkipKind)
        {
            case ChestSkipKind.HasEmpty:
            {
                var shown = new List<string>(n.EmptyCoords.Count + (n.EmptyMore ? 1 : 0));
                foreach (var c in n.EmptyCoords) shown.Add(c.X + "," + c.Y);
                if (n.EmptyMore) shown.Add("…");
                string placing = n.PlacingCount > 0 ? $"{(n.EmptyCoords.Count > 0 ? ", " : "")}다른 멤버가 놓는 중 {n.PlacingCount}" : "";
                reason = $"기지에 빈 상자 {n.EmptyTotal}개({string.Join("·", shown)}{placing}). 정리는 물건 옮기기라 상자를 더 놓지 않음";
                break;
            }
            case ChestSkipKind.OtherPlacing:
                reason = $"다른 멤버가 이 기지에 상자 {n.PlacingCount}개를 놓는 중";
                break;
            case ChestSkipKind.UnclassifiedRoom:
                reason = $"{(n.RoledBase ? "여분(분류 없는)" : "이 기지")} 상자 {n.RoomX},{n.RoomY}에 여유 있음(채움 {Math.Max(0, n.FillPercent)}%, 빈 칸 {n.RoomFree}, 기준 {UnclassifiedFillPercent}% 미만). 그 상자를 먼저 씀";
                break;
            case ChestSkipKind.Unknown:
                reason = $"못 본 상자 {n.UnknownCount}개 — 먼저 열어 봄";
                break;
            case ChestSkipKind.NoWant:
                reason = "넣을 것 없음";
                break;
            case ChestSkipKind.HasRoom:
                reason = $"{(n.RoomRole.Kind == ChestRoleKind.None ? "기지" : n.RoomRole.Text)} 상자 {n.RoomX},{n.RoomY}에 빈 칸 {n.RoomFree}({n.RoomItem}). 그쪽에 넣음";
                break;
            default:
                reason = "";
                break;
        }
        return $"{who}{verb} {n.Item} 건너뜀{repeat} — {reason}.{skipTail}";
    }

    public static ChestPlaceDecision PlaceAllowed(ChestPlaceFacts f)
    {
        var d = PlaceBase(f);
        if (!d.Checked || d.Allow || f.UnusedWaiting <= 0 || !f.Roled || f.Widen) return d;
        var chests = new List<SortChest>(); foreach (var c in f.Chests) if (c != null && !f.Roles.Keep(c.Key)) chests.Add(c);
        var empty = chests.FindAll(c => c.Empty);
        if (chests.Exists(c => !c.Opened) || empty.Exists(c => f.Roles.Spare(c.Key)) || f.Placing > 0 || AIUnusedMove.HasRoom(f.Chests, f.Roles)) return d;
        var who = f.Host ? ChestPlaceWho.Host : f.Test ? ChestPlaceWho.Test : ChestPlaceWho.Llm;
        string logHead = f.Craft ? "CHEST-CRAFT-" : "CHEST-";
        string tail = $"{f.Item} ({(f.Host ? "host" : f.Test ? "test" : "llm")}): empty {d.Empty} unknown {d.Unknown}";
        int roledEmpty = empty.Count;
        var u = new ChestPlaceDecision { Checked = true, Allow = true, Count = f.Count >= 1 ? 1 : 0, Group = AIUnusedMove.PlacedMark, Empty = d.Empty, Unknown = d.Unknown, BaseId = d.BaseId };
        u.Fact = new ChestSkipNote(
            ChestPlaceEventKind.Allowed, who: who, isCraft: f.Craft, item: f.Item, count: u.Count,
            allowKind: ChestAllowKind.UnusedWait, group: AIUnusedMove.PlacedMark, unusedWaiting: f.UnusedWaiting, roledEmpty: roledEmpty);
        u.Why = FormatPlace(u.Fact);
        u.Log = logHead + "GO " + tail + $" unused {f.UnusedWaiting}{(roledEmpty > 0 ? $" roled-empty {roledEmpty}" : "")} count {f.Count}→{u.Count}";
        return u;
    }
    static ChestPlaceDecision PlaceBase(ChestPlaceFacts f)
    {
        var d = new ChestPlaceDecision { Count = f?.Count ?? 0 };
        if (f == null || !f.IsChest || !f.InBase) return d;   // not a chest, outside every base: as before
        d.BaseId = f.BaseId ?? "";
        bool live = f.TableLive && f.Chests != null;
        if (live) foreach (var c in f.Chests) if (c == null || !c.Live) { live = false; break; }
        if (!live)
        {
            d.Pass = true;
            d.Log = $"CHEST-PASS {f.BaseId}: 상자 표를 아직 못 읽음 — 검사 없이 지나감";
            return d;
        }
        d.Checked = true;
        var who = f.Host ? ChestPlaceWho.Host : f.Test ? ChestPlaceWho.Test : ChestPlaceWho.Llm;
        var chests = new List<SortChest>(); foreach (var c in f.Chests) if (c != null && !(f.Roles?.Keep(c.Key) ?? false)) chests.Add(c);
        var unknown = chests.FindAll(c => !c.Opened);
        bool roled = f.Roled;
        // Roled chests never block adding a chest; only unclassified chests (spares in a roled base, or all non-keep chests in an unroled base) gate by fill ratio.
        var unclassified = roled ? chests.FindAll(c => f.Roles.Spare(c.Key)) : chests;
        var emptyUnclassified = unclassified.FindAll(c => c.Empty);
        d.Empty = emptyUnclassified.Count + Math.Max(0, f.Placing);
        d.Unknown = unknown.Count;
        string logHead = (f.Craft ? "CHEST-CRAFT-" : "CHEST-");
        string tail = $"{f.Item} ({(f.Host ? "host" : f.Test ? "test" : "llm")}): base {d.BaseId} roled {(roled ? 1 : 0)} unclassified {unclassified.Count} empty {d.Empty} unknown {d.Unknown}";
        ChestPlaceDecision Skip(ChestSkipNote note)
        {
            d.Allow = false; d.Count = 0; d.Group = -1;
            d.Fact = note;
            d.Why = FormatPlace(note);
            d.Log = logHead + "SKIP " + tail;
            return d;
        }
        if (d.Unknown > 0)
            return Skip(new ChestSkipNote(ChestPlaceEventKind.Skipped, who: who, isCraft: f.Craft, item: f.Item, skipKind: ChestSkipKind.Unknown, unknownCount: d.Unknown));
        if (f.Placing > 0)
            return Skip(new ChestSkipNote(ChestPlaceEventKind.Skipped, who: who, isCraft: f.Craft, item: f.Item, skipKind: ChestSkipKind.OtherPlacing, emptyTotal: f.Placing, placingCount: f.Placing));
        if (f.Widen && (f.Want == null || f.Want.Count == 0))
            return Skip(new ChestSkipNote(ChestPlaceEventKind.Skipped, who: who, isCraft: f.Craft, item: f.Item, skipKind: ChestSkipKind.NoWant));
        SortChest room = null;
        foreach (var c in unclassified)
        {
            if (!BelowFillThreshold(c)) continue;
            if (room == null || FillPercent(c) < FillPercent(room) || (FillPercent(c) == FillPercent(room) && string.CompareOrdinal(c.Key, room.Key) < 0))
                room = c;
        }
        if (room != null)
        {
            if (f.Widen && roled && emptyUnclassified.Count > 0)
            {
                SortChest spare = null;
                foreach (var c in emptyUnclassified) if (spare == null || string.CompareOrdinal(c.Key, spare.Key) < 0) spare = c;
                if (spare != null) { d.Assign = spare.Key; d.AssignGroup = ChestGroup.Block; }
            }
            var r = Skip(new ChestSkipNote(
                ChestPlaceEventKind.Skipped, who: who, isCraft: f.Craft, item: f.Item, skipKind: ChestSkipKind.UnclassifiedRoom,
                roomX: room.X, roomY: room.Y, roomFree: room.Free, fillPercent: FillPercent(room), roledBase: roled));
            if (d.Assign != null) r.Log += $" assign {d.Assign}→{ChestGroup.Short(d.AssignGroup)}";
            return r;
        }
        d.Allow = true;
        d.Count = f.Count >= 1 ? 1 : 0;
        d.Group = f.Widen && roled ? ChestGroup.Block : -1;
        d.Fact = new ChestSkipNote(
            ChestPlaceEventKind.Allowed, who: who, isCraft: f.Craft, item: f.Item, count: d.Count,
            allowKind: ChestAllowKind.UnclassifiedNeed, group: d.Group, roledBase: roled);
        d.Why = FormatPlace(d.Fact);
        d.Log = logHead + "GO " + tail + $" count {f.Count}→{d.Count}";
        return d;
    }
    // 3-6 · 검수 B2: the later place steps of the same chest after a craft (or the first place) judged — skip: every one passed over (0);
    // allowed: the first one 1, the rest passed over. Null when nothing was judged (not a chest in a base: the steps as they are).
    public static int[] LaterPlaces(ChestPlaceDecision d, int places)
    {
        if (d == null || !d.Checked || places <= 0) return null;
        var r = new int[places];
        if (d.Allow) r[0] = Math.Max(0, d.Count);
        return r;
    }

    // ---------------------------------------------------------------- 4-3 store steps into role chests
    // items: the storable rows (StoreItem; the named item / slot is picked out of them); chests: the base's table rows; tableOk: the
    // table was read and is not stale. 검수 review2 새1: one scratch copy of the chests and the roles for all the items — every share
    // takes its slots (Free, the item's stack) and a spare it goes into becomes g's next chest in the copy (RoleChanges), and the ranks
    // are asked again (RoleRank itself changes nothing). 새2: count and keep both hold. 새3: no table / nothing / no room → Status, no step.
    public static ExpandResult Expand(StoreAsk ask, IList<StoreItem> items, IList<SortChest> chests, ChestRoleTable t, bool tableOk, float fromX, float fromY, Func<int, int, int> wayRank = null)
    {
        var res = new ExpandResult { Named = ask?.Named ?? "", NamedKey = ask?.NamedKey };
        if (ask == null) { res.Status = ExpandStatus.NothingToStore; return res; }
        if (!tableOk || t == null || chests == null) { res.Status = ExpandStatus.NoTable; return res; }
        if (!t.Assigned || !t.Roled) { res.Status = ExpandStatus.NoRoles; return res; }   // review-k12 B1: no roles made here
        if (ask.NamedKey != null) res.NamedRole = t.RoleOf(ask.NamedKey);
        // the rows to put: by slot, by item (its slots summed), or every storable (summed per item, in the first slot's order)
        var put = new List<StoreItem>();
        foreach (var it in items ?? new List<StoreItem>())
        {
            if (it == null || it.N <= 0) continue;
            if (ask.Slot >= 0) { if (it.Slot == ask.Slot) put.Add(new StoreItem { Item = it.Item, N = it.N, Stack = it.Stack, Group = it.Group, Slot = it.Slot }); continue; }
            if (!string.IsNullOrEmpty(ask.Item) && it.Item != ask.Item) continue;
            var same = put.Find(x => x.Item == it.Item);
            if (same != null) same.N += it.N; else put.Add(new StoreItem { Item = it.Item, N = it.N, Stack = it.Stack, Group = it.Group, Slot = -1 });
        }
        // the scratch copies (the caller's rows and roles are not changed)
        var view = new List<SortChest>();
        foreach (var c in chests)
        {
            if (c == null) continue;
            var v = new SortChest { Key = c.Key, X = c.X, Y = c.Y, Opened = c.Opened, Live = c.Live, NearStation = c.NearStation, NearPot = c.NearPot, Slots = c.Slots, Free = c.Free };
            foreach (var kv in c.Items) v.Items[kv.Key] = kv.Value;
            view.Add(v);
        }
        var roles = new ChestRoleTable { Assigned = t.Assigned };
        foreach (var kv in t.Map) { var r = roles.Of(kv.Key); Array.Copy(kv.Value.R, r.R, r.R.Length); r.Keep = kv.Value.Keep; r.Unused = kv.Value.Unused; r.By = kv.Value.By; r.Unix = kv.Value.Unix; }   // X3 (검수 B1): Unused copied
        bool any = false;
        // X3 (design 3-2 'Expand 지목'): a gear item named into a [안 씀] chest goes there; full → another [안 씀] (nearest), none → no room.
        // Any other item (or no [안 씀] named) by the roles as before
        bool unusedNamed = ask.ForceUnused || (ask.NamedKey != null && roles.IsUnused(ask.NamedKey));
        List<(SortChest c, int rank)> Order(int g, string item, int stack) => unusedNamed && g == ChestGroup.Gear ? UnusedOrder(view, roles, ask.NamedKey, item, stack, fromX, fromY, wayRank) : RoleOrder(view, roles, g, item, stack, fromX, fromY, wayRank: wayRank);
        foreach (var it in put)
        {
            int a = it.N;
            if (ask.Count > 0) a = Math.Min(a, ask.Count);
            if (ask.Keep >= 0) a = Math.Min(a, it.N - ask.Keep);
            if (a <= 0) continue;
            any = true;
            if (res.Steps.Count >= ExpandCap) { res.Over.Add(it.Item); continue; }
            int g = it.Group, stack = StackOrOne(it.Stack), left = a;
            var shares = new List<RouteStep>();
            while (left > 0 && shares.Count < ChestsPerItem && res.Steps.Count + shares.Count < ExpandCap)
            {
                var order = Order(g, it.Item, stack);
                if (order.Count == 0) break;
                var (c, rank) = order[0];
                int n = Math.Min(left, Room(c, it.Item, stack)); if (n <= 0) break;
                if (rank == 3 && g >= 1 && TakeSpare(roles, c.Key, g)) res.RoleChanges.Add((c.Key, g));
                shares.Add(new RouteStep { Item = it.Item, Count = n, Slot = it.Slot, Chest = c.Key, X = c.X, Y = c.Y, Rank = rank, Group = g, Role = roles.RoleOf(c.Key) });
                int before = Slots(c.Has(it.Item), stack); c.Items[it.Item] = c.Has(it.Item) + n;
                if (c.Opened) c.Free = Math.Max(0, c.Free - (Slots(c.Has(it.Item), stack) - before));
                // K5 (review-k12 C4): a chest not seen takes this one share only (its room is not known) — the copy counts it as seen with no
                // free slot, so the other items go to their own chests instead of all into it
                else { c.Opened = true; c.Free = 0; }
                left -= n;
            }
            if (shares.Count == 0)
            {
                res.Left[it.Item] = a; if (unusedNamed && g == ChestGroup.Gear) res.UnusedFull = true;
                if (res.FullAtAll == 0) { var full = unusedNamed && g == ChestGroup.Gear ? new List<(SortChest c, int rank)>() : RoleOrder(view, roles, g, it.Item, stack, fromX, fromY, anyRoom: true); res.FullAtAll = full.Count; for (int i = 0; i < full.Count && i < ExpandResult.FullAtMax; i++) res.FullAt.Add((full[i].c.X, full[i].c.Y, roles.RoleOf(full[i].c.Key))); }
                continue;
            }
            // K5 (review-k12 B5): the caps ended the shares while a chest still takes it → Capped (expanded once more), not 'no room'
            if (left > 0 && (shares.Count >= ChestsPerItem || res.Steps.Count + shares.Count >= ExpandCap) && Order(g, it.Item, stack).Count > 0) res.Capped[it.Item] = left;
            else if (left > 0) res.Left[it.Item] = left;
            // the last share: keep=K when keep was given (so a bag changed since still ends at K); with a count given, or when not all of
            // it fits, its count too (새2: count=10 keep=5 never puts more than 10)
            var last = shares[shares.Count - 1];
            if (ask.Keep >= 0 && (ask.Count > 0 || left == 0)) { last.Keep = ask.Keep; if (ask.Count <= 0) last.Count = 0; }
            res.Steps.AddRange(shares);
        }
        if (!any) res.Status = ExpandStatus.NothingToStore;
        else if (res.Steps.Count == 0 && res.Over.Count == 0) res.Status = ExpandStatus.NoRoom;
        if (res.Steps.Count == 1 && res.Over.Count == 0 && res.Left.Count == 0 && res.Capped.Count == 0 && res.RoleChanges.Count == 0 && ask.NamedKey != null && res.Steps[0].Chest == ask.NamedKey) res.Unchanged = true;
        return res;
    }
    // [안 씀] chests with room for a gear item: named chest first, then healthy chests ahead of way-failed ones, nearest first.
    static List<(SortChest c, int rank)> UnusedOrder(IList<SortChest> chests, ChestRoleTable t, string named, string item, int stack, float fromX, float fromY, Func<int, int, int> wayRank = null)
    {
        var l = new List<(SortChest c, bool isNamed, int way, float d)>();
        foreach (var c in chests) if (c != null && t.IsUnused(c.Key) && Room(c, item, stack) > 0) l.Add((c, c.Key == named, wayRank != null ? wayRank(c.X, c.Y) : 0, (c.X - fromX) * (c.X - fromX) + (c.Y - fromY) * (c.Y - fromY)));
        l.Sort((a, b) =>
        {
            int d = b.isNamed.CompareTo(a.isNamed); if (d != 0) return d;
            d = a.way.CompareTo(b.way); if (d != 0) return d;
            d = a.d.CompareTo(b.d); return d != 0 ? d : string.CompareOrdinal(a.c.Key, b.c.Key);
        });
        return l.ConvertAll(x => (x.c, 0));
    }
    public static ExpandNext NextOf(ExpandResult r)
    {
        if (r == null) return ExpandNext.OldPath;
        switch (r.Status)
        {
            case ExpandStatus.Ok: return r.Unchanged ? ExpandNext.OldPath : ExpandNext.Run;
            case ExpandStatus.NoRoom: return ExpandNext.Blocked;
            case ExpandStatus.NothingToStore: return ExpandNext.Done;
            default: return ExpandNext.OldPath;
        }
    }
    // Immutable snapshot of one notable routed store step.
    public sealed class RouteStepSnap
    {
        public string Item { get; }
        public int Count { get; }
        public int Keep { get; }
        public ChestRoleFact Role { get; }
        public string Label => Role.Text;
        public int X { get; }
        public int Y { get; }
        public int Rank { get; }
        public int Group { get; }

        public RouteStepSnap(string item, int count, int keep, ChestRoleFact role, int x, int y, int rank, int group)
        {
            Item = item ?? "";
            Count = count;
            Keep = keep;
            Role = role ?? ChestRoleFact.None;
            X = x;
            Y = y;
            Rank = rank;
            Group = group;
        }
    }

    // Immutable deep snapshot of ExpandResult list fields rendered into a store route summary line.
    public sealed class StoreRouteSnap
    {
        private static readonly IReadOnlyList<RouteStepSnap> EmptySteps = Array.AsReadOnly(new RouteStepSnap[0]);
        private static readonly IReadOnlyList<(string Item, int Count)> EmptyLeft = Array.AsReadOnly(new (string, int)[0]);

        public bool HasNamedDiff { get; }
        public string Named { get; }
        public ChestRoleFact NamedRole { get; }
        public string NamedLabel => NamedRole.Text;
        public bool Overflow { get; }
        public bool NoGroup { get; }
        public IReadOnlyList<RouteStepSnap> Notes { get; }
        public IReadOnlyList<(string Item, int Count)> Left { get; }
        public int Over { get; }
        public bool IsEmpty => Notes.Count == 0 && Left.Count == 0 && Over == 0;

        public StoreRouteSnap(
            bool hasNamedDiff,
            string named,
            ChestRoleFact namedRole,
            bool overflow,
            bool noGroup,
            IReadOnlyList<RouteStepSnap> notes,
            IReadOnlyList<(string Item, int Count)> left,
            int over)
        {
            HasNamedDiff = hasNamedDiff;
            Named = named ?? "";
            NamedRole = namedRole ?? ChestRoleFact.None;
            Overflow = overflow;
            NoGroup = noGroup;
            if (notes == null || notes.Count == 0) Notes = EmptySteps;
            else
            {
                var copy = new RouteStepSnap[notes.Count];
                for (int i = 0; i < notes.Count; i++) copy[i] = notes[i] ?? new RouteStepSnap("", 0, -1, ChestRoleFact.None, 0, 0, 0, 0);
                Notes = Array.AsReadOnly(copy);
            }
            if (left == null || left.Count == 0) Left = EmptyLeft;
            else
            {
                var copy = new (string, int)[left.Count];
                for (int i = 0; i < left.Count; i++) copy[i] = (left[i].Item ?? "", left[i].Count);
                Left = Array.AsReadOnly(copy);
            }
            Over = over;
        }

        public static StoreRouteSnap From(IList<ExpandResult> stores)
        {
            if (stores == null) return new StoreRouteSnap(false, "", ChestRoleFact.None, false, false, null, null, 0);
            ExpandResult namedDiff = null; bool overflow = false, nogroup = false;
            var notes = new List<RouteStepSnap>(); var left = new List<(string, int)>(); int over = 0;
            foreach (var r in stores)
            {
                if (r == null || r.Unchanged) continue;
                bool diff = false;
                foreach (var s in r.Steps)
                {
                    bool tell = false;
                    if (r.NamedKey != null && s.Chest != r.NamedKey) { diff = true; tell = true; }
                    if (s.Rank >= 3 && s.Group >= 1) { overflow = true; tell = true; }
                    if (s.Group < 1) { nogroup = true; tell = true; }
                    if (tell) notes.Add(new RouteStepSnap(s.Item, s.Count, s.Keep, s.Role, s.X, s.Y, s.Rank, s.Group));
                }
                if (diff && namedDiff == null) namedDiff = r;
                foreach (var kv in r.Left) left.Add((kv.Key, kv.Value));
                over += r.Over.Count + r.Capped.Count;
            }
            return new StoreRouteSnap(namedDiff != null, namedDiff?.Named ?? "", namedDiff?.NamedRole ?? ChestRoleFact.None, overflow, nogroup, notes, left, over);
        }
    }

    public static string RouteText(IList<ExpandResult> stores, bool host)
        => FormatStoreRoute(StoreRouteSnap.From(stores), host);

    public static string FormatStoreRoute(StoreRouteSnap snap, bool host)
    {
        if (snap == null || snap.IsEmpty) return "";
        var sb = new StringBuilder("store: ");
        if (host) sb.Append("호스트 요청 — ");
        if (snap.HasNamedDiff) sb.Append($"지목 {snap.Named}({(snap.NamedLabel == "" ? "여분" : snap.NamedLabel)}) 대신 용도 상자에 넣음 — ");
        else if (snap.Overflow) sb.Append("용도 상자 가득 — ");
        else if (snap.NoGroup) sb.Append("분류 못 한 물건 — ");
        var tails = new List<string>();
        if (snap.Left.Count > 0)
        {
            var leftParts = new string[snap.Left.Count];
            for (int i = 0; i < snap.Left.Count; i++) leftParts[i] = $"{snap.Left[i].Item} {snap.Left[i].Count}";
            tails.Add($"넣을 곳 없어 가방에 둠 {string.Join(", ", leftParts)}");
        }
        if (snap.Over > 0) tails.Add($"외 {snap.Over}종은 이번에 넣지 않음");
        string head = sb.ToString();
        string Build(int k)
        {
            var shown = new List<string>();
            for (int i = 0; i < k; i++)
            {
                var s = snap.Notes[i];
                shown.Add($"{s.Item} {AmountText(s.Count, s.Keep)}→{(s.Label == "" ? "여분" : s.Label)} {s.X},{s.Y}{(s.Rank >= 3 && s.Group >= 1 ? "(넘침)" : "")}");
            }
            string items = string.Join(", ", shown) + (snap.Notes.Count > k && k > 0 ? $" 외 {snap.Notes.Count - k}종" : snap.Notes.Count > k ? $"{snap.Notes.Count}종" : "");
            var all = new List<string>(); if (items != "") all.Add(items); all.AddRange(tails);
            return head + string.Join("; ", all);
        }
        string text = Build(0);
        for (int k = Math.Min(RouteItems, snap.Notes.Count); k >= 1; k--) { string t = Build(k); if (t.Length <= RouteTextMax) { text = t; break; } }
        return text.Length <= RouteTextMax ? text : text.Substring(0, RouteTextMax - 1) + "…";
    }
    static string AmountText(int count, int keep) => keep >= 0 ? (count > 0 ? $"{count}(keep {keep})" : "keep " + keep) : count.ToString();

    // ---------------------------------------------------------------- 5 the sort (what one trip takes)
    // X3 (design 3-2): in a [안 씀] chest gear is always in place and any other item is not
    static bool InPlace(ChestRoleTable t, string key, int g) => g < 1 || t != null && (t.IsUnused(key) ? g == ChestGroup.Gear : t.Rank(key, g) > 0);
    public static int MisplacedSlots(SortChest c, ChestRoleTable t, Func<string, int> groupOf, Func<string, int> stackOf)
    {
        if (c == null || t == null || t.Keep(c.Key) && !t.IsUnused(c.Key)) return 0;
        int s = 0;
        foreach (var kv in c.Items) { if (kv.Value <= 0) continue; int g = groupOf?.Invoke(kv.Key) ?? 0; if (!InPlace(t, c.Key, g)) s += Slots(kv.Value, Stack(stackOf, kv.Key)); }
        return s;
    }
    public static SortMove Plan(SortPlanFacts f)
    {
        var m = new SortMove();
        if (f == null || f.Roles == null || !f.Roles.Roled) { m.Why = "용도 없음"; return m; }
        foreach (var c in f.Chests) m.Misplaced += MisplacedSlots(c, f.Roles, f.GroupOf, f.StackOf);
        int budget = Math.Min(TripSlots, f.BagFree - BagSpare);
        if (budget <= 0) { m.Why = "가방 빈 칸 부족"; return m; }
        if (UnusedCarry(f, budget, m)) return m;   // 안 쓰는 물건 정리 X7b (5-2): the marked pieces first (none: as before)
        var sources = new List<(SortChest c, int mis, float d)>();
        foreach (var c in f.Chests)
        {
            if (c == null || !c.Opened || f.Roles.Keep(c.Key) && !f.Roles.IsUnused(c.Key) || f.SkipChests.Contains(c.Key)) continue;   // X3: a [안 씀] chest is a source (its non-gear)
            int mis = MisplacedSlots(c, f.Roles, f.GroupOf, f.StackOf); if (mis <= 0) continue;
            sources.Add((c, mis, (c.X - f.FromX) * (c.X - f.FromX) + (c.Y - f.FromY) * (c.Y - f.FromY)));
        }
        sources.Sort((a, b) => { int d = b.mis.CompareTo(a.mis); if (d != 0) return d; d = a.d.CompareTo(b.d); return d != 0 ? d : string.CompareOrdinal(a.c.Key, b.c.Key); });
        var targets = new List<SortChest>(); foreach (var c in f.Chests) if (c != null && !f.Roles.Keep(c.Key) && !f.SkipChests.Contains(c.Key)) targets.Add(c);
        foreach (var src in sources)
        {
            // K7 (review-k12 B4): what this trip already put into each target — the free slots it took (per target) and the units of each
            // item (so a stack-1 item takes a slot each, and a stack already there takes only what its last stack has left)
            var used = new Dictionary<string, int>(StringComparer.Ordinal);
            var planned = new Dictionary<string, int>(StringComparer.Ordinal);
            int slotsLeft = budget;
            var items = new List<string>(src.c.Items.Keys); items.Sort(StringComparer.Ordinal);
            foreach (var item in items)
            {
                int n = src.c.Has(item); if (n <= 0 || slotsLeft <= 0) continue;
                int g = f.GroupOf?.Invoke(item) ?? 0;
                if (InPlace(f.Roles, src.c.Key, g)) continue;
                if (f.NoGear && g == ChestGroup.Gear) { m.NearSkipped += Slots(n, Stack(f.StackOf, item)); continue; }   // K7 검수 B10: no gear while an enemy is near
                if (g == ChestGroup.Gear && f.MineGear != null && f.MineGear.Contains(item)) { m.MineSkipped += Slots(n, Stack(f.StackOf, item)); continue; }   // review-k7 F1: a gear kind I have in hand (another member sorts it)
                if (f.SkipPairs.Contains(src.c.Key + "|" + item)) continue;
                if (f.Memo != null && f.Memo.Recent(item, src.c.Key, f.NowMs)) continue;
                int stack = Stack(f.StackOf, item);
                // the target: a g chest (ranks 0..2) with room as the table shows after this trip's earlier takes, the source left out; a chest
                // not seen is none (its room is not known)
                SortChest to = null; int room = 0;
                foreach (var (c, rank) in RoleOrder(targets, f.Roles, g, item, stack, src.c.X, src.c.Y))
                {
                    if (rank > 2) break;
                    if (c.Key == src.c.Key || !c.Opened) continue;
                    int r = TripRoom(c, item, stack, used, planned);
                    if (r <= 0) continue;
                    to = c; room = r; break;
                }
                if (to == null) continue;
                int take = Math.Min(n, Math.Min(room, (int)Math.Min(int.MaxValue, (long)slotsLeft * stack)));
                if (take <= 0) continue;
                int sl = Slots(take, stack);
                m.Takes.Add(new SortTake { Item = item, N = take, Slots = sl, Group = g, To = to.Key });
                slotsLeft -= sl;
                string pk = to.Key + "|" + item;
                int had = to.Has(item) + (planned.TryGetValue(pk, out int p0) ? p0 : 0);
                planned[pk] = (planned.TryGetValue(pk, out int p1) ? p1 : 0) + take;
                used[to.Key] = (used.TryGetValue(to.Key, out int u0) ? u0 : 0) + Slots(had + take, stack) - Slots(had, stack);
            }
            if (m.Takes.Count > 0) { m.From = src.c.Key; return m; }
        }
        m.Why = WhyNone(m);
        return m;
    }
    // 안 쓰는 물건 정리 X7b (design 5-2): one trip of marked pieces — out of the nearest chest holding some (seen, not left alone, not [안 씀]),
    // each marked slot for the nearest [안 씀] chest with room after this trip's takes; the K7 rules hold (no gear with an enemy near, a gear
    // kind in my hand left for another member — MineGear, B7 —, a share tied there, the bag budget). The ping-pong memo is not read (a mark
    // is the LLM's, not a role change). false: no take (the counts on m say why)
    static bool UnusedCarry(SortPlanFacts f, int budget, SortMove m)
    {
        if (f.UnusedMarks == null || f.UnusedMarks.Count == 0) return false;
        var byChest = new Dictionary<string, List<GearMark>>(StringComparer.Ordinal);
        foreach (var k in f.UnusedMarks) { if (k == null) continue; if (!byChest.TryGetValue(k.Chest, out var l)) byChest[k.Chest] = l = new List<GearMark>(); l.Add(k); }
        var order = new List<(SortChest c, float d)>();
        foreach (var c in f.Chests)
            if (c != null && byChest.ContainsKey(c.Key) && c.Opened && !f.SkipChests.Contains(c.Key) && !f.Roles.IsUnused(c.Key))
                order.Add((c, (c.X - f.FromX) * (c.X - f.FromX) + (c.Y - f.FromY) * (c.Y - f.FromY)));
        order.Sort((a, b) => { int d = a.d.CompareTo(b.d); return d != 0 ? d : string.CompareOrdinal(a.c.Key, b.c.Key); });
        foreach (var (src, _) in order)
        {
            var used = new Dictionary<string, int>(StringComparer.Ordinal); var planned = new Dictionary<string, int>(StringComparer.Ordinal);
            int left = budget;
            var marks = byChest[src.Key]; marks.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            foreach (var k in marks)
            {
                if (left <= 0 || src.Has(k.Item) <= 0) continue;
                if (f.NoGear) { m.NearSkipped++; continue; }
                if (f.MineGear != null && f.MineGear.Contains(k.Item)) { m.MineSkipped++; continue; }
                if (f.SkipPairs.Contains(src.Key + "|" + k.Item)) continue;
                SortChest to = null;
                foreach (var (c, _) in UnusedOrder(f.Chests, f.Roles, null, k.Item, 1, src.X, src.Y))
                    if (c.Key != src.Key && (!c.Opened || TripRoom(c, k.Item, 1, used, planned) > 0) && !(!c.Opened && used.ContainsKey(c.Key))) { to = c; break; }
                if (to == null) { m.UnusedNoRoom++; continue; }
                m.Takes.Add(new SortTake { Item = k.Item, N = 1, Slots = 1, Group = ChestGroup.Gear, To = to.Key, Slot = k.Slot, Variation = k.Variation, Dur = k.Dur, GearKey = k.Key });
                left--; used[to.Key] = (used.TryGetValue(to.Key, out int u) ? u : 0) + 1; planned[to.Key + "|" + k.Item] = (planned.TryGetValue(to.Key + "|" + k.Item, out int p) ? p : 0) + 1;
            }
            if (m.Takes.Count > 0) { m.From = src.Key; return true; }
        }
        return false;
    }
    // review-k7b N1: why a plan took nothing — each kind of block in its own words (no room, a gear kind I hold, an enemy near)
    static string WhyNone(SortMove m)
    {
        if (m.UnusedNoRoom > 0 && m.Misplaced <= 0) return $"[안 씀] 상자에 자리 없음(표시한 장비 {m.UnusedNoRoom}개)";   // X7b
        int room = m.Misplaced - m.MineSkipped - m.NearSkipped;
        if (m.Misplaced <= 0) return "옮길 것 없음";
        var l = new List<string>();
        if (room > 0) l.Add("용도 상자에 자리 없음");
        if (m.MineSkipped > 0) l.Add($"내가 손에 든 장비 종류 {m.MineSkipped}칸은 그 종류가 없는 다른 멤버가 정리");
        if (m.NearSkipped > 0) l.Add($"적이 가까워 장비 {m.NearSkipped}칸은 나중에");
        return l.Count == 0 ? "용도 상자에 자리 없음" : string.Join("; ", l);
    }
    // K7 (review-k12 B4): how many of item a seen chest takes after this trip's takes into it (used: its free slots taken; planned: "key|item"
    // units put) — the free slots left times the stack, and what the item's last stack there has left
    static int TripRoom(SortChest c, string item, int stack, Dictionary<string, int> used, Dictionary<string, int> planned)
    {
        int u = used != null && used.TryGetValue(c.Key, out int a) ? a : 0;
        int h = c.Has(item) + (planned != null && planned.TryGetValue(c.Key + "|" + item, out int b) ? b : 0);
        long free = Math.Max(0, c.Free - u);
        long part = h > 0 ? (long)Slots(h, stack) * stack - h : 0;
        return (int)Math.Min(int.MaxValue, free * stack + Math.Max(0, part));
    }
    // K7 (5-4, HEAD 지시: 표 행 ChangedMs): the host may be using the chest — its contents changed within HostQuietMs and no member's confirmed put /
    // take into it (memberMs: the last one; 0 none) explains that change (one at most ExplainMs before the read that saw it)
    public static bool HostTouching(long changedMs, long memberMs, long nowMs)
        => changedMs > 0 && nowMs - changedMs < HostQuietMs && !(memberMs > 0 && memberMs >= changedMs - ExplainMs);

    // ---------------------------------------------------------------- 5 the audit line
    public static SortAudit Audit(IList<SortChest> chests, ChestRoleTable t, Func<string, int> groupOf, Func<string, int> stackOf)
    {
        var a = new SortAudit();
        if (chests == null) return a;
        foreach (var c in chests)
        {
            if (c != null && t != null && t.IsUnused(c.Key)) { a.Unused.Add($"{c.X},{c.Y}/{GroupSlots(c, ChestGroup.Gear, groupOf, stackOf)}"); continue; }   // X3
            if (c == null || t != null && t.Keep(c.Key)) continue;
            a.Chests++;
            if (c.Empty) a.Empty++;
            if (!c.Opened) a.Unknown++;
            a.Misplaced += MisplacedSlots(c, t, groupOf, stackOf);
            foreach (var kv in c.Items) if (kv.Value > 0) a.ByRole[Math.Max(0, Math.Min(ChestGroup.Count, groupOf?.Invoke(kv.Key) ?? 0))] += Slots(kv.Value, Stack(stackOf, kv.Key));
        }
        return a;
    }
    public static string AuditLine(string baseId, SortAudit a)
    {
        var parts = new List<string>(); for (int g = 1; g <= ChestGroup.Count; g++) parts.Add($"{ChestGroup.Short(g)}:{a.ByRole[g]}");
        if (a.ByRole[0] > 0) parts.Add($"없음:{a.ByRole[0]}");
        return $"SORT-AUDIT base={baseId} chests={a.Chests} empty={a.Empty} unknown={a.Unknown} misplaced={a.Misplaced} by_role={string.Join(",", parts)}{(a.Unused.Count > 0 ? " unused=" + string.Join(";", a.Unused) : "")}";
    }
}

// 2-3 · 검수 B8: one '놓는 중' chest per base (member, g, 60 s); another member's counts as one empty chest
public sealed class ChestPlacingBoard
{
    public static readonly ChestPlacingBoard Shared = new ChestPlacingBoard();
    sealed class E { public string Member = ""; public int G; public long UntilMs; }
    readonly Dictionary<string, E> _m = new Dictionary<string, E>(StringComparer.Ordinal);
    public bool Begin(string baseId, string member, int g, long nowMs)
    {
        if (_m.TryGetValue(baseId ?? "", out var e) && e.UntilMs > nowMs && e.Member != member) return false;
        _m[baseId ?? ""] = new E { Member = member ?? "", G = g, UntilMs = nowMs + AIChestSort.PlacingMs }; return true;
    }
    public int Others(string baseId, string member, long nowMs) => _m.TryGetValue(baseId ?? "", out var e) && e.UntilMs > nowMs && e.Member != member ? 1 : 0;
    // the chest placed: this member's g (and the entry goes), -1 when none
    public int Placed(string baseId, string member, long nowMs)
    {
        if (!_m.TryGetValue(baseId ?? "", out var e) || e.Member != member) return -1;
        _m.Remove(baseId ?? ""); return e.UntilMs > nowMs ? e.G : -1;
    }
    public void Clear() => _m.Clear();
}

// 3-2 · 검수 B3: the decision of one place goal kept, so the check 2 s later (and the count put back to the first one) gives the same
public sealed class ChestPlaceHold
{
    object _goal; ChestPlaceDecision _d;
    public ChestPlaceDecision Ask(object goal, Func<ChestPlaceDecision> ask)
    {
        // K3 검수 A1 (review-k34): only a judged decision is held — a Pass (the table not Live yet) or an unchecked one is asked again next time
        if (_goal != null && ReferenceEquals(_goal, goal) && _d != null && _d.Checked) return _d;
        _goal = goal; _d = ask?.Invoke(); return _d;
    }
    public ChestPlaceDecision Held(object goal) => _goal != null && ReferenceEquals(_goal, goal) ? _d : null;
    // K3 검수 A2: the held decision replaced (an Allow whose placing mark another member holds now becomes a skip)
    public void Put(object goal, ChestPlaceDecision d) { _goal = goal; _d = d; }
    // the count the goal is put back to (ShareCount0): the held chest decision's count, else the first count
    public int CountBack(object goal, int count0) { var d = Held(goal); return d != null && d.Checked ? (d.Allow ? Math.Min(count0, d.Count) : 0) : count0; }
    public void Clear() { _goal = null; _d = null; }
}

// 5-3: the same (item, chest) not moved again within 10 minutes
public sealed class SortMemo
{
    readonly Dictionary<string, long> _at = new Dictionary<string, long>(StringComparer.Ordinal);
    public void Note(string item, string chest, long nowMs) => _at[item + "|" + chest] = nowMs;
    public bool Recent(string item, string chest, long nowMs) => _at.TryGetValue(item + "|" + chest, out long t) && nowMs - t < AIChestSort.PingPongMs;
}

// 5-4: one sorting member per base, 60 s, longer at each trip
public sealed class SortLease
{
    sealed class E { public string Member = ""; public long UntilMs; }
    readonly Dictionary<string, E> _m = new Dictionary<string, E>(StringComparer.Ordinal);
    public bool Try(string baseId, string member, long nowMs)
    {
        if (_m.TryGetValue(baseId ?? "", out var e) && e.UntilMs > nowMs && e.Member != member) return false;
        _m[baseId ?? ""] = new E { Member = member ?? "", UntilMs = nowMs + AIChestSort.LeaseMs }; return true;
    }
    public string Holder(string baseId, long nowMs) => _m.TryGetValue(baseId ?? "", out var e) && e.UntilMs > nowMs ? e.Member : null;
    public void Release(string baseId, string member) { if (_m.TryGetValue(baseId ?? "", out var e) && e.Member == member) _m.Remove(baseId ?? ""); }
    public void Clear() => _m.Clear();   // K7: the world was left
}

// one member's chest that a store goal's chest preparation took out, while it is still in the bag: marked when the stored chest take row
// offered under a goal (its key) is taken and finished under that goal, in that world. It stays past that goal (a next store places it)
// and goes when the chest leaves the bag (placed: Clear; put in a chest, dropped: Seen with none in the bag)
public sealed class PrepChestMark
{
    object _offerGoal; string _offerKey = "", _item, _world;
    public bool Set => _item != null;
    public string Item => _item;
    public void Offered(object goal, string key) { _offerGoal = goal; _offerKey = key ?? ""; }
    public void Took(object goal, string key, string item, int got, string world)
    {
        if (got > 0 && goal != null && ReferenceEquals(goal, _offerGoal) && key == _offerKey) { _item = item ?? ""; _world = world ?? ""; }
    }
    public void Seen(string item, int inBag) { if (_item != null && item == _item && inBag <= 0) Clear(); }
    public void Clear() { _item = null; _world = null; }
    public bool For(string item, int inBag, string world)
    {
        Seen(item, inBag);
        return _item != null && item == _item && inBag > 0 && (world ?? "") == _world;
    }
}
