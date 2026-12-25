// AIShare — 공용 용광로 몫을 넣은 순서로 나누기 (2026-11-19 design.md v5, session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-19-공용용광로-순서): the switch and the order book's game side. The rules are Unity-free in Core/AISmeltOrder.cs.
//  - smeltorder.off (사용자 결정 Q5: 기본 켬): every decision as before; the book is still written as a shadow (the put / take records,
//    the trim watch, memory.json). This class reads the switch.
using System;
using System.Collections.Generic;
using System.IO;
using Unity.Entities;
using UnityEngine;

public static partial class AIShare
{
    // 공용 용광로 순서 (2026-11-19 design.md v5 4-1): the one order book of every shared furnace (all members, one main thread)
    public static readonly SmeltOrderBook Order = new SmeltOrderBook();
    // 4-4: a line's state by its owner's signal (Public: an owner not in the registry — TTL, left — a Gone line, no hold; no signal while off)
    public static SmeltLineState OrderStateOf(SmeltOrderEntry e) => Order.StateOf(e, m => Registry.Get(m) != null);

    public const string SmeltOrderOffFile = "smeltorder.off";
    private static bool _sordOff, _sordSaid; private static float _sordAt = float.NegativeInfinity;
    private static string _smeltOffRoot, _smeltOffPath;
    // 고침 1 (하2): the first read (before any Tick: the planner runs first) reads the file at once — no frame on with smeltorder.off
    public static bool SmeltOrderOn { get { if (!_sordSaid) SmeltOrderSwitch(Time.realtimeSinceStartup); return !_sordOff; } }
    // the switch file, read at most every 2 s (from Tick); its SWITCH-FILE line at the first read and when it changes
    private static void SmeltOrderSwitch(float now)
    {
        if (now - _sordAt < 2f && now >= _sordAt) return;
        _sordAt = now;
        bool off = false;
        try
        {
            string root = Application.persistentDataPath;
            if (!string.Equals(_smeltOffRoot, root, StringComparison.Ordinal) || _smeltOffPath == null)
            {
                _smeltOffRoot = root;
                _smeltOffPath = Path.Combine(root, "AIPlayers", SmeltOrderOffFile);
            }
            off = AIFileFlags.Exists(_smeltOffPath);
        }
        catch { }
        if (off == _sordOff && _sordSaid) return;
        _sordOff = off; _sordSaid = true;
        AIPlayerSpikeMod.Log($"SWITCH-FILE smelt order: {(off ? "OFF (smeltorder.off: a shared furnace's shares as before; the order book is kept as a shadow only)" : "ON (default; a shared furnace's results are split by the order they went in; AIPlayers/smeltorder.off turns it off)")}");
    }

    // ---- 4-4: my signal, every tick before the publish gate (on only; off: none — every line reads Public, the shadow)
    // the (station, result) my plan still takes out (a smelt take ahead, the running take with its station found), my open deferred holds
    // (commit 3), my pickup steps ahead (commit 4) and whether I take beside that station now (HereAt: the running smelt take, the station
    // seen within 2 s and I stand within the take's reach — walking there is not Here)
    // It runs every frame for every member, so it fills the lists below and the signal it replaced last again.
    private static readonly List<PlanStep> _sigSteps = new List<PlanStep>();
    private static readonly List<SmeltOrderEntry> _sigLines = new List<SmeltOrderEntry>();
    private static readonly List<SmeltHold> _sigHolds = new List<SmeltHold>();
    private static readonly Func<PlanStep, (string station, string output)?> _pickupOf = s => PickupOf(s, _sigLines);
    private static readonly Func<PlanStep, bool> _liveStep = LiveStep;
    private static SmeltOrderSignal _sigSpare;
    private static void OrderSignalForget() { _sigSteps.Clear(); _sigLines.Clear(); _sigHolds.Clear(); _sigSpare = null; }
    private static void OrderSignalTick(World server, Entity player)
    {
        using var prof = AIFrameProf.D("share", "order");
        string me = AIAgent.Cur.Name;
        if (!SmeltOrderOn) { Order.Signals.Remove(me); return; }
        try
        {
            Order.Pickups(me).Prune(_liveStep);   // 고침 1 (중3): the links of steps that ended or left the plan go
            var st = AIPlanner.Cur.Plan;
            var steps = _sigSteps; steps.Clear(); _sigLines.Clear(); _sigHolds.Clear();
            st.KeepsSteps(steps);   // a held plan holds its order lines too
            int from = st.Keeps ? st.KeepsIndex : 0;
            var g = AIGoals.Goal; string hereSt = null, hereOut = null;
            string smeltWhere = g != null && g.kind == GoalKind.Smelt && g.mode == "take" ? AISmelt.ActiveStationKeyOrGoal(g) : "";
            if (!string.IsNullOrEmpty(smeltWhere))
            {
                string item = g.item == ObjectID.None ? null : g.item.ToString();
                steps.Add(new PlanStep("smelt", item, 0, smeltWhere, mode: "take"));
                if (AISmelt.HereAt(server, player, smeltWhere)) { hereSt = smeltWhere; hereOut = item; }
            }
            Order.LinesOf(me, _sigLines); Order.HoldsOf(me, _sigHolds);
            var sig = SmeltOrderRules.Signal(me, steps, from, _sigLines, _sigHolds, _pickupOf, hereSt, hereOut, _sigSpare);
            _sigSpare = null;
            if (Order.Signals.TryGetValue(me, out var was) && was.Same(sig)) { _sigSpare = sig; return; }
            if (was == null || was.Sig() != sig.Sig()) AIPlayerSpikeMod.Log($"SMELT-ORDER {me}: holds [{string.Join(", ", sig.Holds)}]{(sig.Picks.Count > 0 ? $" picks [{string.Join(", ", sig.Picks)}]" : "")}{(sig.Here != "" ? $" here {sig.Here}" : "")}");
            Order.Signals[me] = sig; _sigSpare = was;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("share: order signal failed (none: my lines read Public)", e); Order.Signals.Remove(me); }
    }
    // 4-1 (c): the pickup step's (station, result) — PickupOf below (6-3; 고침 1 중2 · 중3)

    // ---- 4-2 · 4-5: the book's read of one station and result as I see it (my look: out, the input's pieces, my piece in process)
    internal static SmeltAlloc OrderAlloc(string station, string output, int outN, int inPieces, int myInProcess)
        => Order.Allocate(station, output, outN, inPieces, AIAgent.Cur.Name, myInProcess, Registry.InFlightAt(output, station, NowMs), OrderStateOf);
    // the others' Now at a station as their last publishes have it (what the pool already left out — SmeltTakeFresh.Of's othersNowPublished)
    public static int OthersPublishedNow(string item, string where) { Registry.BackedAt(AIAgent.Cur.Name, item, where, out _, out _, out int on, out _); return on; }
    // 4-4 (#1): my backed shares published — my lines of each (station, result) my plan holds: Count = my Left, Now = my part of the output
    private static List<ShareBacked> OrderBacked(World server)
    {
        var res = new List<ShareBacked>(); string me = AIAgent.Cur.Name;
        if (!Order.Signals.TryGetValue(me, out var sig)) return res;
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in Order.LinesOf(me))
        {
            if (!done.Add(e.Key) || !sig.Holds.Contains(e.Key)) continue;
            AISmelt.OrderLook(server, e.Station, e.Output, out int outN, out int pieces, out int inProc);
            var a = OrderAlloc(e.Station, e.Output, outN, pieces, inProc);
            if (a.MineLeft > 0) res.Add(new ShareBacked { Item = e.Output, Where = e.Station, Count = a.MineLeft, Now = a.MineNow, Why = $"내가 넣은 {e.Input}의 결과(넣은 순서)" });
        }
        return res;
    }

    // ---- 4-3 (commit 3): the owed of a take / clear by the book — an Away line's part moved for its owner (FromOrder: its reservation, carried
    // to a chest by the deposit step right after), the public part by the claims as any surplus (DepositOwners, no backed share first: 꼭3)
    public static OwedBatchSnap NoteOwedOrder(string item, SmeltOrderTook took, string where, string toChest)
    {
        if (took == null || string.IsNullOrEmpty(item)) return null;
        string me = AIAgent.Cur.Name; long ms = NowMs; var parts = new List<OwedPartSnap>(); int n = 0;
        foreach (var (who, k) in took.Moved)
        {
            Registry.AddOwed(me, item, k, who, toChest ?? "", $"{where}에서 {who}가 먼저 넣은 몫을 옮김(상자로만)", ms, from: where, fromOrder: true);
            parts.Add(new OwedPartSnap(who, k, moved: true, surplus: false)); n += k;
        }
        int pub = took.Freed + took.UnknownDeposit;
        if (pub > 0)
        {
            RecordPublicOwed(me, item, pub, where, toChest, false, ms, parts);
            n += pub;
        }
        if (n <= 0) return null;
        var batch = new OwedBatchSnap(item, n, parts);
        AIPlayerSpikeMod.Log($"SHARE {me}: owed {AISmeltRules.FormatOwedBatch(batch)} from {where} by the order book{(string.IsNullOrEmpty(toChest) ? "" : " → " + toChest)}");
        return batch;
    }
    // 4-7: my Keep (on only) for the publish, and after it what it let go: my moved shares of those items are public now
    private static HashSet<string> OrderKeep() => SmeltOrderOn && Order.Signals.TryGetValue(AIAgent.Cur.Name, out var s) ? new HashSet<string>(s.Keep, StringComparer.Ordinal) : null;
    private static void OrderReleased(SharePublish p)
    {
        if (p.Released.Count == 0) return;
        foreach (var it in p.Released) { int n = Order.CloseMoved(p.Member, it); AIPlayerSpikeMod.Log($"SHARE {p.Member}: released {it} (its plan holds no take, deferred hold nor pickup of it){(n > 0 ? $" — moved {n} public" : "")}"); }
    }
    // 4-7: a deferred hold closed (or opened): publish at this tick (keep does not change the plan's sig — 하2)
    internal static void OrderForce() => M.Gate.Force();

    // ---- 6 (commit 4; 고침 1 중3): the owner back — its reservations, the pickup steps' links (one SmeltPickLinks per member)
    // a step of my plan (running or held) at or after its step now (a pickup link of it is live)
    private static bool LiveStep(PlanStep s) { var st = AIPlanner.Cur.Plan; if (!st.Keeps || s == null) return false; int i = st.KeepsIndexOf(s); return i >= 0 && i >= st.KeepsIndex; }
    // 6-3 PickupLink: a pickup step code put in continues the hold of (station, result) (옮김 보유 c) while it is ahead in my plan
    internal static void LinkPickup(PlanStep s, string station, string output) => Order.Pickups(AIAgent.Cur.Name).Add(s, station, output, LiveStep);
    // a step's pickup hold: the link of a pickup step code put in, else (중2) my own chest take of a result whose moved share is open
    private static (string station, string output)? PickupOf(PlanStep s, List<SmeltOrderEntry> myLines)
    {
        if (s == null) return null;
        if (Order.Pickups(AIAgent.Cur.Name).TryGet(s, out var l)) return l;
        return SmeltOrderOn ? SmeltOrderChestTake.Of(s, myLines) : null;
    }
    // 6-2 r (고침 1, review-impl 꼭1 · 하4): my order book reservations of item from that station (null: every station) — per chest my FromOrder
    // DepositFor whole (presence: a deposit just made is mine before the board shows it) and cut to the board's chest count (DepositNow), and
    // what others still carry for me (FromOrder owed), and the chest they carry it to
    internal static void OrderReserved(string item, string station, out List<(string chest, int cut, int whole)> chests, out int inBag, out string bagChest)
    {
        string me = AIAgent.Cur.Name;
        chests = Registry.OrderDeposits(me, item, StockOf(item), station);
        inBag = Registry.OrderOwedFor(me, item, station); bagChest = Registry.OrderOwedChest(me, item, station);
    }
    internal static int Whole(List<(string chest, int cut, int whole)> chests) { int n = 0; foreach (var c in chests) n += c.whole; return n; }
    // the running plan step is a pickup step for item (its goal is this take): its link. codeOnly false (중2): my own chest take of a result
    // with a moved share open counts too (its take shrinks my order deposits first and gives the book's moved share back)
    internal static bool PickupNow(string item, out string station, out string output, bool codeOnly = true)
    {
        station = output = null;
        var st = AIPlanner.Cur.Plan; var cur = st.Current;
        if (cur == null || cur.Item != item) return false;
        (string station, string output)? l = st.KindOf(cur) == AIPlanCode.Pickup && Order.Pickups(AIAgent.Cur.Name).TryGet(cur, out var lk) ? lk : ((string, string)?)null;
        if (l == null && !codeOnly && SmeltOrderOn) l = SmeltOrderChestTake.Of(cur, Order.LinesOf(AIAgent.Cur.Name));
        if (l == null) return false;
        station = l.Value.station; output = l.Value.output;
        return true;
    }
    // 6-3 ② (AIInventory.GoalDone): the running pickup step's chest holds no more of my reservation — how many it was to take and how many
    // came; false when the running step is no pickup or some of mine is still there. 고침 1 (꼭1): "no more" by the whole deposit (the board
    // may still show the chest before the deposit), or the board's cut count at 0, and either way only once it has stood LostHoldMs
    private static readonly SmeltZeroWatch _pickZero = new SmeltZeroWatch();
    internal static bool PickupDoneShort(string item, string chest, int want, int moved, out string note)
    {
        note = null;
        if (!SmeltOrderOn || !PickupNow(item, out string station, out _)) return false;
        OrderReserved(item, station, out var chests, out _, out _);
        int whole = 0, cut = 0;
        foreach (var c in chests) if (string.IsNullOrEmpty(chest) || c.chest == chest || ChestTile(c.chest) == ChestTile(chest)) { whole += c.whole; cut += c.cut; }
        if (!SmeltOrderBackJudge.PickupGone(whole, cut, _pickZero, $"{AIAgent.Cur.Name}|{ChestTile(chest)}|{item}", NowMs)) return false;
        note = SmeltOrderBack.PickupShortText(item, want, moved);
        AIPlanner.AddEventRecord(EventRecord.CraftSharePickupShort(item, want, moved), force: true);
        return true;
    }
    private static string ChestTile(string key) => AIPlanCode.TileOf(key ?? "", out int x, out int y) ? $"{x},{y}" : key ?? "";
}
