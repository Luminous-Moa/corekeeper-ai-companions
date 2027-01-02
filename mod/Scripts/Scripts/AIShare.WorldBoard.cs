// Observations uploaded to the world board and the team report built from them.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIShare
{
    public static readonly ShareBoard Board = new ShareBoard();

    // §11 팀 현황 대기 작업: the running idle work's state in words for members.now ("기지 안 기다림" / "기지 밖 CopperOre
    // 캐는 중"), read in the member's own scope (AIAgent.Cur). dev-3a's idle work provides it; "" until then.
    public static Func<string> IdleWorkNow = () => "";

    // a tile inside a shared base — §11 여러 기지: any of the world's bases (BaseChestRadius round the main base or an outpost)
    public static bool InSharedBase(int x, int y) => AIShareBases.InAny(SharedBases(), x, y);
    // the tidy's place: inside the main base (T1 · T2 and their chests are the main base's only)
    public static bool InMainBaseWithin(float x, float y, int marginTiles) => AIShareBases.InMainWithin(SharedBases(), x, y, marginTiles);
    public static bool InMainBase(float x, float y) => AIShareBases.InMain(SharedBases(), x, y);
    // explicit bag tidy: inside the main base or within MainTidyMarginTiles of its boundary (excluding outposts)
    public static bool CanTidyAt(float x, float y) => AIShareBases.CanTidyAt(SharedBases(), x, y);
    // the base (x, y) is in (the nearest one within the radius); false: none
    public static bool BaseAt(float x, float y, out ShareBase b) => AIShareBases.At(SharedBases(), x, y, out b);
    // two places in one base (the place check counts the stations of the base it places in)
    public static bool SameBase(float x, float y, float x2, float y2) => AIShareBases.SameBase(SharedBases(), x, y, x2, y2);
    // the base a member at (x, y) works in: the one it stands in, else the main base
    public static ShareBase StandingBase(float x, float y) => AIShareBases.Standing(SharedBases(), x, y);

    // impl-5-share-review S1 · K7: a walk draw from a shared base place the board knows — a chest draw from a base chest someone
    // opened (on the board), a station draw from a base station, a near draw beside a base station (a near draw with no station
    // named: kept). Anything else is outside the shares (no claim; the others' shares do not limit it either).
    private static bool InSharedPlace(ShareDraw d)
    {
        if (string.IsNullOrEmpty(d.Where)) return d.Source == ShareDraw.Near;
        if (!AIPlanCode.TileOf(d.Where, out int x, out int y) || !InSharedBase(x, y)) return false;
        if (d.Source != ShareDraw.Chest) return true;
        return Board.OpenedAt(x, y) != null;
    }
    // impl-5-share-review S1: of near units of item in the chests beside a station at (sx, sy), how many lie in a shared base's
    // board-known chests (the shares count only those) — none for a station outside every base; the rest is outside the shares and
    // always usable (DrawNeed.NearOutside = near − this)
    public static int NearShared(string item, int sx, int sy, int near)
    {
        if (near <= 0 || !InSharedBase(sx, sy)) return 0;
        int n = 0;
        foreach (var c in Board.Chests.Values)
            if (c.Opened && InSharedBase(c.X, c.Y) && AIShareRules.InRadius(c.X, c.Y, sx, sy, AISmeltRules.ChestRange) && c.Items.TryGetValue(item, out int k)) n += Math.Max(0, k);
        return Math.Min(near, n);
    }

    // a member saw a station / chest gone from its tile (AIMemory / AIBase forgot it): out of the board until seen again
    public static void NoteGone(string key) { try { if (AIBaseStockReader.GoneIsReread(key)) return; Board.MarkGone(key, NowMs); } catch (Exception e) { AIPlayerSpikeMod.LogError("share: gone mark failed", e); } }

    private static string _boardWorld = "";

    internal static bool IsBoardWorld(string worldId)
        => !string.IsNullOrEmpty(worldId)
           && string.Equals(worldId, AIPlayerSpikeMod.WorldId, StringComparison.Ordinal)
           && (string.IsNullOrEmpty(_boardWorld) || string.Equals(_boardWorld, worldId, StringComparison.Ordinal));

    public static void NoteOreGone(string key, bool immune)
    {
        try
        {
            if (string.IsNullOrEmpty(key)) return;
            string w = AIPlayerSpikeMod.WorldId;
            if (!string.IsNullOrEmpty(w)) _boardWorld = w;
            Board.MarkOreGone(key, NowMs, immune);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("share: ore gone mark failed", e); }
    }

    public static void ClearOreGone(string key)
    {
        try { if (!string.IsNullOrEmpty(key)) Board.ClearOreGone(key); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("share: ore gone clear failed", e); }
    }

    public static bool IsOreGone(string key, long seenUnix)
        => !string.IsNullOrEmpty(key) && Board.HasOreGone && Board.IsGoneAfter(key, seenUnix * 1000L);

    public static bool IsOreImmuneGone(string key) => Board.IsOreImmuneGone(key);

    // ------------------------------------------------------------------ the board from this member's memory (4-1)
    private static void UploadMemory(World server, string me, long ms)
    {
        AIMemory.PruneActivatedWarps(server);
        foreach (var w in AIMemory.AllLockedWarps()) Board.PutWarp(w.Share(me));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in AISmelt.SeenFacts(server))
        {
            var v = f.view;
            if (!AISmeltRules.TryStationTile(v.Key, out int x, out int y)) continue;
            seen.Add(v.Key);
            Board.PutStation(new BoardStation { Key = v.Key, Kind = v.Station, X = x, Y = y, SeenBy = me, SeenMs = v.SeenMs > 0 ? v.SeenMs : v.SeenUnix * 1000, Process = true, StateKnown = true,
                InputItem = v.InputItem, InputN = v.InputN, OutputItem = string.IsNullOrEmpty(v.OutputItem) ? f.output : v.OutputItem, OutputN = f.outNow, Coming = f.coming, Left = f.left, Stalled = f.stalled,
                Blocked = f.blocked != null, BlockedWhy = f.blocked ?? "", TimerHidden = f.timerHidden, Visible = v.Visible });   // 검수 impl-1 A2
        }
        foreach (var s in AIMemory.AllStations())
        {
            string key = AIPlaces.ObjectId("station", s.id.ToString(), s.tile.x, s.tile.y);
            if (s.id == ObjectID.SalvageAndRepairStation) AIFirstRepair.Seen(s.tile.x, s.tile.y);   // 수리대 챙기기 (설계 2.4): one standing in a base's reach is the world's first (no notice) — nothing with firstrepair.off
            if (seen.Contains(key)) { if (s.placed && Board.Stations.TryGetValue(key, out var b0) && string.IsNullOrEmpty(b0.PlacedBy)) b0.PlacedBy = me; continue; }
            bool pot = AICook.IsPotItem(server, s.id);
            if (pot || !AIPlaceGoal.TryIsSharedBaseFacility(server, s.id, out bool board) || !board) continue;   // pots come from AICook (below: the pots this member saw, with their slots)
            Board.PutStation(new BoardStation { Key = key, Kind = s.id.ToString(), X = s.tile.x, Y = s.tile.y, SeenBy = me, SeenMs = s.seenUnix * 1000, PlacedBy = s.placed ? me : "", Process = AISmelt.IsProcessStation(server, s.id), Pot = pot });
        }
        foreach (var bp in AICook.BoardPots(me)) Board.PutStation(bp);   // the base pots: the board's Busy / state words
        foreach (var c in AIBase.OwnChests())
        {
            var bc = new BoardChest { Key = AIPlaces.ObjectId("chest", c.id.ToString(), c.tile.x, c.tile.y), X = c.tile.x, Y = c.tile.y, Opened = c.openedUnix != 0, Free = c.free, Slots = c.slots, Stacks = c.stacks, SeenBy = me, SeenMs = c.seenUnix * 1000, OpenedMs = c.openedUnix * 1000 };
            foreach (var kv in c.items) bc.Items[kv.Key.ToString()] = kv.Value;
            if (AIBaseStockReader.Upload(bc)) continue;
            Board.PutChest(bc);
        }
    }
    // Keys of stations and chests known to this member, including base-synced non-pot stations and base table chests.
    internal static HashSet<string> MyKeys()
    {
        var k = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in AIMemory.AllStations())
        {
            string key = AIPlaces.ObjectId("station", s.id.ToString(), s.tile.x, s.tile.y);
            if (!IsBaseGone(key, s.seenUnix)) k.Add(key);
        }
        foreach (var key in AIBaseStationSync.BaseStationKeys(Board, AIBaseStockReader.BaseOf)) k.Add(key);
        foreach (var c in AIBase.OwnChests()) k.Add(AIPlaces.ObjectId("chest", c.id.ToString(), c.tile.x, c.tile.y));
        foreach (var r in BaseChestRows()) k.Add(r.Row.Key);
        return k;
    }

    // Returns true when key lies inside a base and was marked gone on the board at or after seenUnix.
    public static bool IsBaseGone(string key, long seenUnix)
    {
        if (string.IsNullOrEmpty(key) || !AIPlanCode.TileOf(key, out int x, out int y)) return false;
        if (AIBaseStockReader.BaseOf(x, y) == null) return false;
        return Board.IsGoneAfter(key, seenUnix * 1000L);
    }

    // Returns board stations inside any base, optionally filtered and ordered by key.
    public static List<BoardStation> BaseBoardStations(Func<BoardStation, bool> filter = null)
    {
        var list = new List<BoardStation>();
        foreach (var s in Board.Stations.Values)
        {
            if (s == null || AIBaseStockReader.BaseOf(s.X, s.Y) == null) continue;
            if (filter != null && !filter(s)) continue;
            list.Add(s);
        }
        list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return list;
    }

    // Records a direct successful process-station slot read into the shared base station report state.
    public static bool RecordBaseStationReportState(BoardStation state)
        => AIBaseStationSync.RecordReportState(Board, AIBaseStockReader.StationState, state, AIBaseStockReader.BaseOf);

    // Reads the latest successful report-only base process-station slot copy and whether it was read in this report pass.
    public static bool TryGetBaseStationReportState(string key, out BoardStation state, out bool freshRead)
        => AIBaseStationSync.TryGetReportState(Board, AIBaseStockReader.StationState, key, AIBaseStockReader.BaseOf, out state, out freshRead);

    // Fallback snapshot of base process-station report states when KnownStations is unavailable.
    internal static Dictionary<string, BaseFurnaceReportState> SnapshotBaseFurnaceReportStates()
    {
        var map = new Dictionary<string, BaseFurnaceReportState>(StringComparer.Ordinal);
        foreach (var b in BaseBoardStations(s => s.Process))
        {
            bool ok = TryGetBaseStationReportState(b.Key, out var state, out bool fresh);
            map[b.Key] = new BaseFurnaceReportState(ok ? state : null, ok && fresh);
        }
        return map;
    }

    // 2-3 (I11) · §11 여러 기지 (2026-11-13): the main base — the world's (AIBase.WorldBase: the host's, else the core (0,0)); no
    // member's own base record is read. host: the host set it.
    public static (int x, int y, bool host) SharedBase() { var m = AIBase.WorldBase(); return m.set ? (m.x, m.y, true) : (0, 0, false); }
    // every shared base: the world's bases (AIBase.WorldBases — the main base first, then the outposts), read once a frame. Do
    // not change the list.
    private static List<ShareBase> _bases; private static int _basesFrame = -1;
    public static List<ShareBase> SharedBases()
    {
        int f = Time.frameCount;
        if (_bases != null && f == _basesFrame) return _bases;
        var l = new List<ShareBase>();
        foreach (var b in AIBase.WorldBases()) l.Add(new ShareBase(b.id, b.main, b.x, b.y));
        _bases = l; _basesFrame = f;
        return l;
    }
    // 검수 L4: the world's base list changed (AIBase.ChangeWorldBase) — the next SharedBases reads it again, in this frame too
    // (SharedBase, read straight from AIBase, and SharedBases never disagree within the frame of a change)
    internal static void BasesChanged() { _bases = null; _basesFrame = -1; }
    // 기지 자원 동기화 #35 (review G3): the base stock table's rows (copies, with Live · ReadMs · Missed · Seeded and the base's Stale), by
    // key; what KnownChests and the logs read instead of Board.Chests (K3). Empty-handed of the table's facts while basestock.on is off
    public static List<BaseStockRowView> BaseChestRows() => AIBaseStock.Rows(Board, AIBaseStockReader.State, AIBaseStockReader.BaseOf);
    public static BaseStockRowView BaseChestRow(int x, int y) { foreach (var r in BaseChestRows()) if (r.Row.X == x && r.Row.Y == y) return r; return null; }
    // the outposts (the bases but the main one)
    public static List<ShareBase> Outposts() => SharedBases().FindAll(b => !b.Main);

    // one member as the others see it (team.members, 4-3)
    private static BoardMember MemberRow(AIAgent a, AIPlanQueue st, List<PlanStep> steps, float3 pos)
    {
        var g = AIGoals.Goal;
        var r = new BoardMember { Name = a.Name, Index = a.Index, Ms = NowMs };
        r.Goal = st.Active && steps.Count > 0 ? steps[steps.Count - 1].Text
            : st.IsHeld && st.Held.Steps != null && st.Held.Steps.Count > 0 ? st.Held.Steps[st.Held.Steps.Count - 1].Text
            : g != null && g.IsReal ? g.Text : "없음";
        string idle = "";
        if (!st.Active) { try { idle = IdleWorkNow?.Invoke() ?? ""; } catch (Exception e) { AIPlayerSpikeMod.LogError("share: idle work words failed", e); } }
        r.Now = st.Active
            ? AIShareBoard.NowText(st.Index, st.Count, st.Current?.Text ?? "", idle)
            : st.IsHeld
                ? AIShareBoard.HeldNowText(st.Held.Index, st.Held.Steps?.Count ?? 0, idle)
                : AIShareBoard.NowText(-1, 0, g != null && g.IsReal ? g.Text : "", idle);
        string takeKey = g != null && g.kind == GoalKind.Smelt && g.mode == "take" ? AISmelt.ActiveStationKeyOrGoal(g) : "";
        if (!string.IsNullOrEmpty(takeKey) && Board.Stations.TryGetValue(takeKey, out var bs) && bs.Coming > 0)
            r.Waiting = $"{bs.OutputItem} — {bs.Kind}@{bs.X},{bs.Y} 약 {(int)Math.Ceiling(Math.Max(0f, bs.Left))}초";
        r.Claims = ClaimsText(a.Name); r.Owed = OwedText(a.Name);
        // §11 여러 기지: in an outpost its id; in the main base / outside every base the distance to the main base as before
        var (bx, by, _) = SharedBase();
        int d = (int)Math.Round(math.distance(pos.xz, new float2(bx, by)));
        if (BaseAt(pos.x, pos.z, out var sb) && !sb.Main) r.Where = $"전초기지 {sb.Id} {(int)Math.Round(math.distance(pos.xz, new float2(sb.X, sb.Y)))}칸";
        else r.Where = AIShareBases.InBase(AIShareBases.Main(SharedBases()), pos.x, pos.z, AIShareBases.WordsRadius) ? $"기지 {d}칸" : $"기지 밖 {d}칸";   // K2a (R7): the one base judgement
        r.X = pos.x; r.Y = pos.z; r.HasPos = true;
        r.Wheres.AddRange(st.KeepsWheresAhead());   // a held plan's places too: another member's idle sort leaves them
        if (_hostStore.TryGetValue(a.Name ?? "", out var host) && g != null && ReferenceEquals(host.Goal, g)) foreach (var next in host.Next) r.Wheres.Add(AIStoreRoute.WhereOf(next));   // the host store's chests after this one
        r.GoalWhere = g != null && g.IsReal ? (g.kind == GoalKind.Smelt ? AISmelt.ActiveStationKeyOrGoal(g) : g.where ?? "") : "";
        return r;
    }

    private static readonly Func<int, int, bool> BoardBase = InSharedBase;
    public static ShareStock StockOf(string item) => Board.StockOf(item, BoardBase);
    // the walking stock: the chests this member found no way to lately left out (AIShare.Usable, Budget: a take walks to the chest)
    private static readonly Func<int, int, bool> ChestNoWay = AIChestStock.NoWayAt;
    public static ShareStock ReachStockOf(string item) => Board.StockOf(item, BoardBase, ChestNoWay);

    // G7: the stations that make output, best first (the caller's recipe filter: stations of the kinds given)
    public static List<BoardStation> RankForSmelt(string output, string inputItem, ICollection<string> kinds = null)
    {
        var (bx, by, _) = SharedBase();
        var l = new List<BoardStation>();
        foreach (var s in Board.Stations.Values) if (s.Process && (kinds == null || kinds.Contains(s.Kind))) l.Add(s);
        return AIShareBoard.RankForSmelt(output, inputItem, l, k => Board.WaitingFor(k).Count, bx, by);
    }
    public static List<BoardStation> StationsOfKind(string kind) => Board.StationsOfKind(kind);

    // ------------------------------------------------------------------ the report's team field (4-3 · 4-4, 커밋 5)
    // Builds the report's team facts snapshot or returns null when nothing needs reporting.
    internal static TeamFacts TeamGather(
        int reportId,
        out HashSet<string> shown,
        out HashSet<string> members,
        IReadOnlyDictionary<string, BaseFurnaceReportState> baseFurnaces,
        long nowMs,
        IReadOnlyDictionary<string, ReportItemShare> reportShareEvals,
        IList<CoopView> coop)
    {
        shown = new HashSet<string>(StringComparer.Ordinal); members = new HashSet<string>(StringComparer.Ordinal);
        long ms = nowMs > 0 ? nowMs : NowMs;
        var a = AIAgent.Cur; var me0 = M; var (bx, by, _) = SharedBase();
        float fx = me0.Placed ? me0.X : bx, fy = me0.Placed ? me0.Y : by;
        var t = AIShareBoard.BuildTeam(Board, a.Name, MyKeys(), SharedBases(), fx, fy, SharedRows(a.Name, baseFurnaces, ms, reportShareEvals), MineOwedFacts(a.Name), ms0 => AIMemory.Ago(ms0 / 1000), out TeamBudgetMetrics metrics, ms, AIBaseStockReader.State, AIPlanner.StationBuildsFor, AIChestStock.Parts(), baseFurnaces, coop);
        if (!AIShareBoard.HasTeam(t)) return null;
        NoteShown(reportId, t.CopyShownByKind());
        shown = t.CopyShownIds(); foreach (var m in t.Members) if (!m.Omitted.Contains("now")) members.Add(m.Name);
        int baseCount = t.HeadLines.Count + t.KeptBaseRows.Count;
        AIPlayerSpikeMod.Log($"SHARE {a.Name}: team for report #{reportId}: members {t.Members.Count} ({metrics.MembersChars} chars), base {baseCount} ({metrics.BaseChars}), shared {t.KeptSharedRows.Count} ({metrics.SharedChars}), coop {t.Coop.Count}, ids {t.ShownIds.Count}{(t.Dropped.Count > 0 ? ", dropped " + string.Join(",", t.Dropped) : "")}");
        return t;
    }
    // team.shared: every item a claim, backed share, deposit or owed entry of any member is on
    private static List<TeamSharedRow> SharedRows(
        string me,
        IReadOnlyDictionary<string, BaseFurnaceReportState> baseFurnaces = null,
        long nowMs = 0,
        IReadOnlyDictionary<string, ReportItemShare> precomputedEvals = null)
    {
        long ms = nowMs > 0 ? nowMs : NowMs;
        var baseStations = Board.ReportBaseFurnaceStations(BoardBase, baseFurnaces);
        var items = new SortedSet<string>(StringComparer.Ordinal); var related = new HashSet<string>(StringComparer.Ordinal);
        void Note(string member, string item) { if (string.IsNullOrEmpty(item)) return; items.Add(item); if (member != me) related.Add(item); }
        foreach (var e in Registry.Members) { foreach (var c in e.Claims) Note(e.Member, c.Item); foreach (var b in e.Backed) Note(e.Member, b.Item); foreach (var o in Registry.Owed(e.Member)) Note(e.Member, o.Item); foreach (var d in Registry.DepositFor(e.Member)) Note(e.Member, d.Item); }
        if (SmeltOrderOn && baseStations.Count > 0)
        {
            var baseKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < baseStations.Count; i++) baseKeys.Add(baseStations[i].Key);
            foreach (var k in Order.Keys)
            {
                int sep = k.IndexOf('|');
                if (sep <= 0 || sep + 1 >= k.Length) continue;
                string stKey = k.Substring(0, sep), output = k.Substring(sep + 1);
                if (!baseKeys.Contains(stKey)) continue;
                foreach (var oe in Order.Lines(stKey, output))
                    if (oe.Left > 0 && OrderStateOf(oe) != SmeltLineState.Public) Note(oe.Member, oe.Output);
            }
        }
        if (precomputedEvals != null)
        {
            foreach (var kv in precomputedEvals)
            {
                if (kv.Value == null) continue;
                if (kv.Value.OtherStationBacked.Count > 0)
                    foreach (var (who, cnt) in kv.Value.OtherStationBacked)
                        if (cnt > 0) Note(who, kv.Key);
                if (!kv.Value.Valid) items.Add(kv.Key);
            }
        }
        var rows = new List<TeamSharedRow>();
        foreach (var it in items)
        {
            var eval = precomputedEvals != null && precomputedEvals.TryGetValue(it, out var cached) && cached != null
                ? cached
                : EvaluateReportItemForReport(me, it, baseStations, ms, includeOutsideBase: false);
            var st = eval.Stock ?? new ShareStock();
            var c = eval.Valid ? eval.Count : new ShareCount { StockNow = st.ChestNow + st.StationNow, Coming = st.StationComing, Detail = st.Detail ?? "" };
            var others = new List<string>(); int myClaim = 0;
            var mine = Registry.Get(me); var myC = mine?.Claims.Find(x => x.Item == it);
            foreach (var (who, cnt) in eval.OtherStationBacked)
                if (cnt > 0) others.Add($"{who}가 넣은 것 {cnt}");
            foreach (var e in Registry.Members)
            {
                foreach (var b in e.Backed)
                    if (b.Item == it && e.Member != me && (b.Where ?? "").StartsWith("chest:", StringComparison.Ordinal))
                        others.Add($"{e.Member}가 넣은 것 {b.Count}");
                foreach (var cl in e.Claims)
                {
                    if (cl.Item != it) continue;
                    if (e.Member == me) { myClaim += cl.Count; continue; }
                    bool first = myC == null || ShareRegistry.Earlier(cl, e.Index, myC, mine.Index);
                    others.Add($"{e.Member} {cl.Count}{(first ? "(먼저)" : "(나중)")}");
                }
                foreach (var o in Registry.OwedSummed(e.Member)) if (o.Item == it && e.Member != me) others.Add($"{e.Member} 가방 {o.Count}(상자로 가는 중)");
                foreach (var d in Registry.DepositFor(e.Member)) if (d.Item == it && e.Member != me) others.Add($"{e.Member}에게 맡겨진 것 {d.Count}");
            }
            rows.Add(new TeamSharedRow { Item = it, Related = related.Contains(it), Text = AIShareBoard.SharedText(it, c, st.Detail, string.Join(", ", others), myClaim, st.NoWayN, shareError: !eval.Valid) });
        }
        return rows;
    }
    // team.mine_owed: what my bag holds of others' shares (copies; the words are AIShareBoard.MineOwedText's)
    private static List<TeamOwedFact> MineOwedFacts(string me) => AIShareBoard.OwedFacts(Registry.OwedSummed(me));

    public const int ShownKeep = ShareReportHistory.Capacity;
    public static void NoteShown(int reportId, Dictionary<string, List<string>> byKind) => M.Reports.Note(reportId, byKind);
    public static void BindShown(string source) => M.Reports.Bind(source);
    public static ICollection<string> ShownFor(string source, string kind) => M.Reports.ShownFor(source, kind);
}
