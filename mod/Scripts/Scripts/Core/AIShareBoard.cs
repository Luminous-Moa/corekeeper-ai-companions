// AIShareBoard — 공용생활 team board (2026-11-12 공용생활 설계 design.md 3 · 4, §11 N-3 · 팀 현황 대기 작업; session 코어키퍼-AI-캐릭터).
// Unity-free (core-tests BOARD); AIShare.cs fills it from each member's own memory on that member's tick and reads it
// for the report's team field, the place check and the station ranking.
//
// - The board merges what members remember (AIBase.cs:22 '본 것만 앎'): per key the latest observation wins; a key
//   seen gone stays out until a newer observation. It is the facts' source of the report, the place check and the station
//   ranking. The executor's chest picks read AIBase.KnownChests() too (with basestock.on a base chest is the base stock table's,
//   outside the bases the member's memory).
// - team.base (§11 N-3): a line head identifier (station:… / chest:…) only for what is in this member's own memory (basestock.on: every
//   table chest of a base, K4);
//   what only the board knows is said without an identifier ("Furnace 1개 @2,1 (Gemini가 봄, 내 기억엔 없음 — 가서 보면
//   씀)"). places / chests then leave out only the lines whose identifier team.base carried (KeepPlace).
// - FitTeam (M7): budgets members 900, base 1,000, shared 600 characters; drop order: shared items no other member is in
//   → members' claims · builds (item by item; never cut) → the coordinates of button stations → (salvage candidates from the 4th: maintain_options,
//   commit 11). Station keys are never dropped.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;

public sealed class BoardWarp
{
    public string Key, Id, SeenBy;
    public int X, Y;
    public long SeenMs;
}

public sealed class BoardStation
{
    public string Key = "", Kind = "";   // "station:Furnace@2,1", "Furnace"
    public int X, Y;
    public string PlacedBy = "", SeenBy = ""; public long SeenMs;
    public bool Process, Pot;            // an auto process station (furnace) / a cooking pot; neither = a button station
    public bool StateKnown;              // its slots were seen
    public long StateMs;                 // 공용 게시 틈: when those slots were seen (0: SeenMs) — the newer state wins (PutStation)
    public string InputItem = "", OutputItem = "", ComingItem = ""; public int InputN, OutputN, Coming;
    public float Left = -1f;             // seconds until all is out (-1 unknown)
    public bool Stalled, Cooking;
    // 검수 impl-1 A2: as AISmeltRules.StateText says it — the output stops the input (why), the timer is not seen, the
    // station was in view at SeenMs (else the numbers are the last observation's estimate)
    public bool Blocked, TimerHidden, Visible; public string BlockedWhy = "";
    public BoardStation Copy() => (BoardStation)MemberwiseClone();
}
public sealed class BoardChest
{
    public string Key = ""; public int X, Y;
    public bool Opened; public int Free, Slots;
    public Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);
    public IReadOnlyDictionary<StackKey, int> Stacks;   // what its stacks still take, per stack key (null: not known)
    public IReadOnlyList<(string Item, int Variation, int State)> Odd;   // its gear that is upgraded, reinforced (1) or broken (-1) (null: none, or not known)
    public string SeenBy = ""; public long SeenMs, OpenedMs;
}
// One member as the others see it (members row of team).
public sealed class BoardMember
{
    public string Name = ""; public int Index;
    public string Goal = "", Now = "", Waiting = "", Claims = "", Owed = "", Where = "";
    public float X, Y;
    public bool HasPos;
    public List<string> Builds = new List<string>();   // the base stations its plan took first (Core/AIStationIntent.cs Builds), one item each
    public List<string> Wheres = new List<string>();   // the where of every step left (the waiting plan counts, 4-2)
    public string GoalWhere = "";                      // the running goal's resolved where
    public long Ms;
    public List<string> Omitted = new List<string>();  // the words FitTeam left out of team.members for the budget (goal · now · builds · waiting · claims)
}

public sealed class ShareBoard
{
    public readonly Dictionary<string, BoardWarp> Warps = new Dictionary<string, BoardWarp>(StringComparer.Ordinal);
    public void PutWarp(BoardWarp w)
    {
        if (GoneAfter(w.Key, w.SeenMs) || Warps.TryGetValue(w.Key, out var old) && old.SeenMs > w.SeenMs) return;
        Warps[w.Key] = w;
    }

    public readonly Dictionary<string, BoardStation> Stations = new Dictionary<string, BoardStation>(StringComparer.Ordinal);
    public readonly Dictionary<string, BoardChest> Chests = new Dictionary<string, BoardChest>(StringComparer.Ordinal);
    public readonly Dictionary<string, long> Gone = new Dictionary<string, long>(StringComparer.Ordinal);
    public readonly HashSet<string> ImmuneOres = new HashSet<string>(StringComparer.Ordinal);
    public int OreGoneVersion { get; private set; }
    public bool HasOreGone { get; private set; }
    public readonly Dictionary<string, BoardMember> Members = new Dictionary<string, BoardMember>(StringComparer.Ordinal);
    // 상자분류정리 K6 (design.md 6장): the chest roles' words for the next team field (AIShare.ChestSortTeamPrep sets it before each report,
    // only while chestsort is active); null = team.base as before, byte for byte
    public ChestTeamView Sort;

    private bool GoneAfter(string key, long seenMs) => Gone.TryGetValue(key, out long g) && g >= seenMs;
    public bool IsGoneAfter(string key, long seenMs) => !string.IsNullOrEmpty(key) && GoneAfter(key, seenMs);

    public void PutBaseStationPresence(BoardStation s)
    {
        if (s == null || string.IsNullOrEmpty(s.Key)) return;
        if (Stations.ContainsKey(s.Key)) return;
        if (GoneAfter(s.Key, s.SeenMs)) return;
        var copy = s.Copy();
        copy.SeenBy = "";
        copy.PlacedBy = "";
        copy.Visible = false;
        copy.StateKnown = false;
        copy.StateMs = 0;
        copy.InputItem = "";
        copy.OutputItem = "";
        copy.ComingItem = "";
        copy.InputN = 0;
        copy.OutputN = 0;
        copy.Coming = 0;
        copy.Left = -1f;
        copy.Stalled = false;
        copy.Cooking = false;
        copy.Blocked = false;
        copy.TimerHidden = false;
        copy.BlockedWhy = "";
        Stations[copy.Key] = copy;
    }

    public void PutStation(BoardStation s)
    {
        if (s == null || string.IsNullOrEmpty(s.Key) || GoneAfter(s.Key, s.SeenMs)) return;
        if (s.StateKnown && s.StateMs <= 0) s.StateMs = s.SeenMs;
        Stations.TryGetValue(s.Key, out var old);
        // 공용 게시 틈 (fix.md 제안 2): slot states are compared by the time of their own look (StateMs, ms — AIShare uploads SmeltView.SeenMs).
        // Before, the seconds of SeenMs: two looks within one second took the last uploader's (k1a t=1955.8: Grok's 'input 1, output 0' from
        // before the 12th bar over Claude's look), and a sighting without slot state that moved SeenMs on shut out a newer state row
        if (old != null && old.StateKnown && (!s.StateKnown || old.StateMs > s.StateMs))
        {   // the board's state is newer (or this row has none): it stays; a later sighting moves the seen time and who saw it
            if (s.SeenMs >= old.SeenMs) { var k = old.Copy(); k.SeenMs = s.SeenMs; k.SeenBy = s.SeenBy; if (!string.IsNullOrEmpty(s.PlacedBy)) k.PlacedBy = s.PlacedBy; Stations[s.Key] = k; }
            return;
        }
        if (old != null && !s.StateKnown && !string.IsNullOrEmpty(old.SeenBy) && old.SeenMs > s.SeenMs) return;   // neither has a state: the latest sighting
        if (old != null && string.IsNullOrEmpty(s.PlacedBy)) s.PlacedBy = old.PlacedBy;
        Stations[s.Key] = s;
    }
    public void PutChest(BoardChest c)
    {
        if (c == null || string.IsNullOrEmpty(c.Key) || GoneAfter(c.Key, c.SeenMs)) return;
        if (Chests.TryGetValue(c.Key, out var old))
        {
            if (old.SeenMs > c.SeenMs && old.OpenedMs >= c.OpenedMs) return;
            if (old.OpenedMs > c.OpenedMs) { old.SeenMs = Math.Max(old.SeenMs, c.SeenMs); return; }   // contents: the latest opening wins
        }
        Chests[c.Key] = c;
    }
    // Marks a tile key as gone until a newer sighting; tracks ore-gone version on first insertion per ore key.
    public void MarkGone(string key, long ms)
    {
        if (string.IsNullOrEmpty(key)) return;
        bool existed = Gone.TryGetValue(key, out long prev);
        Gone[key] = existed ? Math.Max(ms, prev) : ms;
        if (Warps.TryGetValue(key, out var w) && w.SeenMs <= ms) Warps.Remove(key);
        if (Stations.TryGetValue(key, out var s) && s.SeenMs <= ms) Stations.Remove(key);
        if (Chests.TryGetValue(key, out var c) && c.SeenMs <= ms) Chests.Remove(key);
        if (key.StartsWith("ore:", StringComparison.Ordinal))
        {
            HasOreGone = true;
            if (!existed) OreGoneVersion++;
        }
    }

    public void MarkOreGone(string key, long ms, bool immune)
    {
        if (string.IsNullOrEmpty(key)) return;
        bool wasImmune = ImmuneOres.Contains(key);
        bool existed = Gone.ContainsKey(key);
        if (immune) ImmuneOres.Add(key);
        else ImmuneOres.Remove(key);
        MarkGone(key, ms);
        if (existed && wasImmune && !immune && key.StartsWith("ore:", StringComparison.Ordinal))
            OreGoneVersion++;
    }

    public bool ClearOreGone(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        bool removed = Gone.Remove(key);
        bool removedImm = ImmuneOres.Remove(key);
        if (!removed && !removedImm) return false;
        if (HasOreGone)
        {
            bool any = false;
            foreach (var k in Gone.Keys)
            {
                if (k.StartsWith("ore:", StringComparison.Ordinal)) { any = true; break; }
            }
            HasOreGone = any;
        }
        return true;
    }

    public bool IsOreImmuneGone(string key) => !string.IsNullOrEmpty(key) && ImmuneOres.Contains(key);
    public BoardChest OpenedAt(int x, int y)
    {
        foreach (var chest in Chests.Values) if (chest.Opened && chest.X == x && chest.Y == y) return chest;
        return null;
    }

    private void FillChestStock(ShareStock s, List<string> det, string item, Func<int, int, bool> inBase, Func<int, int, bool> noWay)
    {
        foreach (var c in Chests.Values)
        {
            if (!c.Opened || !inBase(c.X, c.Y)) continue;
            int n = c.Items.TryGetValue(item, out int v) ? v : 0;
            if (noWay != null && noWay(c.X, c.Y))
            {
                s.InChest[c.Key] = 0;
                if (n > 0) { s.NoWayN += n; s.NoWayIn[c.Key] = n; det.Add($"{c.Key} {n} · 가는 길 없음"); }
                continue;
            }
            s.InChest[c.Key] = n;
            if (n > 0) { s.ChestNow += n; det.Add($"{c.Key} {n}"); }
        }
        s.ChestsKnown = true;
    }

    // one item's shared stock from the board: chests and process station outputs inside a shared base (any), what is still to come.
    // noWay (the walking stock): a chest it says yes to is left out of ChestNow and its InChest is 0; what it holds is NoWayN /
    // NoWayIn and its detail part says "가는 길 없음". null: every chest as it is
    public ShareStock StockOf(string item, Func<int, int, bool> inBase, Func<int, int, bool> noWay = null)
    {
        var s = new ShareStock(); var det = new List<string>();
        FillChestStock(s, det, item, inBase, noWay);
        foreach (var b in Stations.Values)
        {
            if (!b.Process || !b.StateKnown || !inBase(b.X, b.Y) || b.OutputItem != item) continue;
            if (b.OutputN > 0) { s.StationNow += b.OutputN; det.Add($"{b.Kind}@{b.X},{b.Y} {b.OutputN}"); }
            s.StationComing += Math.Max(0, b.Coming);
            s.AtStation[b.Key] = Math.Max(0, b.OutputN) + Math.Max(0, b.Coming);   // K1
            s.StationOut[b.Key] = Math.Max(0, b.OutputN);   // 실기 1판 D3
        }
        s.Detail = string.Join("·", det);
        return s;
    }

    // Report-only base chest stock (without process stations) so report share evaluation replaces station counts once.
    public ShareStock ChestStockOf(string item, Func<int, int, bool> inBase, Func<int, int, bool> noWay = null)
    {
        var s = new ShareStock(); var det = new List<string>();
        FillChestStock(s, det, item, inBase, noWay);
        s.Detail = string.Join("·", det);
        return s;
    }

    // Collects base process-station physical reads for report-only share evaluation without mutating execution Stations.
    public List<ReportSmeltStation> ReportBaseFurnaceStations(
        Func<int, int, bool> inBase,
        IReadOnlyDictionary<string, BaseFurnaceReportState> baseFurnaces)
    {
        var list = new List<ReportSmeltStation>();
        if (inBase == null) return list;
        foreach (var b in Stations.Values)
        {
            if (b == null || !b.Process || b.Pot || !inBase(b.X, b.Y)) continue;
            BoardStation rs;
            if (baseFurnaces != null)
            {
                if (!baseFurnaces.TryGetValue(b.Key, out var entry) || !entry.HasState) continue;
                rs = entry.State;
            }
            else
            {
                if (!b.StateKnown) continue;
                rs = b;
            }
            string outItem = rs.OutputN > 0 ? (rs.OutputItem ?? "") : "";
            int outN = rs.OutputN > 0 ? rs.OutputN : 0;
            string comingItem = rs.Coming > 0 ? (!string.IsNullOrEmpty(rs.ComingItem) ? rs.ComingItem : (rs.OutputItem ?? "")) : "";
            int coming = rs.Coming > 0 ? rs.Coming : 0;
            list.Add(new ReportSmeltStation(rs.Key, inBase: true, outItem: outItem, outNow: outN, pendingItem: comingItem, pending: coming));
        }
        list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return list;
    }

    public void PutMember(BoardMember m) { if (m != null && !string.IsNullOrEmpty(m.Name)) Members[m.Name] = m; }
    public void RemoveMember(string name) { if (name != null) Members.Remove(name); }
    public void Clear() { Stations.Clear(); Warps.Clear(); Chests.Clear(); Gone.Clear(); Members.Clear(); ImmuneOres.Clear(); HasOreGone = false; OreGoneVersion++; }
    public List<BoardStation> StationsOfKind(string kind)
    {
        var l = new List<BoardStation>();
        foreach (var s in Stations.Values) if (s.Kind == kind) l.Add(s);
        l.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return l;
    }
    // 4-2: the members whose plan has a step left there, or whose running goal works there (ordered by member index)
    public List<string> WaitingFor(string key)
    {
        var l = new List<BoardMember>();
        foreach (var m in Members.Values) if (m.GoalWhere == key || m.Wheres != null && m.Wheres.Contains(key)) l.Add(m);
        l.Sort((a, b) => a.Index.CompareTo(b.Index));
        return l.ConvertAll(m => m.Name);
    }
}

// What one member's reports showed. Its running plan holds its snapshot even after that report ages out.
public sealed class ShareReportHistory
{
    public const int Capacity = 8;
    private readonly Dictionary<int, Dictionary<string, List<string>>> _shown = new Dictionary<int, Dictionary<string, List<string>>>();
    private string _boundSource;
    private Dictionary<string, List<string>> _bound;

    public void Note(int report, Dictionary<string, List<string>> stations)
    {
        _shown[report] = stations ?? new Dictionary<string, List<string>>();
        if (_shown.Count <= Capacity) return;
        int oldest = report;
        foreach (int id in _shown.Keys) oldest = Math.Min(oldest, id);
        _shown.Remove(oldest);
    }

    public void Bind(string source)
    {
        int report = AIShareBoard.ReportOf(source);
        if (report >= 0 && _shown.TryGetValue(report, out var snapshot)) _bound = snapshot;
        else if (_boundSource != source) _bound = null;
        _boundSource = source;
    }

    public ICollection<string> ShownFor(string source, string kind)
    {
        var snapshot = source == _boundSource ? _bound : null;
        if (snapshot == null)
        {
            int report = AIShareBoard.ReportOf(source);
            if (report < 0 || !_shown.TryGetValue(report, out snapshot)) return null;
        }
        return snapshot.TryGetValue(kind, out var stations) ? stations : new List<string>();
    }
}

// 3-3: what a place step does about stations placed since the report it was decided on.
public sealed class PlaceDecision
{
    public bool Go = true; public int Count;
    public string StationKind = ""; public int OrigCount; public int ReportId;
    public List<BoardStation> NewIdle = new List<BoardStation>();
    public string Text = "", Log = "";
}

// The team field's rows before they are fitted to the budget (4-3).
public sealed class TeamBaseItem
{
    public string Key = ""; public int X, Y;
    public bool Mine;
    public string SeenBy = "";
    public string State = "";
    public List<string> Waiting = new List<string>();
    public string Tag = "";
}
public sealed class TeamBaseRow
{
    public string Kind = "";
    public bool Button, Chest;
    public List<TeamBaseItem> Items = new List<TeamBaseItem>();
    public string Base = "";
    public string BaseId = "";
    public bool Outpost;
    public bool Table;
    public string ChestHead = "", SumText = "";
    public int ChestCount, OpenedCount, TotalFree;
    public string UnseenTail = "";
    public bool NoWay; public StockChest WayChest; public long NowUnix;
}
public sealed class TeamSharedRow { public string Item = "", Text = ""; public bool Related; }
// one owed row in my bag as team.mine_owed says it: the item and count, whose share (ForMember "" = surplus), moved by the order book
// from a station (FromOrder, From)
public sealed class TeamOwedFact { public string Item = "", ForMember = "", From = ""; public int Count; public bool FromOrder; }

public readonly struct BaseFurnaceReportState
{
    public BoardStation State { get; }
    public bool FreshRead { get; }
    public bool HasState => State != null && State.StateKnown && State.StateMs > 0;

    public BaseFurnaceReportState(BoardStation state, bool freshRead)
    {
        State = state;
        FreshRead = freshRead;
    }
}

public readonly struct TeamBudgetMetrics
{
    public int MembersChars { get; }
    public int BaseChars { get; }
    public int SharedChars { get; }

    public TeamBudgetMetrics(int membersChars, int baseChars, int sharedChars)
    {
        MembersChars = membersChars;
        BaseChars = baseChars;
        SharedChars = sharedChars;
    }
}

public sealed class TeamFacts
{
    private static readonly IReadOnlyList<BoardMember> EmptyMembers = Array.AsReadOnly(new BoardMember[0]);
    private static readonly IReadOnlyList<TeamBaseRow> EmptyBaseRows = Array.AsReadOnly(new TeamBaseRow[0]);
    private static readonly IReadOnlyList<TeamSharedRow> EmptySharedRows = Array.AsReadOnly(new TeamSharedRow[0]);
    private static readonly IReadOnlyList<string> EmptyStrings = Array.AsReadOnly(new string[0]);
    private static readonly IReadOnlyList<TeamOwedFact> EmptyOwed = Array.AsReadOnly(new TeamOwedFact[0]);
    private static readonly IReadOnlyList<TeamChestHeadFact> EmptyHeads = Array.AsReadOnly(new TeamChestHeadFact[0]);
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> EmptyByKind =
        new ReadOnlyDictionary<string, IReadOnlyList<string>>(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));

    private readonly HashSet<string> _shownIdSet;

    public IReadOnlyList<BoardMember> Members { get; }
    public IReadOnlyList<TeamBaseRow> KeptBaseRows { get; }
    public IReadOnlyList<TeamSharedRow> KeptSharedRows { get; }
    public IReadOnlyList<TeamOwedFact> MineOwed { get; }
    public IReadOnlyList<TeamChestHeadFact> HeadLines { get; }
    public IReadOnlyCollection<string> ShownIds => _shownIdSet;
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ShownByKind { get; }
    public IReadOnlyList<string> Dropped { get; }
    public List<CoopView> Coop = new List<CoopView>();

    public TeamFacts(
        IReadOnlyList<BoardMember> members = null,
        IReadOnlyList<TeamBaseRow> keptBaseRows = null,
        IReadOnlyList<TeamSharedRow> keptSharedRows = null,
        IReadOnlyList<TeamOwedFact> mineOwed = null,
        IReadOnlyList<TeamChestHeadFact> headLines = null,
        IEnumerable<string> shownIds = null,
        IDictionary<string, List<string>> shownByKind = null,
        IReadOnlyList<string> dropped = null,
        IList<CoopView> coop = null)
    {
        Members = members == null || members.Count == 0 ? EmptyMembers : members;
        KeptBaseRows = keptBaseRows == null || keptBaseRows.Count == 0 ? EmptyBaseRows : keptBaseRows;
        KeptSharedRows = keptSharedRows == null || keptSharedRows.Count == 0 ? EmptySharedRows : keptSharedRows;
        MineOwed = mineOwed == null || mineOwed.Count == 0 ? EmptyOwed : mineOwed;
        HeadLines = headLines == null || headLines.Count == 0 ? EmptyHeads : headLines;
        _shownIdSet = shownIds == null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(shownIds, StringComparer.Ordinal);
        if (shownByKind == null || shownByKind.Count == 0)
        {
            ShownByKind = EmptyByKind;
        }
        else
        {
            var dict = new Dictionary<string, IReadOnlyList<string>>(shownByKind.Count, StringComparer.Ordinal);
            foreach (var kv in shownByKind)
                dict[kv.Key] = kv.Value == null || kv.Value.Count == 0 ? EmptyStrings : Array.AsReadOnly(kv.Value.ToArray());
            ShownByKind = new ReadOnlyDictionary<string, IReadOnlyList<string>>(dict);
        }
        Dropped = dropped == null || dropped.Count == 0 ? EmptyStrings : dropped;
        if (coop != null && coop.Count > 0) Coop = new List<CoopView>(coop);
    }

    public bool HasShownId(string id) => id != null && _shownIdSet.Contains(id);
    public HashSet<string> CopyShownIds() => new HashSet<string>(_shownIdSet, StringComparer.Ordinal);

    public Dictionary<string, List<string>> CopyShownByKind()
    {
        var copy = new Dictionary<string, List<string>>(ShownByKind.Count, StringComparer.Ordinal);
        foreach (var kv in ShownByKind) copy[kv.Key] = new List<string>(kv.Value);
        return copy;
    }
}

public static partial class AIShareBoard
{
    public const int MembersBudget = 900, SharedBudget = 600;

    // 4-2: busy — an auto process station with something still coming and not stopped; a pot cooking; a button station never
    public static bool Busy(BoardStation s) => s != null && (s.Process ? s.StateKnown && s.Coming > 0 && !s.Stalled : s.Pot && s.Cooking);

    public static string OwedText(IEnumerable<ShareOwed> owed) => OwedText(OwedFacts(owed));
    public static string OwedText(IEnumerable<TeamOwedFact> owed)
    {
        var parts = new List<string>();
        if (owed != null) foreach (var o in owed) if (o != null) parts.Add($"{o.Item} {o.Count}({(o.ForMember == "" ? "남는 것" : o.ForMember)}){(o.FromOrder ? $"({o.From}에서 옮김)" : "")}");   // 공용 용광로 순서 하1
        return string.Join(", ", parts);
    }
    // the owed rows as values (copies)
    public static List<TeamOwedFact> OwedFacts(IEnumerable<ShareOwed> owed)
    {
        var l = new List<TeamOwedFact>();
        if (owed != null) foreach (var o in owed) if (o != null) l.Add(new TeamOwedFact { Item = o.Item, Count = o.Count, ForMember = o.ForMember, FromOrder = o.FromOrder, From = o.From });
        return l;
    }
    // team.mine_owed: "가방에 남의 몫 CopperBar 3(Claude) — 기지 공용 상자에 맡길 것"; "" when nothing is owed
    public static string MineOwedText(IEnumerable<TeamOwedFact> owed)
    {
        string text = OwedText(owed);
        return text.Length == 0 ? "" : $"가방에 남의 몫 {text} — 기지 공용 상자에 맡길 것";
    }

    // 3-2: the report number of a plan source "llm:{id}#{n}"; -1 when it has none
    public static int ReportOf(string source)
    {
        if (string.IsNullOrEmpty(source) || !source.StartsWith("llm:", StringComparison.Ordinal)) return -1;
        int at = source.LastIndexOf('#');
        return at > 0 && int.TryParse(source.Substring(at + 1), out int n) && n >= 0 ? n : -1;
    }

    // 3-3 (I1 · N4): a place of a crafting station on the shared base, decided on report reportId whose team.base showed
    // shown (the station keys of that kind; null: no snapshot). New idle ones of the kind since → Skip (count ≥ 2: that
    // many fewer). Not a station, a host goal, outside the base, no snapshot → Go. preCounted: the new ones the answer's station filter
    // (Core/AIStationIntent.cs) counted already when it cut this place's count — that many of them are not counted again.
    public static string FormatPlaceReduced(string stationKind, int origCount, int newCount, int reportId, IReadOnlyList<(string Kind, int X, int Y)> newIdle)
    {
        var news = new string[newIdle == null ? 0 : newIdle.Count];
        for (int i = 0; i < news.Length; i++) news[i] = $"{newIdle[i].Kind}@{newIdle[i].X},{newIdle[i].Y}";
        return $"place {stationKind} {origCount}개 중 {origCount - newCount}개 줄임 — 정한 보고 #{reportId} 뒤 {string.Join(", ", news)}이(가) 생겨 비어 있음; {newCount}개만 놓음";
    }

    public static PlaceDecision PlaceCheck(string kind, int count, bool isStation, bool hostGoal, bool inBase, int reportId, ICollection<string> shown, IList<BoardStation> nowOfKind, int preCounted = 0)
    {
        var d = new PlaceDecision { Count = Math.Max(1, count), StationKind = kind ?? "", OrigCount = count, ReportId = reportId };
        if (!isStation || hostGoal || !inBase) { d.Log = !isStation ? "not a crafting station" : hostGoal ? "host goal" : "outside the shared base"; return d; }
        if (shown == null) { d.Log = "PLACE-CHECK no snapshot"; return d; }
        if (nowOfKind != null) foreach (var s in nowOfKind) if (s != null && !shown.Contains(s.Key) && !Busy(s)) d.NewIdle.Add(s);
        if (preCounted > 0 && d.NewIdle.Count > 0)
        {
            int pre = Math.Min(preCounted, d.NewIdle.Count);
            d.NewIdle.RemoveRange(0, pre);
            if (d.NewIdle.Count == 0) { d.Log = $"new idle {kind} {pre}, counted when the plan came"; return d; }
        }
        if (d.NewIdle.Count == 0) { d.Log = $"no new idle {kind}"; return d; }
        int left = d.Count - d.NewIdle.Count;
        var news = d.NewIdle.ConvertAll(s => $"{s.Kind}@{s.X},{s.Y}");
        string was = shown.Count == 0 ? $"기지 {kind} 없음" : $"기지 {kind} {shown.Count}개({string.Join("·", Coords(shown))})";
        if (left <= 0)
        {
            d.Go = false; d.Count = 0;
            d.Text = $"place {kind} 건너뜀 — 정한 보고 #{reportId} 때 {was}였는데 그 뒤 {string.Join(", ", news)}을(를) 놓았고 지금 비어 있음. 가방의 {kind}는 그대로 둠. 하나 더 놓으려면 이번 team.base를 보고 다시 place를 정함";
        }
        else
        {
            d.Count = left;
            var idleCoords = new (string Kind, int X, int Y)[d.NewIdle.Count];
            for (int i = 0; i < d.NewIdle.Count; i++) idleCoords[i] = (d.NewIdle[i].Kind ?? "", d.NewIdle[i].X, d.NewIdle[i].Y);
            d.Text = FormatPlaceReduced(kind, count, left, reportId, idleCoords);
        }
        d.Log = $"PLACE-SKIP {kind} report #{reportId}: new idle {string.Join(",", d.NewIdle.ConvertAll(s => s.Key))}, place {left} of {count}";
        return d;
    }
    private static List<string> Coords(IEnumerable<string> keys)
    {
        var l = new List<string>();
        foreach (var k in keys) { int at = k.IndexOf('@'); l.Add(at >= 0 ? k.Substring(at) : k); }
        l.Sort(string.CompareOrdinal);
        return l;
    }

    // G7: the stations of a smelt in order — one whose output is empty or holds the same result first, not busy first,
    // fewer waiting plans, less time left, nearer. stations: those that make output (the caller filters by recipe).
    public static List<BoardStation> RankForSmelt(string output, string input, IList<BoardStation> stations, Func<string, int> waiting, float x, float y)
    {
        var l = new List<BoardStation>();
        if (stations == null) return l;
        foreach (var s in stations) if (s != null) l.Add(s);
        int Blocked(BoardStation s) => s.StateKnown && s.OutputN > 0 && s.OutputItem != output || s.StateKnown && s.InputN > 0 && !string.IsNullOrEmpty(input) && s.InputItem != input ? 1 : 0;
        int StateRank(BoardStation s) => Busy(s) ? 2 : s.StateKnown ? 0 : 1;
        float D(BoardStation s) => (s.X - x) * (s.X - x) + (s.Y - y) * (s.Y - y);
        l.Sort((a, b) =>
        {
            int c = Blocked(a).CompareTo(Blocked(b)); if (c != 0) return c;
            c = StateRank(a).CompareTo(StateRank(b)); if (c != 0) return c;
            c = (waiting?.Invoke(a.Key) ?? 0).CompareTo(waiting?.Invoke(b.Key) ?? 0); if (c != 0) return c;
            c = Math.Max(0f, a.Left).CompareTo(Math.Max(0f, b.Left)); if (c != 0) return c;
            c = D(a).CompareTo(D(b)); if (c != 0) return c;
            return string.CompareOrdinal(a.Key, b.Key);
        });
        return l;
    }

    private static string ProcessStateBody(BoardStation s)
    {
        if (s.Blocked)
        {
            string comingOut = !string.IsNullOrEmpty(s.ComingItem) ? s.ComingItem : "";
            string inp = s.InputN > 0 ? $"{s.InputItem} {s.InputN}{(s.Coming > 0 && !string.IsNullOrEmpty(comingOut) ? $"→{comingOut} {s.Coming}" : "")}" : "빈 칸";
            string outp = s.OutputN > 0 ? $"{s.OutputItem} {s.OutputN}" : "빈 칸";
            return $"출력이 막혀 멈춤 — 출력을 꺼내면 이어짐({s.BlockedWhy})(입력 {inp}, 출력 {outp})";
        }
        if (s.Stalled) return $"멈췄을 수 있음(입력 {s.InputItem} {s.InputN}, 출력 {s.OutputItem} {s.OutputN})";
        if (s.TimerHidden) return $"{AISmeltRules.TimerHiddenText}(입력 {s.InputItem} {s.InputN}{(s.OutputN > 0 ? $", 출력 {s.OutputItem} {s.OutputN}" : "")})";
        if (s.Coming > 0)
        {
            string comingOut = !string.IsNullOrEmpty(s.ComingItem) ? s.ComingItem : s.OutputItem;
            return $"가공 중({s.InputItem} {s.InputN}→{comingOut}{(s.Left >= 0f ? $", 약 {(int)Math.Ceiling(s.Left)}초" : "")}, 출력 {s.OutputN})";
        }
        if (s.OutputN > 0) return $"출력 {s.OutputItem} {s.OutputN}";
        return "빔";
    }

    // Formats a base process furnace's team.base state text from its report snapshot without elapsed-time estimation.
    public static string BaseStationStateText(BoardStation s, bool freshRead, long nowMs, Func<long, string> ago)
    {
        if (s == null || !s.StateKnown || s.StateMs <= 0) return "칸 미확인";
        string body = ProcessStateBody(s);
        string seen;
        if (freshRead)
        {
            seen = "방금 읽음";
        }
        else
        {
            long refMs = nowMs > 0 && s.StateMs > nowMs ? nowMs : s.StateMs;
            string agoText = ago != null ? (ago(refMs) ?? "") : AIBaseStock.Ago(nowMs > 0 ? nowMs : s.StateMs, s.StateMs);
            if (agoText.Length > 0 && !agoText.EndsWith("전", StringComparison.Ordinal)) agoText += " 전";
            seen = agoText.Length > 0 ? $"마지막 판독 {agoText}" : "마지막 판독";
        }
        return $"{body}, {seen}";
    }

    // ---- team.base rows (4-3)
    // the station state in words (검수 impl-1 A2: the words of AISmeltRules.StateText — output stopped, timer not seen, in
    // view now or the last observation's estimate and when). nowMs: now; ago(ms) "3분 전"; me: whose report it is.
    public static string StationState(BoardStation s, long nowMs, Func<long, string> ago, string me)
    {
        if (s == null || !s.Process && !s.Pot) return "";
        if (!s.StateKnown) return "칸 상태 못 봄";
        string who = string.IsNullOrEmpty(s.SeenBy) || s.SeenBy == me ? "" : s.SeenBy;
        string seen = s.Visible && nowMs - s.SeenMs <= 3000 ? (who == "" ? "" : $"{who}가 지금 봄")   /* seen now by me: said by no '화면 밖' (brief) */
            : $"화면 밖 — {(ago != null ? ago(s.SeenMs) + " " : "")}관측 기준 추정";
        string body = s.Pot ? (s.Cooking ? "요리 중" : "빔") : ProcessStateBody(s);
        return seen == "" ? body : $"{body}, {seen}";
    }
    public static string ChestState(BoardChest c, string openedAgo)
    {
        if (c == null) return "";
        if (!c.Opened) return "못 봄";
        var parts = new List<string>();
        var keys = new List<string>(c.Items.Keys); keys.Sort(string.CompareOrdinal);
        foreach (var k in keys) if (c.Items[k] > 0) parts.Add($"{k} {c.Items[k]}");
        return $"빈 칸 {c.Free}/{c.Slots} {(parts.Count == 0 ? "비어 있음" : string.Join("·", parts))}{(string.IsNullOrEmpty(openedAgo) ? "" : $"({openedAgo})")}";
    }
    // §11 여러 기지: the rows of every base, the main base first, then the outposts by distance from (fromX, fromY)
    // (AIShareBases.ReportOrder); a station / chest is its nearest base's (AIShareBases.IndexAt). Labelled by base only when an
    // outpost has a row (the main base alone: the lines as before).
    // 기지 자원 동기화 K4: stock — the base stock table (basestock.on), null: the rows as before, byte for byte
    // parts: the report's chest stock scopes (AIChestStock.Parts) — a table base's sum and its chests with no way are those of its
    // base:<id> part (the same object body.stock is made of); null: a part made here of the board's chests of that base
    public static List<TeamBaseRow> BaseRows(ShareBoard b, ICollection<string> mine, IList<ShareBase> bases, float fromX, float fromY, Func<long, string> ago, string me, long nowMs = 0, BaseStockState stock = null, IList<StockPart> parts = null, IReadOnlyDictionary<string, BaseFurnaceReportState> baseFurnaces = null)
    {
        var rows = new List<TeamBaseRow>();
        if (b == null || bases == null || bases.Count == 0) return rows;
        bool any = false;
        foreach (int i in AIShareBases.ReportOrder(bases, fromX, fromY))
        {
            var part = BaseRows(b, mine, (x, y) => AIShareBases.IndexAt(bases, x, y) == i, ago, me, nowMs, stock, bases[i].Id, bases[i].Main, parts, baseFurnaces);
            foreach (var row in part) { row.Base = bases[i].Label; row.BaseId = bases[i].Id ?? ""; row.Outpost = !bases[i].Main; any |= row.Outpost; }
            rows.AddRange(part);
        }
        if (!any) foreach (var row in rows) row.Base = "";
        return rows;
    }
    private static List<TeamBaseRow> BaseRows(ShareBoard b, ICollection<string> mine, Func<float, float, bool> inBase, Func<long, string> ago, string me, long nowMs, BaseStockState stock = null, string baseId = "base", bool main = true, IList<StockPart> parts = null, IReadOnlyDictionary<string, BaseFurnaceReportState> baseFurnaces = null)
    {
        var rows = new List<TeamBaseRow>();
        if (b == null) return rows;
        var byKind = new SortedDictionary<string, TeamBaseRow>(StringComparer.Ordinal);
        foreach (var s in b.Stations.Values)
        {
            if (s.Pot || !inBase(s.X, s.Y)) continue;   // pots: on the board from AICook; team.base leaves them to places
            if (!byKind.TryGetValue(s.Kind, out var row)) byKind[s.Kind] = row = new TeamBaseRow { Kind = s.Kind, Button = !s.Process && !s.Pot };
            bool m = mine != null && mine.Contains(s.Key);
            string stateText = s.Process && baseFurnaces != null
                ? (baseFurnaces.TryGetValue(s.Key, out var bf) && bf.HasState ? BaseStationStateText(bf.State, bf.FreshRead, nowMs, ago) : "칸 미확인")
                : StationState(s, nowMs, ago, me);
            row.Items.Add(new TeamBaseItem { Key = s.Key, X = s.X, Y = s.Y, Mine = m, SeenBy = s.SeenBy == me ? "" : s.SeenBy, State = stateText, Waiting = b.WaitingFor(s.Key) });
        }
        foreach (var row in byKind.Values) { row.Items.Sort((p, q) => string.CompareOrdinal(p.Key, q.Key)); if (!row.Button) rows.Add(row); }
        foreach (var row in byKind.Values) if (row.Button) rows.Add(row);
        var chests = new TeamBaseRow { Kind = "chest", Chest = true, BaseId = baseId ?? "" };
        var ck = new List<string>(b.Chests.Keys); ck.Sort(string.CompareOrdinal);
        StockPart sum = null; var noWay = new Dictionary<string, StockChest>(StringComparer.Ordinal); var noWayRows = new List<TeamBaseRow>();
        string scope = AIStockScope.BaseKey(baseId);
        if (parts != null) foreach (var p in parts) if (p != null && p.Scope == scope) { sum = p; break; }
        if (sum == null)
        {
            var l = new List<StockChest>();
            foreach (var k in ck) { var c = b.Chests[k]; if (!inBase(c.X, c.Y)) continue; var sc = new StockChest { Key = c.Key, X = c.X, Y = c.Y, BaseId = baseId, FromTable = true, Opened = c.Opened, Free = c.Free, Slots = c.Slots }; foreach (var kv in c.Items) sc.Items[kv.Key] = kv.Value; l.Add(sc); }
            sum = AIStockScope.Part(scope, AIStockScope.BaseLabel(baseId, main), l, true);
        }
        foreach (var c in sum.NoWay) noWay[c.Key] = c;
        foreach (var k in ck)
        {
            var c = b.Chests[k];
            if (!inBase(c.X, c.Y)) continue;
            var it = new TeamBaseItem { Key = c.Key, X = c.X, Y = c.Y, Mine = true };
            if (noWay.TryGetValue(c.Key, out var wc))
            {
                noWayRows.Add(new TeamBaseRow { Kind = "chest", Chest = true, BaseId = baseId ?? "", Table = true, NoWay = true, WayChest = wc, NowUnix = nowMs / 1000, Items = { it } });
            }
            else
            {
                chests.Items.Add(it);
                chests.ChestCount++;
                if (c.Opened) { chests.OpenedCount++; chests.TotalFree += Math.Max(0, c.Free); }
            }
        }
        if (chests.Items.Count + noWayRows.Count > 0)
        {
            chests.Table = true;
            chests.ChestHead = AIBaseStock.Head(chests.Items.Count + noWayRows.Count, stock?.Get(baseId), nowMs);
            chests.SumText = AIStockWords.SumPartItems(sum);
            chests.UnseenTail = sum.Unseen.Count > 0 ? " · " + AIStockScope.UnseenWords(sum.Unseen) : "";
            rows.Add(chests); rows.AddRange(noWayRows);
        }
        return rows;
    }
    // Renders the head prefix of a base chest summary row (base prefix, read time, and total free slots).
    public static string BaseChestHead(TeamBaseRow row)
    {
        if (row == null) return "";
        string prefix = string.IsNullOrEmpty(row.Base) ? "" : $"[{row.Base}] ";
        string head = string.IsNullOrEmpty(row.ChestHead) ? $"공용 상자 {row.ChestCount}개" : row.ChestHead;
        return row.OpenedCount > 0 ? $"{prefix}{head} · 남은 칸 {row.TotalFree}" : $"{prefix}{head}";
    }
    // Renders the unseen-chest tail of a base chest summary row (leading " · " when non-empty).
    public static string BaseChestTail(TeamBaseRow row)
    {
        if (row == null || string.IsNullOrEmpty(row.UnseenTail)) return "";
        return row.UnseenTail.StartsWith(" · ", StringComparison.Ordinal) ? row.UnseenTail : " · " + row.UnseenTail;
    }
    // One base row in words; ids: the identifiers it carried.
    public static string BaseText(TeamBaseRow row, ICollection<string> ids)
    {
        if (ids != null) CollectBaseIds(row, ids);
        return BaseText(row);
    }
    public static string BaseText(TeamBaseRow row)
    {
        if (row == null) return "";
        if (row.Chest && !row.NoWay)
        {
            string head = BaseChestHead(row);
            string items = string.IsNullOrEmpty(row.SumText) ? "없음" : row.SumText;
            string tail = BaseChestTail(row);
            return $"{head}: {items}{tail}";
        }
        string body = BaseBody(row);
        return string.IsNullOrEmpty(row.Base) ? body : $"[{row.Base}] {body}";
    }
    private static void CollectBaseIds(TeamBaseRow row, ICollection<string> ids)
    {
        if (row == null || ids == null) return;
        if (row.NoWay)
        {
            if (row.Items.Count > 0) ids.Add(row.Items[0].Key);
            return;
        }
        if (row.Chest)
        {
            for (int idx = 0; idx < row.Items.Count; idx++)
                if (row.Items[idx].Mine) ids.Add(row.Items[idx].Key);
            return;
        }
        for (int idx = 0; idx < row.Items.Count; idx++)
            if (row.Items[idx].Mine) ids.Add(row.Items[idx].Key);
    }
    private static string BaseBody(TeamBaseRow row)
    {
        string At(TeamBaseItem i) => $"@{i.X},{i.Y}";
        string Other(TeamBaseItem i) => string.IsNullOrEmpty(i.SeenBy) ? "" : $"({i.SeenBy}가 봄, 내 기억엔 없음 — 가서 보면 씀)";
        if (row.NoWay)
        {
            var it = row.Items[0];
            return AIStockWords.NoWayLine(row.WayChest, row.NowUnix, null, it.Tag);
        }
        var mineItems = new List<TeamBaseItem>();
        var others = new List<TeamBaseItem>();
        for (int idx = 0; idx < row.Items.Count; idx++)
        {
            var item = row.Items[idx];
            if (item.Mine) mineItems.Add(item);
            else others.Add(item);
        }
        if (row.Button)
        {
            var sb = new StringBuilder();
            sb.Append($"{row.Kind} {row.Items.Count}개 바로 씀");
            if (mineItems.Count > 0)
            {
                var keys = new List<string>(mineItems.Count);
                for (int idx = 0; idx < mineItems.Count; idx++) keys.Add(mineItems[idx].Key);
                sb.Append($": {string.Join(" · ", keys)}");
            }
            if (others.Count > 0)
            {
                var coords = new List<string>(others.Count);
                for (int idx = 0; idx < others.Count; idx++) coords.Add(At(others[idx]));
                string tail = Other(others[0]);
                sb.Append($"{(mineItems.Count > 0 ? " · " : ": ")}{string.Join("·", coords)}{(tail == "" ? "" : " " + tail)}");
            }
            return sb.ToString();
        }
        var states = new List<string>(row.Items.Count);
        for (int idx = 0; idx < row.Items.Count; idx++)
        {
            var i = row.Items[idx];
            string tail = i.Mine ? "" : Other(i);
            states.Add($"{(i.Mine ? i.Key : At(i))} {i.State}{(i.Waiting.Count > 0 ? $" 기다리는 계획 {i.Waiting.Count}({string.Join("·", i.Waiting)})" : "")}{(tail == "" ? "" : " " + tail)}");
        }
        return $"{row.Kind} {row.Items.Count}개: {string.Join(" · ", states)}";
    }

    // shared row text: "CopperBar — 지금 8(chest:-2,1 6·Furnace@2,1 2), 나올 것 8 | 남의 몫: Claude가 넣은 것 4, Gemini 6(먼저) | 내가 쓸 수 있는 수 지금 0·다 나오면 2 | 내 몫 4"
    // noWayN: what the chests with no way hold (counted from the walking stock): '지금' says every chest, '내가 쓸 수 있는 수' (the walking
    // share) says what it left out — "(가는 길 없는 상자 몫 5는 뺌)"; 0: the line as before
    public static string SharedText(string item, ShareCount c, string stockDetail, string othersShares, int myClaim, int noWayN = 0, bool shareError = false)
    {
        var sb = new StringBuilder();
        sb.Append($"{item} — 지금 {c.StockNow + Math.Max(0, noWayN)}{(string.IsNullOrEmpty(stockDetail) ? "" : $"({stockDetail})")}");
        if (c.Coming > 0) sb.Append($", 나올 것 {c.Coming}");
        if (!string.IsNullOrEmpty(othersShares)) sb.Append($" | 남의 몫: {othersShares}");
        if (shareError)
        {
            sb.Append($" | {AIStockScope.MineLabel} 확정 못 함(몫 계산 오류)");
        }
        else
        {
            sb.Append($" | {AIStockScope.MineLabel} 지금 {c.MineNow}·다 나오면 {c.MineWithComing}{AIStockWords.SharedNoWay(noWayN)}");
            if (myClaim > 0 || c.MyBacked > 0) sb.Append($" | 내 몫 {myClaim + c.MyBacked}");
        }
        return sb.ToString();
    }

    // ---- FitTeamFacts: deep-copies inputs, fits rows to budgets in drop order without mutating inputs
    public static string BuildsText(BoardMember m) => m?.Builds == null ? "" : string.Join(" · ", m.Builds);
    static readonly string[] OmitOrder = { "goal", "now", "builds", "waiting", "claims" };
    public static string OmittedText(BoardMember m) => m?.Omitted == null || m.Omitted.Count == 0 ? "" : string.Join(",", Array.FindAll(OmitOrder, f => m.Omitted.Contains(f)));
    public static int MemberChars(BoardMember m) => m == null ? 0 : (m.Name.Length + m.Goal.Length + m.Now.Length + BuildsText(m).Length + m.Waiting.Length + m.Claims.Length + m.Owed.Length + m.Where.Length + 70
        + (m.Omitted.Count > 0 ? 14 + OmittedText(m).Length : 0));
    private static List<string> HeadTexts(IList<TeamChestHeadFact> heads) { var l = new List<string>(); if (heads != null) for (int i = 0; i < heads.Count; i++) l.Add(AIChestReport.HeadText(heads[i])); return l; }
    private static int Sum(IList<string> l) { int n = 0; if (l != null) for (int i = 0; i < l.Count; i++) n += l[i].Length + 3; return n; }

    private static StockChest CopyStockChest(StockChest c)
    {
        if (c == null) return null;
        return new StockChest
        {
            Key = c.Key ?? "", X = c.X, Y = c.Y, BaseId = c.BaseId ?? "",
            FromTable = c.FromTable, Opened = c.Opened, Stale = c.Stale, Fresh = c.Fresh,
            Free = c.Free, Slots = c.Slots, Tag = c.Tag ?? "",
            Role = c.Role ?? ChestRoleFact.None, InView = c.InView, JustLooked = c.JustLooked, GoalTargeted = c.GoalTargeted,
            Items = c.Items == null ? new Dictionary<string, int>(StringComparer.Ordinal) : new Dictionary<string, int>(c.Items, StringComparer.Ordinal),
            Way = c.Way,
        };
    }

    private static TeamBaseItem CopyBaseItem(TeamBaseItem it)
    {
        if (it == null) return new TeamBaseItem();
        return new TeamBaseItem
        {
            Key = it.Key ?? "", X = it.X, Y = it.Y, Mine = it.Mine,
            SeenBy = it.SeenBy ?? "", State = it.State ?? "",
            Waiting = it.Waiting == null ? new List<string>() : new List<string>(it.Waiting),
            Tag = it.Tag ?? "",
        };
    }

    private static TeamBaseRow CopyBaseRow(TeamBaseRow r)
    {
        var copy = new TeamBaseRow
        {
            Kind = r.Kind ?? "", Button = r.Button, Chest = r.Chest,
            Base = r.Base ?? "", BaseId = r.BaseId ?? "", Outpost = r.Outpost, Table = r.Table,
            ChestHead = r.ChestHead ?? "", SumText = r.SumText ?? "",
            ChestCount = r.ChestCount, OpenedCount = r.OpenedCount, TotalFree = r.TotalFree,
            UnseenTail = r.UnseenTail ?? "",
            NoWay = r.NoWay, WayChest = CopyStockChest(r.WayChest),
            NowUnix = r.NowUnix,
        };
        if (r.Items != null)
            for (int i = 0; i < r.Items.Count; i++)
                copy.Items.Add(CopyBaseItem(r.Items[i]));
        return copy;
    }

    private static BoardMember CopyMemberForFit(BoardMember m)
    {
        return new BoardMember
        {
            Name = m.Name ?? "", Index = m.Index, Goal = m.Goal ?? "", Now = m.Now ?? "",
            Builds = m.Builds == null ? new List<string>() : new List<string>(m.Builds),
            Waiting = m.Waiting ?? "", Claims = m.Claims ?? "", Owed = m.Owed ?? "", Where = m.Where ?? "",
            Wheres = m.Wheres == null ? new List<string>() : new List<string>(m.Wheres),
            GoalWhere = m.GoalWhere ?? "", Ms = m.Ms,
        };
    }

    public static TeamFacts FitTeamFacts(
        IList<BoardMember> members,
        IList<TeamBaseRow> baseRows,
        IList<TeamSharedRow> shared,
        IEnumerable<TeamOwedFact> mineOwed,
        int membersBudget = MembersBudget,
        int sharedBudget = SharedBudget,
        IList<TeamChestHeadFact> headLines = null,
        IList<CoopView> coop = null)
        => FitTeamFacts(members, baseRows, shared, mineOwed, out _, membersBudget, sharedBudget, headLines, coop);

    public static TeamFacts FitTeamFacts(
        IList<BoardMember> members,
        IList<TeamBaseRow> baseRows,
        IList<TeamSharedRow> shared,
        IEnumerable<TeamOwedFact> mineOwed,
        out TeamBudgetMetrics metrics,
        int membersBudget = MembersBudget,
        int sharedBudget = SharedBudget,
        IList<TeamChestHeadFact> headLines = null,
        IList<CoopView> coop = null)
    {
        var dropped = new List<string>();
        var head = new List<TeamChestHeadFact>();
        if (headLines != null)
            for (int i = 0; i < headLines.Count; i++)
                if (headLines[i] != null) head.Add(new TeamChestHeadFact { Fill = headLines[i].Fill, HostEvent = headLines[i].HostEvent });
        var owed = new List<TeamOwedFact>();
        if (mineOwed != null)
            foreach (var o in mineOwed)
                if (o != null) owed.Add(new TeamOwedFact { Item = o.Item ?? "", Count = o.Count, ForMember = o.ForMember, FromOrder = o.FromOrder, From = o.From });

        // shared: unrelated items from the back, then related items from the back
        var sh = new List<TeamSharedRow>();
        if (shared != null)
            for (int i = 0; i < shared.Count; i++)
                if (shared[i] != null)
                    sh.Add(new TeamSharedRow { Item = shared[i].Item ?? "", Text = shared[i].Text ?? "", Related = shared[i].Related });
        int ShChars() { int n = 0; for (int i = 0; i < sh.Count; i++) n += sh[i].Text.Length + 3; return n; }
        for (int i = sh.Count - 1; i >= 0 && ShChars() > sharedBudget; i--) if (!sh[i].Related) { dropped.Add("shared:" + sh[i].Item); sh.RemoveAt(i); }
        for (int i = sh.Count - 1; i >= 0 && ShChars() > sharedBudget; i--) { dropped.Add("shared:" + sh[i].Item); sh.RemoveAt(i); }

        // members: claims, builds item by item from the end, then waiting -> now -> goal whole
        var ms = new List<BoardMember>();
        if (members != null)
            for (int i = 0; i < members.Count; i++)
                if (members[i] != null) ms.Add(CopyMemberForFit(members[i]));
        int MChars() { int n = 0; for (int i = 0; i < ms.Count; i++) n += MemberChars(ms[i]); return n; }
        for (int i = ms.Count - 1; i >= 0 && MChars() > membersBudget; i--) if (ms[i].Claims != "") { ms[i].Claims = ""; ms[i].Omitted.Add("claims"); dropped.Add("members.claims:" + ms[i].Name); }
        for (int i = ms.Count - 1; i >= 0 && MChars() > membersBudget; i--)
            while (ms[i].Builds.Count > 0 && MChars() > membersBudget) { ms[i].Builds.RemoveAt(ms[i].Builds.Count - 1); if (!ms[i].Omitted.Contains("builds")) { ms[i].Omitted.Add("builds"); dropped.Add("members.builds:" + ms[i].Name); } }
        foreach (var field in new[] { "waiting", "now", "goal" })
            for (int i = ms.Count - 1; i >= 0 && MChars() > membersBudget; i--)
            {
                var m = ms[i];
                if (field == "waiting" && m.Waiting != "") m.Waiting = "";
                else if (field == "now" && m.Now != "") m.Now = "";
                else if (field == "goal" && m.Goal != "" && m.Goal != "없음") m.Goal = "";
                else continue;
                m.Omitted.Add(field); dropped.Add("members." + field + ":" + m.Name);
            }

        // base: deep-copied rows kept whole without budget truncation
        int headChars = Sum(HeadTexts(head));
        var rows = new List<TeamBaseRow>();
        if (baseRows != null)
            for (int i = 0; i < baseRows.Count; i++)
                if (baseRows[i] != null) rows.Add(CopyBaseRow(baseRows[i]));
        if (!rows.Exists(r => r.Outpost)) foreach (var r in rows) r.Base = "";
        var shownIds = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<string>(rows.Count);
        for (int i = 0; i < rows.Count; i++) lines.Add(BaseText(rows[i], shownIds));
        var shownByKind = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            if (r.Chest) continue;
            if (!shownByKind.TryGetValue(r.Kind, out var l)) shownByKind[r.Kind] = l = new List<string>();
            foreach (var it in r.Items) l.Add(it.Key);
        }
        metrics = new TeamBudgetMetrics(MChars(), headChars + Sum(lines), ShChars());
        return new TeamFacts(
            Array.AsReadOnly(ms.ToArray()),
            Array.AsReadOnly(rows.ToArray()),
            Array.AsReadOnly(sh.ToArray()),
            Array.AsReadOnly(owed.ToArray()),
            Array.AsReadOnly(head.ToArray()),
            shownIds,
            shownByKind,
            Array.AsReadOnly(dropped.ToArray()),
            coop);
    }

    public static string FormatMemberWhere(string baseWhere, bool hasPos, float memberX, float memberY, float viewerX, float viewerY)
    {
        if (string.IsNullOrEmpty(baseWhere) || !hasPos || float.IsNaN(viewerX) || float.IsNaN(viewerY)
            || float.IsInfinity(viewerX) || float.IsInfinity(viewerY) || float.IsNaN(memberX) || float.IsNaN(memberY)
            || float.IsInfinity(memberX) || float.IsInfinity(memberY))
            return baseWhere ?? "";
        double dx = memberX - viewerX, dy = memberY - viewerY;
        int d = (int)Math.Round(Math.Sqrt(dx * dx + dy * dy));
        return $"{baseWhere}(나와 {d}칸)";
    }

    public static string StationKey(string kind, int x, int y) => $"station:{kind}@{x},{y}";
    public static string ChestKey(string kind, int x, int y) => $"chest:{kind}@{x},{y}";
    public static TeamFacts BuildTeam(ShareBoard b, string me, ICollection<string> mine, float bx, float by, List<TeamSharedRow> shared, IEnumerable<TeamOwedFact> mineOwed, Func<long, string> ago, long nowMs = 0)
        => BuildTeam(b, me, mine, new[] { new ShareBase("base", true, (int)Math.Round(bx), (int)Math.Round(by)) }, bx, by, shared, mineOwed, ago, out _, nowMs);
    public static TeamFacts BuildTeam(ShareBoard b, string me, ICollection<string> mine, IList<ShareBase> bases, float fromX, float fromY, List<TeamSharedRow> shared, IEnumerable<TeamOwedFact> mineOwed, Func<long, string> ago, long nowMs = 0, BaseStockState stock = null, Func<string, List<string>> builds = null, IList<StockPart> parts = null, IReadOnlyDictionary<string, BaseFurnaceReportState> baseFurnaces = null, IList<CoopView> coop = null)
        => BuildTeam(b, me, mine, bases, fromX, fromY, shared, mineOwed, ago, out _, nowMs, stock, builds, parts, baseFurnaces, coop);
    public static TeamFacts BuildTeam(ShareBoard b, string me, ICollection<string> mine, IList<ShareBase> bases, float fromX, float fromY, List<TeamSharedRow> shared, IEnumerable<TeamOwedFact> mineOwed, Func<long, string> ago, out TeamBudgetMetrics metrics, long nowMs = 0, BaseStockState stock = null, Func<string, List<string>> builds = null, IList<StockPart> parts = null, IReadOnlyDictionary<string, BaseFurnaceReportState> baseFurnaces = null, IList<CoopView> coop = null)
    {
        var members = new List<BoardMember>();
        if (b != null) foreach (var m in b.Members.Values) if (m.Name != me) members.Add(new BoardMember { Name = m.Name, Index = m.Index, Goal = m.Goal, Now = m.Now, Builds = builds?.Invoke(m.Name) ?? new List<string>(), Waiting = m.Waiting, Claims = m.Claims, Owed = m.Owed, Where = FormatMemberWhere(m.Where, m.HasPos, m.X, m.Y, fromX, fromY), Wheres = m.Wheres, GoalWhere = m.GoalWhere, Ms = m.Ms });
        members.Sort((p, q) => p.Index.CompareTo(q.Index));
        var rows = BaseRows(b, mine, bases, fromX, fromY, ago, me, nowMs, stock, parts, baseFurnaces);
        var sort = b?.Sort;
        var head = sort == null ? null : AIChestReport.Apply(rows, sort, b.Chests);
        return FitTeamFacts(members, rows, shared, mineOwed, out metrics, MembersBudget, SharedBudget, head, coop);
    }
    public static bool HasTeam(TeamFacts t) => t != null && (t.Members.Count > 0 || t.HeadLines.Count > 0 || t.KeptBaseRows.Count > 0 || t.KeptSharedRows.Count > 0 || MineOwedText(t.MineOwed) != "" || (t.Coop != null && t.Coop.Count > 0));
    public static string SmeltLoadOnly(string key, string output, int expected) => $"{key}: 내가 넣은 기록 {output} {expected}개분";

    // Read-only static helpers over ShareBoard / ShareRegistry for report-side walks (no state mutation).
    public static int WaitingCount(ShareBoard b, string key) => b == null ? 0 : b.WaitingFor(key).Count;
    public static int ReadOwedForOthers(ShareRegistry reg, string member, string item) => reg == null ? 0 : reg.OwedForOthers(member, item);
    public static BoardChest ReadOpenedAt(ShareBoard b, int x, int y) => b == null ? null : b.OpenedAt(x, y);

    public static ShareStock ReadStockOf(ShareBoard b, string item, IList<ShareBase> bases, HashSet<(int, int)> noWay, Func<ShareBase, float, float, bool?> area = null)
    {
        if (b == null) return new ShareStock();
        return b.StockOf(item, (x, y) => AIShareBases.IndexAt(bases, x, y, AIShareBases.R, area) >= 0, noWay == null ? null : (Func<int, int, bool>)((x, y) => noWay.Contains((x, y))));
    }

    public static ShareBudget ReadBudget(ShareRegistry reg, ShareBoard b, string member, IEnumerable<string> items, IList<ShareBase> bases, HashSet<(int, int)> noWay, long nowMs, string planSource, Func<ShareBase, float, float, bool?> area = null)
    {
        if (reg == null) return null;
        return reg.Budget(member, items, it => ReadStockOf(b, it, bases, noWay, area), nowMs, planSource ?? "", it => ReadStockOf(b, it, bases, null, area));
    }

    // members.now: the plan step, else the idle work's state, else nothing
    public static string NowText(int index, int count, string stepText, string idleWork)
    {
        if (!string.IsNullOrEmpty(stepText) && count > 0) return $"{index + 1}/{count} {stepText}";
        if (!string.IsNullOrEmpty(stepText)) return stepText;
        return string.IsNullOrEmpty(idleWork) ? "" : "대기 작업: " + idleWork;
    }

    // members.now when the member's plan is held at its blocked step
    public static string HeldNowText(int index, int count, string idleWork)
    {
        string head = count > 0 ? $"붙잡힘({Math.Max(0, index) + 1}/{count}단계)" : "붙잡힘";
        return string.IsNullOrEmpty(idleWork) ? head : $"{head} · 대기 작업: {idleWork}";
    }

    public static List<string> RenderBaseLines(TeamFacts t)
    {
        var lines = new List<string>();
        if (t == null) return lines;
        for (int i = 0; i < t.HeadLines.Count; i++) lines.Add(AIChestReport.HeadText(t.HeadLines[i]));
        for (int i = 0; i < t.KeptBaseRows.Count; i++) lines.Add(BaseText(t.KeptBaseRows[i]));
        return lines;
    }

    public static List<string> RenderSharedLines(TeamFacts t)
    {
        var lines = new List<string>();
        if (t == null) return lines;
        for (int i = 0; i < t.KeptSharedRows.Count; i++) lines.Add(t.KeptSharedRows[i].Text);
        return lines;
    }

    public static TeamBudgetMetrics MeasureTeam(TeamFacts t)
    {
        if (t == null) return default;
        int mChars = 0;
        for (int i = 0; i < t.Members.Count; i++) mChars += MemberChars(t.Members[i]);
        return new TeamBudgetMetrics(mChars, Sum(RenderBaseLines(t)), Sum(RenderSharedLines(t)));
    }

    // Returns a defensive copy of the shown station/chest IDs from TeamFacts.
    public static HashSet<string> ShownIdsOf(TeamFacts t)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (t != null && t.ShownIds != null)
            foreach (var id in t.ShownIds) ids.Add(id);
        return ids;
    }

    // Returns the member names whose current activity ("now") was kept in team.members.
    public static HashSet<string> ShownMemberNames(TeamFacts t)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (t == null || t.Members == null) return names;
        for (int i = 0; i < t.Members.Count; i++)
        {
            var m = t.Members[i];
            if (m == null || string.IsNullOrEmpty(m.Name)) continue;
            bool nowOmitted = false;
            if (m.Omitted != null)
            {
                for (int j = 0; j < m.Omitted.Count; j++)
                {
                    if (string.Equals(m.Omitted[j], "now", StringComparison.Ordinal)) { nowOmitted = true; break; }
                }
            }
            if (!nowOmitted) names.Add(m.Name);
        }
        return names;
    }

    // Renders TeamFacts into the report's team JSON object without a leading comma.
    public static string RenderTeamJson(TeamFacts t, Func<string, string> esc)
        => RenderTeamWithIds(t, esc).Json;

    internal static (string Json, List<string> Ids) RenderTeamWithIds(TeamFacts t, Func<string, string> esc)
    {
        if (t == null) return ("", null);
        string E(string s) => esc == null ? (s ?? "") : esc(s ?? "");
        var sb = new StringBuilder();
        sb.Append("\"team\":{\"members\":[");
        for (int i = 0; i < t.Members.Count; i++)
        {
            var m = t.Members[i]; if (i > 0) sb.Append(',');
            sb.Append($"{{\"name\":\"{E(m.Name)}\"");
            if (m.Goal != "" && m.Goal != "없음") sb.Append($",\"goal\":\"{E(m.Goal)}\"");
            if (m.Now != "") sb.Append($",\"now\":\"{E(m.Now)}\"");
            if (m.Builds != null && m.Builds.Count > 0) sb.Append($",\"builds\":\"{E(BuildsText(m))}\"");
            if (m.Waiting != "") sb.Append($",\"waiting\":\"{E(m.Waiting)}\"");
            if (m.Claims != "") sb.Append($",\"claims\":\"{E(m.Claims)}\"");
            if (m.Owed != "") sb.Append($",\"owed\":\"{E(m.Owed)}\"");
            sb.Append($",\"where\":\"{E(m.Where)}\"");
            if (m.Omitted != null && m.Omitted.Count > 0) sb.Append($",\"omitted\":\"{OmittedText(m)}\"");
            sb.Append('}');
        }
        sb.Append("],\"base\":[");
        var baseLines = RenderBaseLines(t);
        for (int i = 0; i < baseLines.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(E(baseLines[i])).Append('"');
        }
        sb.Append("],\"shared\":[");
        for (int i = 0; i < t.KeptSharedRows.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(E(t.KeptSharedRows[i].Text)).Append('"');
        }
        sb.Append(']');
        string mineOwed = MineOwedText(t.MineOwed);
        if (mineOwed != "") sb.Append($",\"mine_owed\":\"{E(mineOwed)}\"");
        var (coopJson, shown) = AIReportStock.RenderCoopWithIds(t.Coop, esc);
        if (!string.IsNullOrEmpty(coopJson)) sb.Append(",\"coop\":").Append(coopJson);
        sb.Append('}');
        return (sb.ToString(), shown);
    }
}
