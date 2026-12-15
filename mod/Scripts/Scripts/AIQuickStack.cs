// AIQuickStack — the main base's quick stack while waiting (rules and states: Core/AIQuickStackRules.cs; the facts read:
// AIShare.QuickStack.cs; the receivers: AIQuickStack.Physics.cs). One state per member, kept apart from the goal and the idle work.
//   Ready / Begin   the idle work's and ⑥'s look asks Ready in its turn; its apply starts the round Ready found — after reading
//                   again, in that very call, that no other member started meanwhile and no slot got locked
//   Tick            every body tick, whatever else runs: posts the one request the state asks for (a slot's lock toggle, the press),
//                   reads the landing and takes every lock off again — also after the round gave the wait back at its upper limit
// A lock toggle flips the slot's lock, so one request is in flight at a time and nothing is posted or judged before the server has
// applied it (the applied tick is past the posted one and the request is gone from the server's change buffer).
using System;
using System.Collections.Generic;
using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

public static partial class AIQuickStack
{
    private const string NoRolesWhy = "기지 상자 용도 사본 없음(용도를 아직 읽지 않았거나 바뀜)";

    private sealed class Found
    {
        public QsPlan Plan; public List<QsChest> Chests; public List<(string item, int count)> Tidy; public bool Wait;
    }
    // a member's run: its character and state (Holder, AIQuickStack.Locks.cs) and what the round keeps beside them
    private sealed class Run : Holder
    {
        public Found Pending;                                   // what the last Ready found, for the Begin of the same look
        public NetworkTick PostedTick; public InventoryChangeData Change;   // the request in flight
        public bool Wait;                                       // started by ⑥ (else by the idle work)
        public List<(string item, int count)> Tidy = new List<(string, int)>();
        public List<QsChest> Chests = new List<QsChest>();     // the receivers as found at the start, then as pressed
        public readonly Dictionary<string, Entity> Ents = new Dictionary<string, Entity>(StringComparer.Ordinal);
        public readonly Dictionary<string, Dictionary<(string, int), int>> Before = new Dictionary<string, Dictionary<(string, int), int>>(StringComparer.Ordinal);
        public readonly List<QsSnapKey> Sent = new List<QsSnapKey>();
        public readonly HashSet<string> Overlap = new HashSet<string>(StringComparer.Ordinal);
        public bool JoinLooked;
        public float SaidAt = -100f;
        public string NotStartedWhy = ""; public float NotStartedAt = -100f;   // the last 'not started' reason said, and when
        public int Enemies; public float EnemiesAt = -100f;                     // the enemies in view as last looked while locking
    }
    private static Run Mine
    {
        get
        {
            string n = AIAgent.Cur?.Name ?? "";
            if (_runs.TryGetValue(n, out var h) && h is Run have) return have;
            var made = new Run(); _runs[n] = made;
            return made;
        }
    }

    // a round of this member holds the wait (QsState.Busy: the one definition)
    internal static bool BusyNow => _runs.TryGetValue(AIAgent.Cur?.Name ?? "", out var r) && r.St.Busy;
    internal static bool HoldsReflex => _runs.TryGetValue(AIAgent.Cur?.Name ?? "", out var r) && r.St.HoldsReflex;
    // a new wait (the idle work started, ⑥ opened): it may run its one round
    internal static void NewRound() { if (_runs.TryGetValue(AIAgent.Cur?.Name ?? "", out var r)) r.St.NewRound(); }
    // the world was left: the rounds are memory only
    internal static void Clear() => _runs.Clear();

    // ---------------------------------------------------------------- the reads (a round's locks: AIQuickStack.Locks.cs)
    private static int LockLength(World server, Entity player)
    {
        var em = server.EntityManager;
        return em.Exists(player) && em.HasBuffer<LockedObjectsBuffer>(player) ? em.GetBuffer<LockedObjectsBuffer>(player, true).Length : 0;
    }
    // The server applied the request posted at postedTick: its applied tick is not before it, the server's tick is past it, and the
    // same request is no longer in the change buffer.
    internal static bool Consumed(World server, Entity player, NetworkTick postedTick, InventoryChangeData change, out NetworkTick curTick, out NetworkTick appliedTick, out bool pending)
    {
        curTick = NetworkTick.Invalid; appliedTick = NetworkTick.Invalid; pending = true;
        var em = server.EntityManager;
        em.CompleteDependencyBeforeRO<UIActionsCD>();
        if (!em.Exists(player) || !em.HasComponent<UIActionsCD>(player)) return false;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>()))
        {
            if (q.CalculateEntityCount() != 1) return false;
            curTick = q.GetSingleton<NetworkTime>().ServerTick;
        }
        appliedTick = em.GetComponentData<UIActionsCD>(player).lastActionTick;
        pending = false;
        bool read = false;
        em.CompleteDependencyBeforeRO<InventoryChangeBuffer>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<InventoryChangeBuffer>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                read = true;
                foreach (var entry in em.GetBuffer<InventoryChangeBuffer>(e, true))
                {
                    var a = entry.inventoryChangeData;
                    if (entry.playerEntity == player && a.inventoryAction == change.inventoryAction && a.inventory1 == change.inventory1 && a.index1 == change.index1)
                        pending = true;
                }
            }
        return read && curTick.IsValid && curTick.IsNewerThan(postedTick) && appliedTick.IsValid && !postedTick.IsNewerThan(appliedTick) && !pending;
    }
    // A request of this player the server has not applied yet — an entry of its UI action buffer past the last applied tick, or an
    // inventory change of its still in the server's change buffer: the bag may change before a request posted now is applied.
    private static bool BagRequestPending(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.Exists(player)) return false;
        if (em.HasBuffer<UIActionBuffer>(player) && em.HasComponent<UIActionsCD>(player))
        {
            em.CompleteDependencyBeforeRO<UIActionsCD>(); em.CompleteDependencyBeforeRO<UIActionBuffer>();
            var last = em.GetComponentData<UIActionsCD>(player).lastActionTick;
            var actions = em.GetBuffer<UIActionBuffer>(player, true);
            for (int i = 0; i < actions.Length; i++)
            {
                var t = actions[i].tick;
                if (t.IsValid && (!last.IsValid || t.IsNewerThan(last))) return true;
            }
        }
        em.CompleteDependencyBeforeRO<InventoryChangeBuffer>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<InventoryChangeBuffer>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
                foreach (var entry in em.GetBuffer<InventoryChangeBuffer>(e, true))
                    if (entry.playerEntity == player) return true;
        return false;
    }
    private static bool PosOf(World server, Entity e, out float3 pos)
    {
        pos = default; var em = server.EntityManager;
        if (e == Entity.Null || !em.Exists(e) || !em.HasComponent<LocalTransform>(e)) return false;
        pos = em.GetComponentData<LocalTransform>(e).Position; return true;
    }
    // this member's body runs a skill that works at a chest now (read inside that member's scope): a store, a take, or an
    // inventory skill of a chest — one that stays in the bag (use, sort the bag, equip, hold) is not one
    private static bool ChestSkillRunning()
    {
        var s = AIBody.Current;
        if (s == null || s.Status != SkillStatus.Running) return false;
        return s is StoreSkill || s is TakeSkill || s is InventorySkill inv && inv.WorksAtChest;
    }
    // the other joined members as the start reads them: a round of theirs, a chest skill of theirs in the main base or near me
    private static bool OthersBlock(World server, float3 pos)
    {
        var others = new List<QsOther>(); var me = AIAgent.Cur;
        foreach (var a in AIAgent.All)
        {
            if (ReferenceEquals(a, me) || !AIPlayerSpikeMod.IsJoined(a)) continue;
            var o = new QsOther { QuickStackBusy = _runs.TryGetValue(a.Name, out var r) && r.St.Busy };
            using (AIAgent.Enter(a)) o.ChestSkillRunning = ChestSkillRunning();
            if (PosOf(server, AIPlayerSpikeMod.ServerPlayerOf(a), out var p)) { o.X = p.x; o.Y = p.z; o.InMainBase = AIShare.InMainBase(p.x, p.z); }
            others.Add(o);
        }
        return AIQuickStackRules.OthersBlock(others, pos.x, pos.z);
    }
    private static Dictionary<(string, int), int> CountsOf(World server, Entity e)
    {
        var d = new Dictionary<(string, int), int>(); var em = server.EntityManager;
        if (!em.Exists(e) || !em.HasBuffer<ContainedObjectsBuffer>(e) || !em.HasBuffer<InventoryBuffer>(e)) return d;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(e, true); var invs = em.GetBuffer<InventoryBuffer>(e, true);
        for (int j = 0; j < invs.Length; j++)
        {
            int end = math.min(buf.Length, invs[j].startIndex + invs[j].size);
            for (int i = math.max(0, invs[j].startIndex); i < end; i++)
            {
                if (buf[i].objectID == ObjectID.None) continue;
                var k = (buf[i].objectID.ToString(), buf[i].variation);
                d[k] = (d.TryGetValue(k, out int n) ? n : 0) + AIInventory.Quantity(buf[i]);
            }
        }
        return d;
    }
    private static Dictionary<(string, int), int> BagCounts(World server, Entity player)
    {
        var d = new Dictionary<(string, int), int>();
        foreach (int i in AIInventory.CarriedSlots(server, player))
        {
            if (!AIInventory.Read(server, player, i, out var x) || x.objectID == ObjectID.None) continue;
            var k = (x.objectID.ToString(), x.variation);
            d[k] = (d.TryGetValue(k, out int n) ? n : 0) + AIInventory.Quantity(x);
        }
        return d;
    }
    // the enemies in view now (a look that failed counts as one: no press without a look)
    private static int EnemiesNow(World server, Entity player)
    {
        try { return AIObservation.Take(server, player, false).enemies.Count; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("quickstack: enemy look failed", e); return 1; }
    }
    private static void Say(Run run, float now, string line) { if (now - run.SaidAt < 10f) return; run.SaidAt = now; AIPlayerSpikeMod.Log(line); }
    // a round that did not start is said with its reason — the same reason not again within 10 seconds
    private static void NotStarted(Run run, float now, string why)
    {
        if (why == run.NotStartedWhy && now - run.NotStartedAt < 10f) return;
        run.NotStartedWhy = why; run.NotStartedAt = now;
        AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: not started — {why}");
    }

    // ---------------------------------------------------------------- the look
    // whether a round may start now and empties two or more of the tidy's rows; what it found is kept for Begin
    internal static bool Ready(World server, Entity player, AIObservation o, IList<(string item, int count, string where)> tidy, bool wait, float now)
    {
        var run = Mine; var st = run.St; run.Pending = null;
        try
        {
            if (o == null || tidy == null || !PosOf(server, player, out var pos)) return false;
            var locked = LockedCarried(server, player);
            var f = new QsStartFacts
            {
                SkillRunning = BodyActs(),
                SortActive = AITestSwitches.ChestSortActive, InMainBase = AIShare.InMainBase(pos.x, pos.z), InCharge = AIBrain.IdleInCharge || AIBrain.TidyWaitInCharge,
                Combat = AIBrain.InCombatNow, Enemies = o.enemies.Count, LockedSlots = locked.Count, ReportBusy = AIPlanner.ReportBusy, TidyBusy = AIShare.TidyIdleRunning,
                DepositRunning = AIPlanner.Idle.DepositRunning, TidyWaitRunning = AIPlanner.Cur.TidyWait.Running, TidyRows = tidy.Count, RoundDone = st.RoundDone, Busy = st.Busy, Owns = st.Owns,
                OwedRows = AIShare.QuickStackOwedRows(server, player), OthersBusy = OthersBlock(server, pos),
            };
            string why = AIQuickStackRules.StartWhy(f);
            if (why != null)
            {
                if (why != AIQuickStackRules.LockedWhy) NotStarted(run, now, why);
                else if (!st.LockedSaid) { st.LockedSaid = true; AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: not started — slots already locked [{string.Join(",", locked)}] (left as they are)"); }
                return false;
            }
            var ents = new List<Entity>();
            if (!Receivers(server, player, pos, ents, out string unread)) { NotStarted(run, now, unread + " — no round this look"); return false; }
            if (ents.Count == 0) { NotStarted(run, now, "닿는 수신 상자 없음"); return false; }
            var rows = new List<(string item, int count)>(); foreach (var t in tidy) rows.Add((t.item, t.count));
            var chests = AIShare.QuickStackChests(server, ents, out bool roled);
            if (!roled) { NotStarted(run, now, NoRolesWhy); return false; }
            var slots = AIShare.QuickStackSlots(server, player, locked);
            var plan = AIQuickStackRules.Plan(slots, AIShare.QuickStackPut(server, player, wait), chests, rows);
            if (plan.Gain < AIQuickStackRules.MinGain) { NotStarted(run, now, $"없어질 정리 줄 {plan.Gain}줄(2줄 미만)"); return false; }
            int len = LockLength(server, player);
            foreach (int s in plan.LockSlots) if (s >= len) { NotStarted(run, now, $"잠금 버퍼가 닿지 않는 칸 {s}"); return false; }   // such a slot cannot be kept
            run.Pending = new Found { Plan = plan, Chests = chests, Tidy = rows, Wait = wait };
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("quickstack: the start check failed (no round this look)", e); return false; }
    }
    // The look that asked Ready is applied: the round starts with what it found. That look was a frame ago, so what another
    // member's start or a lock may have changed since is read again here — the round that starts is Busy before the next member's
    // Begin reads it.
    internal static bool Begin(World server, Entity player, float now)
    {
        var run = Mine; var p = run.Pending; run.Pending = null;
        if (!PosOf(server, player, out var pos)) return false;
        string why = AIQuickStackRules.BeginWhy(p != null, run.St.Busy, run.St.Owns, OthersBlock(server, pos), LockedCarried(server, player).Count);
        if (why != null)
        {
            if (p != null) AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: not started — {why} (read again right before the start)");
            return false;
        }
        run.Player = player; run.Wait = p.Wait; run.Tidy = p.Tidy; run.Chests = p.Chests; run.EnemiesAt = -100f;
        run.Overlap.Clear(); run.Sent.Clear(); run.Before.Clear(); run.Ents.Clear();
        run.St.Begin(p.Plan.LockSlots, pos.x, pos.z, now);
        var kept = new List<string>();
        foreach (int s in p.Plan.LockSlots) kept.Add($"{s}({(p.Plan.Why.TryGetValue(s, out string w) ? w : "")})");
        AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: start{(p.Wait ? " (정리 전용 대기)" : "")} — lock {p.Plan.LockSlots.Count} slots [{string.Join(", ", kept)}], {p.Plan.Sends.Count} sends to {p.Chests.Count} entities in reach, {p.Plan.Gain} tidy rows emptied");
        return true;
    }

    // ---------------------------------------------------------------- every tick
    internal static void Tick(World server, Entity player, float now)
    {
        var run = Mine; var st = run.St;
        if (run.Player != player)
        {
            if (st.Busy || st.Owns) AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: the character changed in the middle of a round — the round is forgotten");
            st.Reset(); run.Pending = null; run.Player = player; run.JoinLooked = false;
        }
        if (!run.JoinLooked)
        {
            run.JoinLooked = true;
            var joined = LockedCarried(server, player);
            if (joined.Count > 0) AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: joined with locked slots [{string.Join(",", joined)}] — left as they are (no round starts while a slot is locked)");
        }
        if (!st.Busy && !st.Owns) return;
        var f = new QsTickFacts { Now = now, LockedNow = LockedIn(server, player, st.PostedSlots) };
        if (st.InFlight != QsRequest.None) f.InFlightConsumed = Consumed(server, player, run.PostedTick, run.Change, out _, out _, out _);
        if (st.Phase == QsPhase.Locking) f.Abort = AbortWhy(server, player, run, now);
        // before the step: the tick that reads the press applied reads the landing at once, and must know this tick's overlaps by then
        if (AIQuickStackRules.WatchOverlap(st.Phase, st.InFlight, st.Pressed, st.Landed)) NoteOverlap(server, run);
        var before = st.Phase;
        var o = st.Step(f);
        if (o.Press)
        {
            Press(server, player, now, run);
            if (AIQuickStackRules.WatchOverlap(st.Phase, st.InFlight, st.Pressed, st.Landed)) NoteOverlap(server, run);   // from the very tick the press is posted
        }
        if (o.Settle) Settle(server, player, now, run);
        if (o.Post != QsRequest.None) Post(server, player, now, run, o.Post, o.Slot);
        if (st.Phase != before && !o.Ended) AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: {before} → {st.Phase}{(st.Phase == QsPhase.UnlockOnly ? $" ({st.EndWhy}) — nothing pressed" : "")}");
        if (o.Timeout) AIPlayerSpikeMod.Log($"QS-UNLOCK-TIMEOUT {AIAgent.Cur.Name}: the locks were not all taken off within {(int)AIQuickStackRules.UnlockMaxSeconds}s — the wait is given back; the locks are still taken off and a save still writes them unlocked (locked [{string.Join(",", f.LockedNow)}], in flight {st.InFlight})");
        if (o.Released) AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: the locks left after the upper limit are all off");
        if (o.Ended) Ended(server, player, run, o.Timeout);
    }
    // why a round may not press now (null: it may), with the enemies in view as given
    private static string AbortNow(QsState st, float3 pos, int enemies)
        => AIQuickStackRules.AbortWhy(AIBrain.InCombatNow, enemies, AIGoals.Goal.IsReal || AIPlanner.PlanActive, AIPlanner.HostHoldOpen, AIShare.InMainBase(pos.x, pos.z),
            AIPlanner.ReportBusy, BodyActs(), AIQuickStackRules.MovedAway(pos.x, pos.z, st.StartX, st.StartY));
    // while locking: the enemies in view are looked at every EnemyLookSeconds (the press looks again itself)
    private static string AbortWhy(World server, Entity player, Run run, float now)
    {
        if (!PosOf(server, player, out var pos)) return "위치를 읽지 못함";
        if (now - run.EnemiesAt >= AIQuickStackRules.EnemyLookSeconds) { run.EnemiesAt = now; run.Enemies = EnemiesNow(server, player); }
        return AbortNow(run.St, pos, run.Enemies);
    }
    // the body runs a skill that does something (the idle work's standing wait is not one)
    private static bool BodyActs()
    {
        var s = AIBody.Current;
        return s != null && s.Status == SkillStatus.Running && !(s is WaitSkill);
    }
    private static void Post(World server, Entity player, float now, Run run, QsRequest kind, int slot)
    {
        var change = Create.ToggleLock(player, slot);
        if (!AICraft.QueueInventoryChange(server, player, change, out var tick, out string why)) { Say(run, now, $"QUICKSTACK {AIAgent.Cur.Name}: {kind} of slot {slot} not posted ({why}) — tried again"); return; }
        run.PostedTick = tick; run.Change = change;
        run.St.Posted(kind, slot, now);
    }
    // Right before the press. A request that changes the bag and is not applied yet (the cursor's item put away, …) holds it: the
    // press comes the tick after that request is applied, with everything read again. Then where it stands, whether it may still
    // press, the receivers, the classes and the gain are read again; a slot that should be locked and is not, or a gain under two
    // rows, ends the round with the locks taken off. The landing's snapshots are made before the press is posted, and a posted
    // press is noted in the state at once.
    private static void Press(World server, Entity player, float now, Run run)
    {
        var st = run.St; string why = null;
        try
        {
            var gate = AIQuickStackRules.PressGate(BagRequestPending(server, player), now, st.PhaseDeadline);
            if (gate == QsPressGate.Hold) { Say(run, now, $"QUICKSTACK {AIAgent.Cur.Name}: the press waits — another request that changes the bag is not applied yet"); return; }
            var ents = new List<Entity>(); float3 pos = default; string unread = null;
            if (gate == QsPressGate.GiveUp) why = "앞선 가방 요청이 처리되지 않음";
            else if (!PosOf(server, player, out pos)) why = "위치를 읽지 못함";
            else if ((why = AbortNow(st, pos, EnemiesNow(server, player))) != null) { }
            else if (!Receivers(server, player, pos, ents, out unread)) why = unread;
            else
            {
                var locked = LockedCarried(server, player);
                var chests = AIShare.QuickStackChests(server, ents, out bool roled);
                var slots = AIShare.QuickStackSlots(server, player, locked);
                var plan = AIQuickStackRules.Plan(slots, AIShare.QuickStackPut(server, player, run.Wait), chests, run.Tidy);
                if (!roled) why = NoRolesWhy;
                else if (AIQuickStackRules.LockMissing(plan, slots)) why = "잠가야 할 칸이 풀려 있음";
                else if (plan.Gain < AIQuickStackRules.MinGain) why = "없어질 정리 줄이 2줄 미만";
                else
                {
                    run.Chests = chests; run.Ents.Clear(); run.Before.Clear(); run.Sent.Clear(); run.Overlap.Clear();
                    for (int i = 0; i < chests.Count; i++) { run.Ents[chests[i].Id] = ents[i]; run.Before[chests[i].Id] = AIQuickStackRules.Counts(chests[i]); }
                    var bag = BagCounts(server, player); var seen = new HashSet<(string, int)>();
                    foreach (var s in plan.Sends) if (seen.Add((s.Item, s.Variation))) run.Sent.Add(new QsSnapKey { Item = s.Item, Variation = s.Variation, Before = bag.TryGetValue((s.Item, s.Variation), out int n) ? n : 0 });
                    var change = Create.QuickStackToNearbyChests(player);
                    if (!AICraft.QueueInventoryChange(server, player, change, out var tick, out string refused)) why = "누름 요청을 보내지 못함: " + refused;
                    else
                    {
                        st.Posted(QsRequest.QuickStack, -1, now); run.PostedTick = tick; run.Change = change;
                        AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: pressed — {plan.Sends.Count} sends of {run.Sent.Count} kinds, locked [{string.Join(",", locked)}], {plan.Gain} tidy rows");
                    }
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("quickstack: the check before the press failed", e); why = "누름 직전 확인 실패"; }
        if (why != null) st.ToUnlockOnly(why, now);
    }
    // From the press's posting until the landing is read: a chest skill of any member (mine too) near a receiver makes that
    // chest's increase unclear.
    private static void NoteOverlap(World server, Run run)
    {
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            bool running; using (AIAgent.Enter(a)) running = ChestSkillRunning();
            if (running && PosOf(server, AIPlayerSpikeMod.ServerPlayerOf(a), out var p)) AIQuickStackRules.NoteOverlap(run.Overlap, run.Chests, p.x, p.z);
        }
    }
    // the landing: the ledger for what was seen to land in a chest nobody else touched, the tidy's put note, one event
    private static void Settle(World server, Entity player, float now, Run run)
    {
        var st = run.St;
        try
        {
            var bag = BagCounts(server, player);
            var chestNow = new Dictionary<string, Dictionary<(string, int), int>>(StringComparer.Ordinal);
            foreach (var c in run.Chests) if (run.Ents.TryGetValue(c.Id, out var ent)) chestNow[c.Id] = CountsOf(server, ent);
            var res = AIQuickStackRules.Land(new QsLandFacts
            {
                Sent = run.Sent, BagNow = (i, v) => bag.TryGetValue((i, v), out int n) ? n : 0, Chests = run.Chests,
                ChestBefore = id => run.Before.TryGetValue(id, out var d) ? d : null, ChestNow = id => chestNow.TryGetValue(id, out var d) ? d : null,
                Overlap = run.Overlap, TimedOut = now > st.LandDeadline,
            });
            if (!res.Done) return;
            st.LandedNow();
            if (!res.Any) { AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: pressed, nothing left the bag"); return; }
            foreach (var s in res.Stored) if (run.Ents.TryGetValue(s.chest, out var ent) && Enum.TryParse(s.item, out ObjectID id)) AIShare.NoteStored(server, ent, id, s.n);
            foreach (var t in res.TidyPuts) AIShare.TidyPut(t.item, t.where);
            AIPlanner.AddEventRecord(EventRecord.StorageTidyQuickStack(res.Kinds, res.Count, res.Chests, res.UnknownKinds, res.UnknownCount), force: true);
            AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: landed — {AIQuickStackRules.EventText(res.Kinds, res.Count, res.Chests, res.UnknownKinds, res.UnknownCount)}; ledger [{string.Join(", ", res.Stored.ConvertAll(s => $"{s.item} {s.n}→{s.where}"))}]{(run.Overlap.Count > 0 ? $"; chests another chest skill worked at: {run.Overlap.Count}" : "")}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("quickstack: the landing read failed (nothing noted)", e); st.LandedNow(); }
    }
    private static void Ended(World server, Entity player, Run run, bool timeout)
    {
        AIPlayerSpikeMod.Log($"QUICKSTACK {AIAgent.Cur.Name}: ended{(timeout ? " (unlock upper limit)" : run.St.EndWhy != "" ? $" ({run.St.EndWhy})" : "")}");
        run.Chests = new List<QsChest>(); run.Ents.Clear(); run.Before.Clear(); run.Sent.Clear(); run.Overlap.Clear();
        try
        {
            // the look the round held back: ⑥ once when it still has something to put, the idle work's next look
            if (AIBrain.TidyWaitInCharge)
            {
                bool hasPut = AIShare.TidyIdleRows(server, player, true).Count > 0;
                if (AIQuickStackRules.WakeWait(hasPut, false, AIPlanner.Cur.TidyWait.Running, AIPlanner.ReportBusy, true)) AIBrain.TidyWaitWake();
            }
            else if (AIBrain.IdleInCharge) AIBrain.IdleWake();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("quickstack: the wake after the round failed", e); }
    }
}

public sealed partial class InventorySkill
{
    // the skill works at a chest: an errand to a remembered chest, a move into or out of one, an act on an opened one, the quick
    // stack to the chests nearby. One that stays in the bag (use, sort the bag, equip, hold, drop, give) does not.
    internal bool WorksAtChest => _move != null && (AIInventory.Errand(_move.mode) || _move.IsChestTransfer || _move.chest != Entity.Null || _move.mode == "quickstack_nearby");
}
