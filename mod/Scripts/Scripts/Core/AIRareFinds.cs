// AIRareFinds — where a member saw rare natural gatherables (희귀 자연 채집물 위치 기억, 2026-11-23; design
// work/2026-11/2026-11-23-희귀채집물/design.md 2-3, user decisions: rarity of what it gives, the seven ore boulders in, natural
// only). The rules are here (Unity-free, Tools/core-tests RareFindsTests); AIMemory.ObserveFinds reads the game.
// - Which kinds: Names, an offline list chosen from the game data (rarity >= 2 of the item it gives; a world object that
//   appears in nature only: no seed, no recipe, no loot). The game side makes the ObjectID set from the names (a name a game
//   update drops is left out). The list is what to remember, never shown to the character as a fact (P.knowledge).
// - Natural: the kinds above appear in nature only, so the kind alone says so; an object people placed (a container, a
//   recipe list, a door, a crop on tilled ground: AIDetonateRules.PlacedByPeople) is still passed over (a cheap net).
//   NaturalPlant: the rule for a later plant kind (wild plants spawn as variation 1; planted ones grow as 0, rare seeds 2).
// - One instance: (ObjectID, base tile) — the entity number changes every join. Base tile: as AIObjects (prefab corner, or
//   the centre at the entity position).
// - Forgotten as a station is (F.explore-memory): its view point (the footprint's centre: the point a sighting is tested at too) in view while no entity of that kind is at that
//   base tile, on two observations in a row (an entity may appear a moment after its area loads). Seen again: count 0.
// - Kept in memory.json as parallel arrays (findId, findXY, findWH, findFirst, findSeen). A file that never had one gets
//   none of them (StripEmptyTail: memory.json stays byte for byte what it was while no rare find was ever remembered).
using System;
using System.Collections.Generic;
using Unity.Mathematics;

public static class AIRareFinds
{
    // ObjectID names (game build 26332184, Tools/knowledge graph.json): object id, Korean name, what it gives (rarity)
    public static readonly string[] Names =
    {
        "GiantMushroom",          // 5501 거대 버섯 — GiantMushroom2 (2)
        "AncientFeather",         // 5616 고대 깃털 — itself (2)
        "SeaShell",               // 5837 조가비 — itself (2)
        "ScarabWingcover",        // 5878 딱정벌레 날개덮깃 — itself (2)
        "AmberBoulder",           // 5606 호박 애벌레 바위 — AmberLarva2 (3)
        "CrystalMeteorBoulder",   // 5879 크리스털 운석 바위 — its shard (2)
        "GoldOreBoulder",         // 2203 금광석 바위 — gold ore (2)
        "ScarletOreBoulder",      // 2204 진홍 광석 바위
        "OctarineOreBoulder",     // 2205 팔색석 광석 바위
        "GalaxiteOreBoulder",     // 2206 갈락사이트 광석 바위
        "SolariteOreBoulder",     // 2207 태양석 광석 바위
        "PandoriumOreBoulder",    // 2209 팬더리움 광석 바위
        "ReluciteOreBoulder",     // 2218 렐루사이트 광석 바위
    };

    // the id set from the names; resolve: a name -> its ObjectID number, or null when this game has none
    public static HashSet<int> Ids(Func<string, int?> resolve)
    {
        var s = new HashSet<int>();
        foreach (var n in Names) { var id = resolve(n); if (id.HasValue && id.Value > 0) s.Add(id.Value); }
        return s;
    }

    public const int ScanEverySecs = 2;   // the scan runs every second observation tick (AIMemory.Observe ticks once a second)
    public const long SeenDirtySecs = 30;  // a find seen again unchanged marks memory.json dirty this often (ores' rule)
    public const int GoneAfterMisses = 2;  // stations' rule
    public const int WildPlantVariation = 1;

    public static bool Natural(bool placedByPeople) => !placedByPeople;
    public static bool NaturalPlant(int variation, bool onTilledGround) => variation == WildPlantVariation && !onTilledGround;

    // AIObjects' footprint: the corner offset from the entity tile, or (centerIsAtEntityPosition) the entity tile minus half the size
    public static int2 BaseTile(int2 entityTile, int2 size, int2 corner, bool centerAtEntity) => centerAtEntity ? entityTile - size / 2 : entityTile + corner;
    public static int2 Size(int w, int h) => new int2(math.max(1, w), math.max(1, h));
    public static float2 Centre(int2 tile, int2 size) => (float2)tile + ((float2)size - 1f) * 0.5f;
    // 검수 중요-1: the one point a find is looked at — seen (AIMemory.ScanFinds) and missed (AIRareFindBook.Missed) both test it
    // in view, so a find at the edge of the view is never counted missing while it stands there
    public static float2 ViewPoint(int2 tile, int2 size) => Centre(tile, size);

    // what JsonUtility writes for the five arrays when they are empty (they are the last fields of AIMemory.Data)
    public const string EmptyTail = ",\"findId\":[],\"findXY\":[],\"findWH\":[],\"findFirst\":[],\"findSeen\":[]}";
    public static string StripEmptyTail(string json)
        => json != null && json.EndsWith(EmptyTail, StringComparison.Ordinal) ? json.Substring(0, json.Length - EmptyTail.Length) + "}" : json;
    public static bool HasArrays(string json) => json != null && json.IndexOf("\"findId\":", StringComparison.Ordinal) >= 0;

    // ---- 첫채집 (user 2026-11-27, work/2026-11/2026-11-27-첫채집-설계.md 0·1·2): the 13 kinds in two groups.
    // PickFarm — the grind materials the AI gathers itself: hit with a pick or bare hands (a melee weapon passes over them: the
    // game's "hit only certain objects", PlayerController.cs:5292). TellOnly — the ones the host keeps to break himself ("사용자가
    // 직접 캐는 재미를 해치고 싶지 않아서"): the AI never chooses to break them on its own — only when what a goal wants (a gather
    // item, a craft / preparation / smelt material: whoever set the goal, 재검수 N1) is the object or what it gives (Q1), and tells where
    // it first saw one; breaking one on a dug way is told as a fact. The two together are Names, with no kind in both.
    public static readonly string[] PickFarmNames = { "AncientFeather", "SeaShell", "ScarabWingcover" };
    public static readonly string[] TellOnlyNames =
    {
        "GiantMushroom", "AmberBoulder", "CrystalMeteorBoulder",
        "GoldOreBoulder", "ScarletOreBoulder", "OctarineOreBoulder", "GalaxiteOreBoulder", "SolariteOreBoulder", "PandoriumOreBoulder", "ReluciteOreBoulder",
    };
    // what a TellOnly object gives when broken (the item a host's goal names): the three that break by hand; the ore boulders
    // give ore only to a drill (their damage reduction keeps every pick and weapon out)
    public static readonly (string obj, string item)[] TellGivePairs = { ("GiantMushroom", "GiantMushroom2"), ("AmberBoulder", "AmberLarva2"), ("CrystalMeteorBoulder", "CrystalMeteorShard") };
    // 재검수 N2: an item a goal may name for the same thing — "호박 애벌레" is AmberLarva (5607, the Korean name's item) while the
    // boulder drops AmberLarva2 (5503, no Korean name): a goal wanting AmberLarva opens the boulder too
    public static readonly (string obj, string item)[] TellAlsoPairs = { ("AmberBoulder", "AmberLarva") };
    // 재검수 N3: the Korean names of what the three give, for a game localization without them (the graph has none for 5502 · 5503)
    public static readonly (string item, string ko)[] GiveKo = { ("GiantMushroom2", "거대 버섯"), ("AmberLarva2", "호박 애벌레"), ("CrystalMeteorShard", "크리스털 운석 조각") };
    public static string GiveKoOf(string item) { foreach (var (i, k) in GiveKo) if (i == item) return k; return null; }
    // Korean names of the 13 (Names' order; the game graph's ko, and the look of the two it leaves unnamed — the bridge's FIND_NAMES)
    public static readonly string[] KoNames =
    {
        "거대 버섯", "고대 깃털", "조가비", "딱정벌레 날개덮깃", "호박 애벌레 바위", "크리스털 운석 바위",
        "금광석 바위", "진홍 광석 바위", "팔색석 광석 바위", "갈락사이트 광석 바위", "태양석 광석 바위", "팬더리움 광석 바위", "렐루사이트 광석 바위",
    };
    public static string Ko(string name) { int i = Array.IndexOf(Names, name); return i >= 0 ? KoNames[i] : name; }

    public static HashSet<int> IdsOf(string[] names, Func<string, int?> resolve)
    {
        var s = new HashSet<int>();
        foreach (var n in names) { var id = resolve(n); if (id.HasValue && id.Value > 0) s.Add(id.Value); }
        return s;
    }
    public static Dictionary<int, int> TellGives(Func<string, int?> resolve) => PairIds(TellGivePairs, resolve);
    public static Dictionary<int, int> TellAlso(Func<string, int?> resolve) => PairIds(TellAlsoPairs, resolve);
    static Dictionary<int, int> PairIds((string obj, string item)[] pairs, Func<string, int?> resolve)
    {
        var d = new Dictionary<int, int>();
        foreach (var (obj, item) in pairs) { var o = resolve(obj); var i = resolve(item); if (o.HasValue && o.Value > 0 && i.HasValue && i.Value > 0) d[o.Value] = i.Value; }
        return d;
    }

    // what an ore boulder gives (a drill's): its name without "Boulder" (GoldOreBoulder → GoldOre; game data 26332184: requiresDrill,
    // the seven ores GoldOre · ScarletOre · OctarineOre · GalaxiteOre · SolariteOre · PandoriumOre · ReluciteOre); null for any other kind
    public static string OreOf(string name) => name != null && name.EndsWith("OreBoulder", StringComparison.Ordinal) ? name.Substring(0, name.Length - "Boulder".Length) : null;

    // the mod's hook at every sighting of a target kind (AIMemory.ScanFinds): object id, base tile, size, remembered for the first time
    // by this member. Set by the game side (AIMemory.FindIds); null in the Unity-free tests' cut of the scan.
    public static Action<int, int2, int2, bool> Sighted;

    // 검수 사소 4: 을/를 by the last syllable (a final consonant: 을); a word not ending in Hangul: 을(를)
    public static string Eul(string w)
    {
        if (string.IsNullOrEmpty(w)) return w;
        char c = w[w.Length - 1];
        if (c < '\uAC00' || c > '\uD7A3') return w + "을(를)";
        return w + ((c - 0xAC00) % 28 != 0 ? "을" : "를");
    }

    // 8 directions in Korean (east = +x, north = +y), the sectors of AIBaseAreaAsk.Dir8 without a trigonometric call (Core rule I):
    // within 22.5° of an axis (tan 22.5° ≈ 0.4142) it is that axis, otherwise the diagonal
    public static string Dir8(double dx, double dy)
    {
        const double T = 0.41421356;
        double ax = Math.Abs(dx), ay = Math.Abs(dy);
        if (ay <= ax * T) return dx >= 0 ? "동쪽" : "서쪽";
        if (ax <= ay * T) return dy >= 0 ? "북쪽" : "남쪽";
        return dy >= 0 ? (dx >= 0 ? "북동쪽" : "북서쪽") : (dx >= 0 ? "남동쪽" : "남서쪽");
    }
    // where a tile is from the main base (or the core when no base is set): "기지(bx,by)에서 북동쪽 23칸" / "코어에서 …" / "… 바로 곁"
    public static string FromBase(int2 tile, bool baseSet, int2 baseTile)
    {
        int2 o = baseSet ? baseTile : int2.zero;
        string from = baseSet ? $"기지({o.x},{o.y})" : "코어";
        double dx = tile.x - o.x, dy = tile.y - o.y; int n = (int)Math.Round(Math.Sqrt(dx * dx + dy * dy));
        return n <= 1 ? $"{from} 바로 곁" : $"{from}에서 {Dir8(dx, dy)} {n}칸";
    }

    // Facts only for the upper LLM: what, where, from the base, and first-seen status (keep-for-host rule lives in brief.md).
    public static string SeenFact(string name, int id, int2 tile, int2 size, bool baseSet, int2 baseTile)
        => $"{Ko(name)} o:{id} tile:{tile.x},{tile.y}{(size.x * size.y > 1 ? $" {size.x}x{size.y}" : "")}, {FromBase(tile, baseSet, baseTile)} — 처음 봄";
    // gain: what the bag gained in Korean (GainText); empty: nothing came into the bag
    public static string GotFact(string name, int id, int2 tile, string gain, bool droppedNear)
        => $"길을 뚫다가 {Ko(name)} o:{id} tile:{tile.x},{tile.y} 부숨 — {(string.IsNullOrEmpty(gain) ? (droppedNear ? "가방 변화 없음, 그 자리 근처 바닥에 새로 떨어진 것이 있음(가방이 가득 찼을 수 있음)" : "가방 변화 없음") : $"얻은 것: {gain}")}";
    // the bag's gains in a person's words from AIBody.InventoryDiff ("AmberLarva2 +2, Wood -1"): "호박 애벌레 2개" — the items that
    // went up, each by its Korean name (ko: the game's localization, the ObjectID name when there is none); "" when none went up
    public static string GainText(string diff, Func<string, string> ko)
    {
        if (string.IsNullOrEmpty(diff) || diff == "변화 없음") return "";
        var parts = new List<string>();
        foreach (var raw in diff.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries))
        {
            int sp = raw.LastIndexOf(' ');
            if (sp <= 0 || !int.TryParse(raw.Substring(sp + 1).TrimStart('+'), out int n) || n <= 0) continue;
            string item = raw.Substring(0, sp), k = ko?.Invoke(item);
            parts.Add($"{(string.IsNullOrEmpty(k) ? item : k)} {n}개");
        }
        return string.Join(", ", parts);
    }
    public static string FormatGains(IReadOnlyList<FindGainFact> gains)
    {
        if (gains == null || gains.Count == 0) return "";
        var parts = new List<string>(gains.Count);
        for (int i = 0; i < gains.Count; i++)
        {
            var g = gains[i];
            if (g == null || g.Count <= 0) continue;
            string label = string.IsNullOrEmpty(g.NameKo) ? g.ItemId : g.NameKo;
            if (string.IsNullOrEmpty(label)) continue;
            parts.Add($"{label} {g.Count}개");
        }
        return parts.Count == 0 ? "" : string.Join(", ", parts);
    }

    public static string FormatEventFact(FindAlertEvent ev)
    {
        if (ev == null) return "";
        if (ev.Kind == FindAlertKind.Seen)
            return SeenFact(ev.ObjectKey, ev.ObjectId, new int2(ev.X, ev.Y), new int2(ev.W, ev.H), ev.BaseSet, new int2(ev.BaseX, ev.BaseY));
        return GotFact(ev.ObjectKey, ev.ObjectId, new int2(ev.X, ev.Y), FormatGains(ev.Gains), ev.DroppedNear);
    }

    public static string FormatEventSay(FindAlertEvent ev)
    {
        if (ev == null) return "";
        if (ev.Kind == FindAlertKind.Seen)
            return SeenSay(ev.ObjectKey, new int2(ev.X, ev.Y), ev.BaseSet, new int2(ev.BaseX, ev.BaseY));
        return GotSay(ev.ObjectKey, new int2(ev.X, ev.Y), FormatGains(ev.Gains), ev.DroppedNear);
    }

    public static string FormatBundleSay(FindAlertBundle bundle)
    {
        if (bundle?.Items == null || bundle.Items.Count == 0) return null;
        var parts = new List<string>(bundle.Items.Count);
        for (int i = 0; i < bundle.Items.Count; i++)
        {
            string t = FormatEventSay(bundle.Items[i]);
            if (!string.IsNullOrEmpty(t)) parts.Add(t);
        }
        return Bundle(parts);
    }

    // the fixed lines said in the member's name while the upper LLM is off (TEST ONLY /ai upper off; HEAD Q2): plain, "얻었어"
    public static string SeenSay(string name, int2 tile, bool baseSet, int2 baseTile) => $"{Ko(name)} 봤어 ({tile.x},{tile.y}), {FromBase(tile, baseSet, baseTile)}.";
    public static string GotSay(string name, int2 tile, string gain, bool droppedNear)
        => string.IsNullOrEmpty(gain) ? $"길 뚫다가 {Eul(Ko(name))} 부쉈어 ({tile.x},{tile.y}){(droppedNear ? ", 얻은 건 근처 바닥에 떨어졌어" : "")}." : $"길 뚫다가 {Eul(Ko(name))} 부숴 {Eul(gain)} 얻었어 ({tile.x},{tile.y}).";
    // several within the bundle window: one line, at most `max`, the rest counted
    public const float BundleSecs = 5f;
    public const int BundleMax = 5;
    public static string Bundle(IList<string> items, int max = BundleMax)
    {
        if (items == null || items.Count == 0) return null;
        int n = Math.Min(max, items.Count);
        var head = new List<string>(); for (int i = 0; i < n; i++) head.Add(items[i]);
        return string.Join(" / ", head) + (items.Count > n ? $" / 외 {items.Count - n}건" : "");
    }

    // 실기 결함 후보 2 (2026-11-27 첫채집-실기 K1:9731·9738·10334·11114, user "고침"): a sighting is taken to be told only by a member
    // that can tell now (watched by the auto planner, or the upper LLM off: the fixed line). A member that cannot (held, no goal) does
    // not hold the place: it is owed, and the next sighting by one that can — another member, or this one once watched — tells it.
    public static bool TryTake(AIFindTold t, int id, int2 tile, bool isNew, bool canTell)
    {
        if (!isNew && !t.Owed(id, tile)) return false;
        if (!canTell) { t.Defer(id, tile); return false; }
        return t.Begin(id, tile);
    }
    // the safety valve: words held for the next report while nobody watches go back after HoldReleaseSecs (the places owed again)
    public const float HoldReleaseSecs = 60f;
    public static bool HoldRelease(bool watching, bool upperOff, float heldSince, float now) => !watching && !upperOff && heldSince >= 0f && now - heldSince >= HoldReleaseSecs;

    // 검수 중요 4: what the planner does with the waiting words this tick (AIPlanner.TickFinds)
    public enum TellStep { None, Wait, Combat, Say, Report, Keep }
    public static TellStep Next(int queued, float firstAt, float now, bool inCombat, bool upperOff, bool watching)
    {
        if (queued <= 0) return TellStep.None;
        if (now - firstAt < BundleSecs && queued < BundleMax) return TellStep.Wait;   // the bundle window
        if (inCombat) return TellStep.Combat;                                           // after the fight
        if (upperOff) return TellStep.Say;                                              // the fixed line (TEST ONLY upper off)
        return watching ? TellStep.Report : TellStep.Keep;                              // the report now, or the next one
    }
}

// 첫채집 3-2: the TellOnly finds of a world, shared by every member so a find several members see is told once.
// - told: said for sure (the report carrying it was answered and taken, or the fixed line was said) — kept in
//   AIPlayers/<world>/finds-told.json as (id, base tile, time), flat numbers.
// - telling (검수 중요 3): queued or riding a report not settled yet — in memory only, so another member does not tell it too.
// - owed: dropped before it was told (the join ended, the queue was cleared): told again at its next sighting by anyone.
// - one per place, near ones once (user 2026-11-27 "개체마다, 가까운 건 묶기"): a find of a kind told or being told within
//   NearSameKind tiles is not told again (a cluster of ore boulders is told once).
public sealed class AIFindTold
{
    public const string FileName = "finds-told.json";
    public const int NearSameKind = 10;
    private readonly Dictionary<(int id, int x, int y), long> _told = new Dictionary<(int, int, int), long>();
    private readonly HashSet<(int id, int x, int y)> _telling = new HashSet<(int, int, int)>(), _owed = new HashSet<(int, int, int)>();
    public int Count => _told.Count;
    public bool Told(int id, int2 tile) => _told.ContainsKey((id, tile.x, tile.y));
    public bool Telling(int id, int2 tile) => _telling.Contains((id, tile.x, tile.y));
    public bool Owed(int id, int2 tile) => _owed.Contains((id, tile.x, tile.y));
    // whether this find is told now: no find of its kind told or being told within NearSameKind tiles (itself included)
    public bool CanTell(int id, int2 tile)
    {
        foreach (var k in _told.Keys) if (Near(k, id, tile)) return false;
        foreach (var k in _telling) if (Near(k, id, tile)) return false;
        return true;
    }
    static bool Near((int id, int x, int y) k, int id, int2 t) { if (k.id != id) return false; long dx = k.x - t.x, dy = k.y - t.y; return dx * dx + dy * dy <= (long)NearSameKind * NearSameKind; }
    // taken to be told now (true), or not (CanTell false)
    public bool Begin(int id, int2 tile)
    {
        if (!CanTell(id, tile)) return false;
        var k = (id, tile.x, tile.y); _telling.Add(k); _owed.Remove(k);
        return true;
    }
    // told for sure: those of keys being told become told (true when any did: the file is written)
    public bool Done(IEnumerable<(int id, int x, int y)> keys, long unix)
    {
        bool any = false;
        foreach (var k in keys) if (_telling.Remove(k)) { _told[k] = unix; any = true; }
        return any;
    }
    // seen by a member that cannot tell now: owed unless told or being told (실기 결함 후보 2)
    public void Defer(int id, int2 tile) { var k = (id, tile.x, tile.y); if (!_told.ContainsKey(k) && !_telling.Contains(k)) _owed.Add(k); }
    // dropped before told: owed (told again at the next sighting)
    public void Drop(IEnumerable<(int id, int x, int y)> keys) { foreach (var k in keys) if (_telling.Remove(k)) _owed.Add(k); }
    public string ToJson()
    {
        var sb = new System.Text.StringBuilder("{\"v\":1,\"told\":[");
        bool first = true;
        foreach (var kv in _told) { if (!first) sb.Append(','); first = false; sb.Append(kv.Key.id).Append(',').Append(kv.Key.x).Append(',').Append(kv.Key.y).Append(',').Append(kv.Value); }
        return sb.Append("]}").ToString();
    }
    // a missing or broken file reads as nothing told (never throws)
    public static AIFindTold Parse(string json)
    {
        var t = new AIFindTold();
        if (string.IsNullOrEmpty(json)) return t;
        int a = json.IndexOf("\"told\":[", StringComparison.Ordinal); if (a < 0) return t;
        a += 8; int b = json.IndexOf(']', a); if (b < 0) return t;
        var parts = json.Substring(a, b - a).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 3 < parts.Length; i += 4)
        {
            if (int.TryParse(parts[i].Trim(), out int id) && int.TryParse(parts[i + 1].Trim(), out int x) && int.TryParse(parts[i + 2].Trim(), out int y) && long.TryParse(parts[i + 3].Trim(), out long u))
                t._told[(id, x, y)] = u;
        }
        return t;
    }
}

// Single structured queue for one member's rare-find alerts and their confirmation keys across staged, pending, and in-flight lifetimes.
public sealed class FindAlertQueue
{
    public string World;
    private readonly List<FindAlertEvent> _staged = new List<FindAlertEvent>();
    private readonly AlertEventQueue<FindAlertBundle> _bundles = new AlertEventQueue<FindAlertBundle>();

    public int StagedCount => _staged.Count;
    public bool HasPending => _bundles.HasPending;
    public bool HasInFlight => _bundles.HasInFlight;
    public IReadOnlyList<FindAlertBundle> PendingBundles => _bundles.Pending;
    public IReadOnlyList<FindAlertBundle> InFlightBundles => _bundles.InFlight;

    public bool HasPendingSeenKeys
    {
        get
        {
            var pending = _bundles.Pending;
            for (int i = 0; i < pending.Count; i++)
                if (HasBundleSeenKeys(pending[i])) return true;
            return false;
        }
    }

    public int TotalKeyCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _staged.Count; i++)
                if (_staged[i] != null && _staged[i].HasToldKey) count++;
            count += CountKeys(_bundles.Pending);
            count += CountKeys(_bundles.InFlight);
            return count;
        }
    }

    public void Stage(FindAlertEvent ev)
    {
        if (ev == null) return;
        _staged.Add(ev);
    }

    public bool RemoveStaged(FindAlertEvent ev) => ev != null && _staged.Remove(ev);

    public FindAlertBundle FlushStagedToPending()
    {
        if (_staged.Count == 0) return null;
        var bundle = new FindAlertBundle(_staged);
        _staged.Clear();
        _bundles.Add(bundle);
        return bundle;
    }

    public List<(int id, int x, int y)> FlushStagedForSay(out FindAlertBundle bundle)
    {
        var keys = new List<(int id, int x, int y)>();
        if (_staged.Count == 0) { bundle = null; return keys; }
        bundle = new FindAlertBundle(_staged);
        _staged.Clear();
        CollectBundleKeys(bundle, keys);
        return keys;
    }

    public List<FindAlertBundle> Take()
    {
        Lost();
        return _bundles.Take(b => b.Clone());
    }

    public List<(int id, int x, int y)> Answered()
    {
        var keys = new List<(int id, int x, int y)>();
        CollectKeys(_bundles.InFlight, keys);
        _bundles.Answered();
        return keys;
    }

    // Preserves pending self-fold before joining InFlight ahead of Pending.
    public void Lost()
    {
        if (!_bundles.HasInFlight) return;
        var inFlight = _bundles.InFlight;
        var pending = _bundles.Pending;
        if (pending.Count == 0)
        {
            _bundles.Lost();
            return;
        }
        var inFlightGroup = FindAlertBundle.Combine(inFlight);
        var pendingGroup = FindAlertBundle.Combine(pending);
        var combined = FindAlertBundle.Combine(new[] { inFlightGroup, pendingGroup });
        _bundles.Answered();
        _bundles.ReplacePending(new[] { combined });
    }

    public List<(int id, int x, int y)> DropPendingOnHoldRelease()
    {
        var keys = new List<(int id, int x, int y)>();
        CollectKeys(_bundles.Pending, keys);
        _bundles.ReplacePending(null);
        return keys;
    }

    public List<(int id, int x, int y)> ReleaseAll(out string world)
    {
        world = World;
        var keys = new List<(int id, int x, int y)>();
        for (int i = 0; i < _staged.Count; i++)
            if (_staged[i] != null && _staged[i].HasToldKey) keys.Add((_staged[i].ToldId, _staged[i].ToldX, _staged[i].ToldY));
        CollectKeys(_bundles.Pending, keys);
        CollectKeys(_bundles.InFlight, keys);
        _staged.Clear();
        _bundles.Clear();
        World = null;
        return keys;
    }

    private static bool HasBundleSeenKeys(FindAlertBundle bundle)
    {
        if (bundle == null) return false;
        if (bundle.IsGroup)
        {
            for (int i = 0; i < bundle.Parts.Count; i++)
                if (HasBundleSeenKeys(bundle.Parts[i])) return true;
            return false;
        }
        var items = bundle.Items;
        if (items == null) return false;
        for (int i = 0; i < items.Count; i++)
            if (items[i] != null && items[i].HasToldKey) return true;
        return false;
    }

    private static int CountKeys(IReadOnlyList<FindAlertBundle> bundles)
    {
        int count = 0;
        for (int i = 0; i < bundles.Count; i++)
            count += CountBundleKeys(bundles[i]);
        return count;
    }

    private static int CountBundleKeys(FindAlertBundle bundle)
    {
        if (bundle == null) return 0;
        if (bundle.IsGroup)
        {
            int c = 0;
            for (int i = 0; i < bundle.Parts.Count; i++) c += CountBundleKeys(bundle.Parts[i]);
            return c;
        }
        var items = bundle.Items;
        if (items == null) return 0;
        int count = 0;
        for (int i = 0; i < items.Count; i++)
            if (items[i] != null && items[i].HasToldKey) count++;
        return count;
    }

    private static void CollectKeys(IReadOnlyList<FindAlertBundle> bundles, List<(int id, int x, int y)> dst)
    {
        for (int i = 0; i < bundles.Count; i++)
            CollectBundleKeys(bundles[i], dst);
    }

    private static void CollectBundleKeys(FindAlertBundle bundle, List<(int id, int x, int y)> dst)
    {
        if (bundle == null) return;
        if (bundle.IsGroup)
        {
            for (int i = 0; i < bundle.Parts.Count; i++)
                CollectBundleKeys(bundle.Parts[i], dst);
            return;
        }
        var items = bundle.Items;
        if (items == null) return;
        for (int i = 0; i < items.Count; i++)
        {
            var ev = items[i];
            if (ev != null && ev.HasToldKey) dst.Add((ev.ToldId, ev.ToldX, ev.ToldY));
        }
    }
}

// One member's remembered rare finds (AIMemory's State holds one).
public sealed class AIRareFindBook
{
    public struct Find { public int Id; public int2 Tile, Size; public long First, Seen; public int GoneSeen; }

    private readonly Dictionary<(int id, int2 tile), Find> _all;
    private readonly HashSet<(int, int2)> _tick = new HashSet<(int, int2)>();
    // all: the dictionary the finds are kept in (AIMemory's State._finds, a memory field of the scene journal), or a new one
    public AIRareFindBook(Dictionary<(int id, int2 tile), Find> all = null) { _all = all ?? new Dictionary<(int id, int2 tile), Find>(); }
    // the arrays stay in memory.json from the first find on (or when the loaded file had them), even when every find is
    // forgotten again: the bridge tells "no place remembered now" from "places not kept by this mod" by them
    public bool Ever;
    public int Count => _all.Count;
    public IEnumerable<Find> All => _all.Values;
    public bool TryGet(int id, int2 tile, out Find f) => _all.TryGetValue((id, tile), out f);

    public void Clear() { _all.Clear(); _tick.Clear(); Ever = false; }
    public void BeginTick() => _tick.Clear();

    // an entity of a target kind in view at its base tile. Returns whether memory.json should be saved (new, its size
    // changed, or not marked for SeenDirtySecs); isNew: it was not remembered.
    public bool Saw(int id, int2 tile, int2 size, long unix, out bool isNew)
    {
        var k = (id, tile);
        _tick.Add(k);
        isNew = !_all.TryGetValue(k, out var f);
        bool dirty = isNew || !f.Size.Equals(size) || unix - f.Seen >= AIRareFinds.SeenDirtySecs;
        if (isNew) f = new Find { Id = id, Tile = tile, First = unix };
        f.Size = size; f.Seen = unix; f.GoneSeen = 0;
        _all[k] = f;
        if (isNew) Ever = true;
        return dirty;
    }

    // after the tick's sightings: every remembered find not seen this tick whose footprint centre is in view counts a miss;
    // GoneAfterMisses in a row forget it. The forgotten ones, in the book's order.
    public List<Find> Missed(Func<float2, bool> canSee)
    {
        var gone = new List<Find>();
        List<(int, int2)> keys = null;
        foreach (var kv in _all)
        {
            if (_tick.Contains(kv.Key) || !canSee(AIRareFinds.ViewPoint(kv.Value.Tile, kv.Value.Size))) continue;
            (keys ?? (keys = new List<(int, int2)>())).Add(kv.Key);
        }
        if (keys == null) return gone;
        foreach (var k in keys)
        {
            var f = _all[k];
            f.GoneSeen++;
            if (f.GoneSeen >= AIRareFinds.GoneAfterMisses) { _all.Remove(k); gone.Add(f); }
            else _all[k] = f;
        }
        return gone;
    }

    // memory.json's arrays, ordered by (id, x, y) so the file does not depend on the order things were seen
    public void Export(out int[] id, out int[] xy, out int[] wh, out long[] first, out long[] seen)
    {
        var l = new List<Find>(_all.Values);
        l.Sort((a, b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) : a.Tile.x != b.Tile.x ? a.Tile.x.CompareTo(b.Tile.x) : a.Tile.y.CompareTo(b.Tile.y));
        id = new int[l.Count]; xy = new int[2 * l.Count]; wh = new int[2 * l.Count]; first = new long[l.Count]; seen = new long[l.Count];
        for (int i = 0; i < l.Count; i++)
        {
            id[i] = l[i].Id; xy[2 * i] = l[i].Tile.x; xy[2 * i + 1] = l[i].Tile.y; wh[2 * i] = l[i].Size.x; wh[2 * i + 1] = l[i].Size.y;
            first[i] = l[i].First; seen[i] = l[i].Seen;
        }
    }

    // from memory.json (an old file: empty arrays); an entry short of any array is left out, a missing size is 1x1
    public void Import(int[] id, int[] xy, int[] wh, long[] first, long[] seen, bool hadArrays)
    {
        _all.Clear(); _tick.Clear();
        Ever = hadArrays;
        for (int i = 0; id != null && xy != null && first != null && seen != null && i < id.Length && 2 * i + 1 < xy.Length && i < first.Length && i < seen.Length; i++)
        {
            var t = new int2(xy[2 * i], xy[2 * i + 1]);
            var size = wh != null && 2 * i + 1 < wh.Length ? AIRareFinds.Size(wh[2 * i], wh[2 * i + 1]) : new int2(1, 1);
            _all[(id[i], t)] = new Find { Id = id[i], Tile = t, Size = size, First = first[i], Seen = seen[i] };
        }
        if (_all.Count > 0) Ever = true;
    }
}
