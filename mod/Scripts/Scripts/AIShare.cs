// Publishes each member’s plan and coordinates the shared registry, world board and furnace book on the game thread.
using System;
using System.Collections.Generic;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIShare
{
    public static readonly ShareRegistry Registry = new ShareRegistry();
    // The current member's publication and last sampled game position, with its report and transfer state.
    private sealed class Mine
    {
        public ShareWalk Walk, WalkMiss;
        public readonly SharePublishGate Gate = new SharePublishGate();   // 공용 게시 틈: the plan words and the look published last (Force = the old Sig = "")
        public float CountAt = -1f; public int CountPub, CountPlan, CountLook, CountPeriod, CountHeld;   // the counts at the last 'publishes in 60 s' line
        public readonly ShareTidyGate Tidy = new ShareTidyGate();   // 검수 impl-1 B7: one per member
        public string LogLine = "";
        public World Server; public Entity Player; public float X, Y; public bool Placed;   // 커밋 6: the last tick's world and position (DepositSteps)
        public readonly HashSet<string> Said = new HashSet<string>(StringComparer.Ordinal);   // events said once (no deposit chest)
        public readonly ShareReportHistory Reports = new ShareReportHistory();
        public readonly ShareDepositState Deposits = new ShareDepositState();
        public readonly ShareTakeCut TakeCut = new ShareTakeCut();
        public string LastSigSource;
        public int LastSigIndex = -1, LastSigCount = -1, LastSigGoalRev = -1;
        public bool LastSigHeld;
        public string LastSig;
    }
    private static readonly Dictionary<string, Mine> _mine = new Dictionary<string, Mine>(StringComparer.Ordinal);
    private static Mine M { get { string n = AIAgent.Cur.Name; if (!_mine.TryGetValue(n, out var m)) _mine[n] = m = new Mine(); return m; } }
    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static long NowUnixMs => NowMs;
    // the current member's position as its last share tick read it (false: none yet)
    internal static bool MyPos(out float x, out float y) { var m = M; x = m.X; y = m.Y; return m.Placed; }
    // the current member's last walk record (PublishWalk), or null
    internal static ShareWalk MyWalk => M.Walk;
    // Read-only static helpers for report-side walks (resolved through Core/AIShareBoard).
    internal static int WaitingCount(string key) => AIShareBoard.WaitingCount(Board, key);
    internal static int OwedForOthersReadOnly(string item) => AIShareBoard.ReadOwedForOthers(Registry, AIAgent.Cur.Name, item);
    internal static BoardChest OpenedAtReadOnly(int x, int y) => AIShareBoard.ReadOpenedAt(Board, x, y);

    // ------------------------------------------------------------------ publish (1-6, M6)
    public static void Tick(World server, Entity player, float now)
    {
        SmeltOrderSwitch(now);   // 공용 용광로 순서: smeltorder.off (AIShare.SmeltOrder.cs)
        var a = AIAgent.Cur; var m = M; var st = AIPlanner.Cur.Plan;
        long ms = NowMs;
        AIBaseStockReader.Watch(server);
        AIBaseStockReader.ReadDue(server, "tick");
        SortTick(server, player);   // 상자분류정리 K7: chestsort turned off → the sort carries' marks go; SORT-AUDIT every 5 min (off from the start: nothing)
        DeferTick(server, player);   // 상자분류정리 D-S1: the carried list — the world's file read once, cut to the bag (off: nothing)
        foreach (var gone in Registry.Expire(ms)) { Board.RemoveMember(gone); AIPlayerSpikeMod.Log($"SHARE {gone}: dropped (no publish for {(int)AIShareRules.TtlSeconds} s, not held)"); }
        string stSource = st.Source ?? "";
        int stIndex = st.Index, stCount = st.Count, goalRev = AIGoals.GoalRevision;
        bool held = AITestControl.Held;
        if (m.LastSig == null || !string.Equals(m.LastSigSource, stSource, StringComparison.Ordinal)
            || m.LastSigIndex != stIndex || m.LastSigCount != stCount || m.LastSigGoalRev != goalRev || m.LastSigHeld != held)
        {
            m.LastSigSource = stSource; m.LastSigIndex = stIndex; m.LastSigCount = stCount; m.LastSigGoalRev = goalRev; m.LastSigHeld = held;
            m.LastSig = $"{stSource}|{stIndex}|{stCount}|{goalRev}|{held}";
        }
        string sig = m.LastSig;
        // 공용 게시 틈 (fix.md 제안 1): what I see of my stations (each one's input / output, my put records' put / taken) is part of the
        // gate — a station that changed is published at the next tick (no oftener than LookRepublishSeconds), not up to 2 s later
        long look = 0;
        try { look = AISmelt.ShareLookSig(); } catch (Exception e) { AIPlayerSpikeMod.LogError("share: look sig failed (the plan words only)", e); }
        OrderSignalTick(server, player);   // 공용 용광로 순서 4-4: my signal before the gate (off: none)
        CountLine(a.Name, m, now);
        if (m.Gate.Due(sig, look, now) == null) return;
        float3 pos = AIBody.Pos(server, player);
        m.Server = server; m.Player = player; m.X = pos.x; m.Y = pos.z; m.Placed = true;
        CapOwed(server, player, a.Name);
        DepositsPassed(st, a.Name, ms);
        UploadMemory(server, a.Name, ms);
        // claims: the walk record of this plan (dev-3a's walk hands it over); none without one. A held plan keeps its claims and
        // backed shares: its walk record stays and is read against the held queue (Keeps*)
        bool keeps = st.Keeps; string source = keeps ? st.KeepsSource : ""; int index = st.KeepsIndex;
        var steps = keeps ? st.KeepsSteps() : new List<PlanStep>();
        var backed = PutBacked(server, st, steps);   // 1-3-3 ①: my put results while my plan still takes them (SmeltLoad.Taken)
        var claims = new List<ShareClaim>();
        var p = new SharePublish { Member = a.Name, Index = a.Index, Source = source, Held = AITestControl.Held, Backed = backed, X = pos.x, Y = pos.z, Keep = OrderKeep() };   // 공용 용광로 순서 4-7: Keep (off: null)
        bool fits = keeps && m.Walk != null && m.Walk.Fits(source, steps, index);
        if (keeps && m.Walk != null && !fits && m.WalkMiss != m.Walk) { m.WalkMiss = m.Walk; AIPlayerSpikeMod.Log($"SHARE {a.Name}: the walk record does not fit the plan now ({m.Walk.PlanSource} {m.Walk.AtIndex + 1}/{m.Walk.StepCount} vs {source} {index + 1}/{steps.Count}); no claims until the next PublishWalk"); }
        if (fits)
        {
            // 검수 impl-1 B4: what was deposited for me covers my draws too (never published as Backed: Count reads the deposits)
            var cover = new List<ShareBacked>(backed); cover.AddRange(Registry.DepositBacked(a.Name));
            claims = AIShareClaims.Derive(a.Name, source, m.Walk, steps, index, AIShareRules.Scope, AIShareRules.ScopeSteps, cover, InSharedPlace);
            foreach (var d in m.Walk.Draws) if (!d.PlanAdded && d.Step >= index) p.RawDraw[d.Item] = (p.RawDraw.TryGetValue(d.Item, out int n) ? n : 0) + d.N;
        }
        p.Claims = claims;
        p.DrawsKnown = !keeps || fits;   // 검수 impl-2 B-5: a walk that does not fit the plan now says nothing of its draws: the deposits for me stay
        p.ProgressSig = AIShareRules.ProgressSig(p.Source, index, StepProgressNow(server, player), TakeStationState());
        var released = Registry.PublishNote(p, ms);
        OrderReleased(p);   // 공용 용광로 순서 4-7: what this publish let go — my moved shares of it public (MovedClosed)
        if (released != null) { AIPlayerSpikeMod.Log("SHARE " + a.Name + ": " + ShareRegistry.FormatClaimsReleased(released)); AIPlanner.AddEventRecord(EventRecord.ShareClaimsReleased(released), force: false); }
        Board.PutMember(MemberRow(a, st, steps, pos));
        string line = $"claims [{ClaimsText(a.Name)}] owed [{OwedText(a.Name)}] backed [{BackedText(a.Name)}] source {p.Source}{(p.Held ? " held" : "")}";
        if (line != m.LogLine) { m.LogLine = line; AIPlayerSpikeMod.Log($"SHARE {a.Name}: {line}"); }
    }
    // 공용 게시 틈: how often this member published in the last minute and why (the cost of the look-driven publish; one line a minute)
    private const float CountSeconds = 60f;
    private static void CountLine(string me, Mine m, float now)
    {
        if (m.CountAt < 0f) { m.CountAt = now; return; }
        if (now - m.CountAt < CountSeconds) return;
        var g = m.Gate; int n = g.Published - m.CountPub;
        if (n > 0) AIPlayerSpikeMod.Log($"SHARE {me}: publishes in {(int)Math.Round(now - m.CountAt)} s: {n} (plan {g.ByPlan - m.CountPlan}, look {g.ByLook - m.CountLook}, period {g.ByPeriod - m.CountPeriod}; look changes held {g.LookHeld - m.CountHeld} ticks)");
        m.CountAt = now; m.CountPub = g.Published; m.CountPlan = g.ByPlan; m.CountLook = g.ByLook; m.CountPeriod = g.ByPeriod; m.CountHeld = g.LookHeld;
    }

    // a member left (DisposeThinWorld): its claims, backed shares, owed and board row go at once (1-4)
    public static void Withdraw(string member)
    {
        if (string.IsNullOrEmpty(member)) return;
        Registry.Withdraw(member, SmeltOrderOn); Board.RemoveMember(member); _mine.Remove(member); AIBase.ForgetKnown(member);   // G-6a-1; 공용 용광로 순서 4-7: on — what others carry for it is surplus
        Order.Withdraw(member);   // 공용 용광로 순서 8장: its lines are public (Gone), their places kept; its pickup links go
        SortWithdrawn(member);   // 상자분류정리 K7 review-k7 L1: its kept sort carries come back when it comes in again (nothing while off)
        AIPlanner.StationBoard.Remove(member);   // 시설 계획 겹침: its row of base stations taken goes with it
        AIPlayerSpikeMod.Log($"SHARE {member}: withdrawn (left the world)");
    }
    // the world was left (DisposeAll): everything goes
    public static void Clear() { Registry.Clear(); Board.Clear(); _mine.Clear(); AIBaseStockReader.State.Clear(); AIBaseStockReader.StationState.Clear(); AIBaseStockReader.Hold.Clear(); Order.Clear(); }

    // dev-3a's plan walk hands its record over (design.md 10절 1); the next Tick derives the claims from it. 검수 impl-1 A4:
    // the record is used only while it fits the plan now (ShareWalk.Fits: source, step count, the steps' words, the
    // running step); otherwise this member claims nothing. So call it after Fill, after every InsertBefore, at every
    // StartNextStep and whenever the running step's progress changes (a take of 6 that received 4 claims 2 only after
    // a new walk). An unstamped record is stamped with the plan as it is now.
    public static void PublishWalk(ShareWalk walk)
    {
        if (walk == null) return;
        var m = M; m.Walk = walk; m.Gate.Force();
        if (walk.StepCount < 0) { var st = AIPlanner.Cur.Plan; walk.Stamp(st.Source, st.Active ? st.Steps() : new List<PlanStep>(), st.Index); }
    }

    private static long StepProgressNow(World server, Entity player)
    {
        try
        {
            var g = AIGoals.Goal;
            if (g != null && g.kind == GoalKind.Smelt) { AISmelt.StepProgress(out int put, out int got); return put * 1000L + got; }
            return AIGoals.StepProgress(server, player, out _, out _, out _, out long prog) ? prog : 0;
        }
        catch { return 0; }
    }
    // the running smelt take station's output / time left on the board (progress words, 1-4)
    private static string TakeStationState()
    {
        var g = AIGoals.Goal;
        string stKey = g != null && g.kind == GoalKind.Smelt && g.mode == "take" ? AISmelt.ActiveStationKeyOrGoal(g) : "";
        if (string.IsNullOrEmpty(stKey) || !Board.Stations.TryGetValue(stKey, out var s)) return "";
        return $"{s.OutputN}|{(int)Math.Ceiling(Math.Max(0f, s.Left))}";
    }


    // §11 N-1 · R4 (검수 impl-1 B9): the running plan step's walk take of item (what is left of it, dev-3a's walk from the running
    // step) and my later shared draws of it within the claim scope. false when the walk record does not fit the plan now.
    // 검수 impl-2 B-4: station — the station the executor takes at; atStation false (stepTake 0) when the walk took this step's
    // item at another station (a take with no where: the walk's pick and the executor's may differ) — then the walk's take
    // says nothing of this station's need (ShareWalk.StepTakeAt).
    public static bool WalkNeed(string item, string station, out int stepTake, out int later, out bool atStation)
    {
        stepTake = later = 0; atStation = false;
        var m = M; var st = AIPlanner.Cur.Plan;
        if (!st.Active || m.Walk == null || string.IsNullOrEmpty(item)) return false;
        var steps = st.Steps();
        if (!m.Walk.Fits(st.Source, steps, st.Index)) return false;
        string named = st.Index >= 0 && st.Index < steps.Count ? steps[st.Index]?.Where : null;
        atStation = m.Walk.StepTakeAt(st.Index, item, station, !string.IsNullOrEmpty(station) && named == station, out stepTake);
        int end = AIShareRules.ScopeEnd(steps, st.Index, AIShareRules.Scope, AIShareRules.ScopeSteps);
        later = end > st.Index ? m.Walk.LaterDraw(item, st.Index, end) : 0;
        return true;
    }

    // ------------------------------------------------------------------ /ai share (test)
    public static void Command(World server, Entity player, string[] parts)
    {
        if (parts.Length > 2 && string.Equals(parts[2], "owe", StringComparison.OrdinalIgnoreCase)) { OweCommand(server, player, parts); return; }
        var a = AIAgent.Cur; var (bx, by, host) = SharedBase();
        var sb = new StringBuilder();
        var outs = Outposts();
        sb.Append($"[시험용] {a.Name} 공용: {AIShareBases.MainWord(SharedBases())} ({bx},{by}){(host ? " 호스트가 정함" : " 코어")}{(outs.Count == 0 ? "" : $" · 전초기지 {outs.Count}곳 {string.Join(", ", outs.ConvertAll(o => o.Id))}")}, 범위 {AIShareRules.Scope}");
        sb.Append($" · 내 몫 [{ClaimsText(a.Name)}] · 맡길 몫 [{OwedText(a.Name)}] · 뒷받침 [{BackedText(a.Name)}]");
        var others = new List<string>();
        foreach (var e in Registry.Members) if (e.Member != a.Name) others.Add($"{e.Member}: [{ClaimsText(e.Member)}]{(e.Held ? " hold" : "")}{(e.Released ? " 풀림" : "")}");
        sb.Append($" · 다른 멤버 {(others.Count == 0 ? "없음" : string.Join(" / ", others))}");
        sb.Append($" · 게시판 시설 {Board.Stations.Count}·상자 {Board.Chests.Count}·멤버 {Board.Members.Count}");
        var gt = M.Gate; sb.Append($" · 게시 {gt.Published}번(계획 {gt.ByPlan}·칸 {gt.ByLook}·주기 {gt.ByPeriod}, 칸 바뀜 미룬 틱 {gt.LookHeld})");
        if (parts.Length > 2)
        {
            string item = parts[2]; var c = Usable(item); var stc = StockOf(item);
            sb.Append($" · {AIShareBoard.SharedText(item, c, stc.Detail, "", 0)} (남의 몫 {c.OthersClaim}, 남의 뒷받침 {c.OthersBacked}, 보내는 중 {c.InFlightOthers})");
        }
        string text = sb.ToString();
        AIPlayerSpikeMod.Log("SHARE TEST-ONLY " + text);
        AIPlayerSpikeMod.Reply(text);
    }
    // TEST ONLY (2026-11-13): /ai <member> share owe <item> <n> <owner> — n of item in this member's bag become owner's share in the
    // owed ledger (a test-marked entry, ShareRegistry.AddOwed test) so a live scene has a member carrying another's share (deposit
    // before craft); /ai <member> share owe clear — this member's test-marked entries go (the real ones stay). The parse and the
    // checks are AIShareRules.ParseTestOwe.
    private static void OweCommand(World server, Entity player, string[] parts)
    {
        string me = AIAgent.Cur.Name;
        var args = new List<string>(); for (int i = 3; i < parts.Length; i++) args.Add(parts[i]);
        string err = AIShareRules.ParseTestOwe(args, me, w => AIAgent.Find(w)?.Name,
            w => !string.IsNullOrEmpty(w) && !char.IsDigit(w[0]) && w[0] != '-' && Enum.TryParse(w, true, out ObjectID id) && id != ObjectID.None && Enum.IsDefined(typeof(ObjectID), id) ? id.ToString() : null,
            it => Enum.TryParse(it, out ObjectID id) ? AIInventory.Available(server, player, id) : 0,
            it => Registry.OwedCount(me, it), out var r);
        if (err != null)
        {
            AIPlayerSpikeMod.Log($"SHARE {me}: test owe refused — {err}");
            AIPlayerSpikeMod.Reply($"[시험용] {me} share owe: {err}");
            return;
        }
        if (r.Clear)
        {
            int n = Registry.ClearTestOwed(me); M.Gate.Force();
            AIPlayerSpikeMod.Log($"SHARE {me}: test owe clear — {n} dropped; owed left [{OwedText(me)}]");
            AIPlayerSpikeMod.Reply($"[시험용] {me}: 시험용으로 표시한 맡길 몫 {n}개 지움(실제 맡길 몫은 그대로) · 맡길 몫 [{OwedText(me)}]");
            return;
        }
        Registry.AddOwed(me, r.Item, r.N, r.Owner, "", "시험용 표시(/ai share owe)", NowMs, test: true); M.Gate.Force();
        AIPlayerSpikeMod.Log($"SHARE {me}: test owe {r.Item} {r.N} for {r.Owner}");
        AIPlayerSpikeMod.Reply($"[시험용] {me}: 가방의 {r.Item} {r.N}개를 {r.Owner} 몫(맡길 몫)으로 표시함 — 가방 {r.Item} {r.Bag}개 · 맡길 몫 [{OwedText(me)}] · 지우기: /ai {me} share owe clear");
    }
}
