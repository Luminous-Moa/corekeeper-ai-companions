// 상자분류정리 K7 (2026-11-16, work/2026-11/2026-11-15-상자분류정리/design.md 5-1 ~ 5-7 · 6장 · 7-2 K7): the game side of the sort (다시 정리) —
// misplaced items of the sorted main base's chests carried into their role chests while the idle work runs (사용자 결정 U3) and by the
// host's /ai <member> sort now|plan|off. No new walk or transfer: a take is the chest's take errand with no goal (AIInventoryMenu.IdleTakeRow,
// InventorySkill), the carry is a Sort row of the 공용 ledger (ForMember "": the others see it coming) and the idle work's deposit (its
// DepositSteps → DepositChestIn, by the roles) puts it. The rules are Core (AIChestSort.Plan, Core/AIChestSortIdle.cs).
// Everything returns 'as before' (nothing, null, false) unless AITestSwitches.ChestSortActive: off, no fact is read and nothing is logged.
//   SortIdleFacts      IdlePick's line: the sort's lazy pick (asked only in its turn: deposit → give → sort → wait) and the trip that goes on
//   SortRow            the take's errand row (IdleTakeRow), SortApplied / SortEnded: the errand started / ended (CraftScriptEnded)
//   SortTakenNote      NoteTaken's line: a confirmed take of the sort's → the Sort row (with its role chest); every put / take notes the chest
//   SortDepositWheres  a sort carry goes into the chest its trip planned (still with room, not left alone now), else the deposit's chest
//   SortCarried        a carried item is no weapon of mine (AIBody's weapon picks; 검수 B10)
//   SortCarryJson      the report's me.bag_sort words ('정리 운반 중')
//   SortTick           AIShare.Tick's line: chestsort turned off → the Sort marks go (재검수 B'12); SORT-AUDIT every 5 min
//   SortHostWord / SortCommand  /ai <member> sort now|plan|off (a host command, review-k12 B6)
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIShare
{
    private static readonly Dictionary<string, SortIdleRun> _sortRuns = new Dictionary<string, SortIdleRun>(StringComparer.Ordinal);
    private static readonly SortLease _sortLease = new SortLease();
    private static readonly Dictionary<string, SortMemo> _sortMemo = new Dictionary<string, SortMemo>(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> _sortTouch = new Dictionary<string, long>(StringComparer.Ordinal);   // "x,y" → a member's last confirmed put / take
    // base → when a plan there found nothing to move: not planned again within SortNoneMs (5-6; the table's version moves at every 2 s read,
    // so the time is the gate — /ai sort now clears it)
    private static readonly Dictionary<string, long> _sortNone = new Dictionary<string, long>(StringComparer.Ordinal);
    private static long _sortAuditMs; private static bool _sortEver;
    public const long SortNoneMs = 10_000, SortAuditMs = 300_000;
    private static SortIdleRun SortRunOf(string me) { if (!_sortRuns.TryGetValue(me ?? "", out var r)) _sortRuns[me ?? ""] = r = new SortIdleRun(); return r; }
    private static SortMemo SortMemoOf(string baseId) { if (!_sortMemo.TryGetValue(baseId ?? "", out var m)) _sortMemo[baseId ?? ""] = m = new SortMemo(); return m; }

    // the base the member stands in, when it is the sorted main base (active, Full, table Live, roles made)
    private static bool SortBaseAt(World server, float x, float y, out ShareBase b, out List<SortChest> rows, out ChestRoleTable roles)
    {
        rows = null; roles = null; b = default;
        return AIChestSortBase.BaseAt(x, y, out b) && RoledOn(server, b, out rows, out roles, fresh: true);
    }

    // ---------------------------------------------------------------- IdlePick
    // f.Deposits filled already: a sort carry's deposit goes to its planned chest; f.SortTake asks the sort once at most in this look
    internal static void SortIdleFacts(World server, Entity player, AIObservation o, IdleWorkState st, float now, IdleFacts f)
    {
        if (!AITestSwitches.ChestSortActive || st == null || f == null || server == null) return;
        try
        {
            string me = AIAgent.Cur.Name; var run = SortRunOf(me);
            run.IdleSeen(st.StartedAt);
            SortDepositWheres(server, player, f.Deposits);
            bool gear = SortCarryGear(server, me);
            f.SortTripOn = run.TripOn && !gear;
            bool asked = false; IdleSortPick res = null;
            f.SortTake = () => { if (!asked) { asked = true; res = SortNext(server, player, o, run, now, gear); } return res; };
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: sort facts failed (no sort)", e); }
    }
    private static bool SortCarryGear(World server, string me)
    {
        foreach (var r in Registry.SortRows(me)) if (r.Count > 0 && GroupOfName(server, r.Item) == ChestGroup.Gear) return true;
        return false;
    }
    private static void SortSay(SortIdleRun run, string why)
    {
        if (why == run.LastWhy) return;
        run.LastWhy = why ?? "";
        if (!string.IsNullOrEmpty(why)) AIPlayerSpikeMod.Log($"SORT {AIAgent.Cur.Name}: not now — {why}");
    }
    private static IdleSortPick SortNext(World server, Entity player, AIObservation o, SortIdleRun run, float now, bool gear)
    {
        try
        {
            string me = AIAgent.Cur.Name; long ms = NowMs;
            if (gear) { SortSay(run, "운반 중인 장비 — 먼저 용도 상자에 넣음"); return null; }
            float3 p = AIBody.Pos(server, player);
            if (!SortBaseAt(server, p.x, p.z, out var b, out var rows, out var roles)) { SortSay(run, "정리하는 기지가 아님(본 기지 표 Live·용도 있음일 때만)"); return null; }
            var gf = new SortGateFacts { On = true, InBase = true, Me = me, Carrying = Registry.SortOwed(me) > 0, BagFree = AIBody.BagEmptySlots(server, player), TableLive = true, TableAgeMs = AIChestSortBase.TableAgeMs(b.Id, ms), LeaseHolder = _sortLease.Holder(b.Id, ms) };
            string why = run.Gate(gf, now);
            if (why != null) { SortSay(run, why); return null; }
            // review-k7 L3: planned within 10 s with nothing then — back before any fact is gathered (said once)
            if (!run.TripOn && _sortNone.TryGetValue(b.Id ?? "", out long none) && ms - none >= 0 && ms - none < SortNoneMs) return null;
            var pf = SortPlanFactsOf(server, player, o, b, rows, roles, gf.BagFree, ms, out var skipWhy);
            UnusedSortRoom(b.Id, rows, roles, pf.UnusedMarks.Count);   // 안 쓰는 물건 정리 X7b (3-3 · Q5 (a)): no [안 씀] room → a spare, else waiting
            if (!run.TripOn)
            {
                SortMove m;
                using (AIFrameProf.S("chestsort.plan")) m = AIChestSort.Plan(pf);
                if (m.Takes.Count == 0) { _sortNone[b.Id ?? ""] = ms; SortSay(run, m.Why + (skipWhy.Count > 0 ? $"; 손대지 않음 {string.Join(", ", skipWhy)}" : "")); return null; }
                if (!_sortLease.Try(b.Id, me, ms)) { SortSay(run, $"다른 멤버가 정리 중({_sortLease.Holder(b.Id, ms)})"); return null; }
                run.TripBegin(m, b.Id, now);
                AIPlayerSpikeMod.Log($"SORT {me} {b.Id}: trip {run.Trips} {AIChestSortIdle.TripText(m)}{(skipWhy.Count > 0 ? $"; left alone {string.Join(", ", skipWhy)}" : "")}");
            }
            // the trip's next take still there (another may have taken it; the chest may be left alone now)
            while (run.TripOn)
            {
                var t = run.NextTake();
                var from = rows.Find(c => c.Key == run.Trip.From);
                if (from == null || pf.SkipChests.Contains(run.Trip.From)) { AIPlayerSpikeMod.Log($"SORT {me}: trip from {run.Trip.From} ends — {(from == null ? "the chest is gone" : "the chest is left alone now")}"); run.Trip = null; break; }
                int has = from.Has(t.Item);
                if (has <= 0 || pf.SkipChests.Contains(t.To) || pf.SkipPairs.Contains(from.Key + "|" + t.Item)) { run.Next++; continue; }
                if (!_sortLease.Try(b.Id, me, ms)) { SortSay(run, $"다른 멤버가 정리 중({_sortLease.Holder(b.Id, ms)})"); return null; }
                var pick = AIChestSortIdle.PickOf(t, rows, run.Trip.From);
                if (pick == null) { run.Next++; continue; }
                pick.Count = Math.Min(pick.Count, has);
                run.LastWhy = "";
                return pick;
            }
            if (!run.TripOn) run.Trip = null;
            return null;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: sort pick failed (no sort)", e); return null; }
    }
    // the facts Plan reads: the base's rows and roles, the bag, where I stand, what is left alone (5-4), no gear while an enemy is near
    private static SortPlanFacts SortPlanFactsOf(World server, Entity player, AIObservation o, ShareBase b, List<SortChest> rows, ChestRoleTable roles, int bagFree, long ms, out List<string> why)
    {
        float3 p = AIBody.Pos(server, player);
        var groups = new Dictionary<string, int>(StringComparer.Ordinal); var stacks = new Dictionary<string, int>(StringComparer.Ordinal);
        var pf = new SortPlanFacts
        {
            Chests = rows, Roles = roles, BagFree = bagFree, FromX = p.x, FromY = p.z, NowMs = ms, Memo = SortMemoOf(b.Id),
            GroupOf = it => groups.TryGetValue(it, out int g) ? g : groups[it] = GroupOfName(server, it),
            StackOf = it => stacks.TryGetValue(it, out int s) ? s : stacks[it] = StackOfName(server, it),
        };
        if (o != null) foreach (var e in o.enemies) if (e.dist <= AIChestSort.EnemyNearTiles) { pf.NoGear = true; break; }
        try { SortMineGear(server, player, AIAgent.Cur.Name, pf.GroupOf, pf.MineGear); } catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: my gear read failed (no gear taken)", e); pf.NoGear = true; }
        why = new List<string>();
        AIChestSortIdle.Skips(SortSkipFactsOf(server, rows, ms), pf.SkipChests, pf.SkipPairs, why);
        AIPlanner.UnusedChestMarks(rows, pf.UnusedMarks);   // 안 쓰는 물건 정리 X7b (5-2): the marked chest pieces go first (off: none)
        return pf;
    }
    private static SortSkipFacts SortSkipFactsOf(World server, List<SortChest> rows, long ms)
    {
        string me = AIAgent.Cur.Name;
        var sf = new SortSkipFacts { Rows = rows, NowMs = ms, MemberTouch = (x, y) => _sortTouch.TryGetValue(x + "," + y, out long t) ? t : 0 };
        var wheres = new List<string>();
        foreach (var m in Board.Members.Values) { if (m == null || m.Name == me) continue; wheres.AddRange(m.Wheres); if (!string.IsNullOrEmpty(m.GoalWhere)) wheres.Add(m.GoalWhere); }
        sf.OtherWheres = wheres;
        sf.Busy = Registry.BusyWheres(me, ms);
        sf.Shares = Registry.ChestShares();
        try { sf.OpenByOthers = AIInventory.OpenChestTilesOfOthers(server); } catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: open chests read failed", e); }
        return sf;
    }

    // the chest the take errand goes to (IdleTakeRow): one the executor knows — KnownChests, with basestock.on a base chest is the table's
    internal static AIBase.ChestMem SortChestAt(int x, int y) => AIBase.KnownChests().Find(m => m.tile.x == x && m.tile.y == y);
    // the take's row (null: none — the trip goes on with its next take, a failure counted)
    internal static AICandidate SortRow(World server, Entity player, AIObservation o, IdleDecision d, string currentKey, float now)
    {
        if (!AITestSwitches.ChestSortActive || d?.Sort == null) return null;
        var run = SortRunOf(AIAgent.Cur.Name);
        AICandidate row = null;
        ChestBlock block = null;
        try { if (Enum.TryParse(d.Sort.Item, out ObjectID id)) row = AIInventoryMenu.IdleTakeRow(server, player, o, id, d.Sort.Count, d.Sort.From, currentKey, out block, d.Sort.Slot, d.Sort.Variation, d.Sort.Dur); }   // X7b: a marked piece names its slot (-1 none)
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: sort take row failed", e); }
        if (row == null)
        {
            if (run.Trip != null) SortMemoOf(run.BaseId).Note(d.Sort.Item, run.Trip.From, NowMs);   // not picked again for a while (no way / none I may take)
            if (d.Sort.Slot >= 0) AIPlanner.UnusedTakeFailed(d.Sort.GearKey);   // 고침 2 (하-3): a marked take with no row rests too
            run.TakeSkipped(now);
            AIPlayerSpikeMod.Log($"SORT {AIAgent.Cur.Name}: take {d.Sort.Item} {d.Sort.Count} from {d.Sort.From} — no row ({block?.Words ?? "원인 미확인"}); next take{(run.FailRestUntil > now ? $"; 2 in a row: rests {AIChestSort.FailRestMs / 1000} s" : "")}");
        }
        return row;
    }
    // key: the take errand's row key (the skill's key — review-k7 L2: a confirmed take is the sort's only while that skill runs)
    internal static void SortApplied(IdleSortPick p, string key)
    {
        if (!AITestSwitches.ChestSortActive || p == null) return;
        var run = SortRunOf(AIAgent.Cur.Name);
        var t = run.NextTake();
        if (t != null && t.Item == p.Item) { run.TakeStarted(t, p.From, key); run.CarryTo[p.Item] = t.To; }
        AIPlayerSpikeMod.Log($"SORT {AIAgent.Cur.Name}: take {p.Item} {p.Count} from {p.From} for {p.To}");
    }
    internal static void SortEnded(bool ok, string reason, float now)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var run = SortRunOf(AIAgent.Cur.Name); var t = run.Taking; string from = run.TakingFrom;
        if (!ok && t != null && t.Slot >= 0) { if ((reason ?? "").Contains(AIUnusedMove.SlotGone)) AIPlanner.UnusedTakeGone(t.GearKey, t.Item, t.Slot); else AIPlanner.UnusedTakeFailed(t.GearKey); }   // X7b 5-3: the marked piece in no slot of the chest; 고침 2 (하-3): another failure rests the mark
        if (t != null && run.Trip != null)
        {
            var memo = SortMemoOf(run.BaseId); long ms = NowMs;
            memo.Note(t.Item, run.Trip.From, ms);   // 5-3: the same (item, chest) not moved again within 10 min — the source and
            memo.Note(t.Item, t.To, ms);            // the target (a role change since does not take it straight back out)
        }
        run.TakeEnded(ok, now);
        AIPlayerSpikeMod.Log($"SORT {AIAgent.Cur.Name}: take {(t == null ? "?" : $"{t.Item} from {from}")} {(ok ? "done" : "failed: " + (reason ?? ""))}; carry [{SortCarryText(AIAgent.Cur.Name)}]{(run.FailRestUntil > now ? $"; 2 failures in a row: rests {AIChestSort.FailRestMs / 1000} s" : "")}");
    }
    internal static void SortYield()
    {
        if (!AITestSwitches.ChestSortActive) return;
        var run = SortRunOf(AIAgent.Cur.Name);
        run.Taking = null;
        run.TakingFrom = "";
        run.TakingKey = "";
    }

    // ---------------------------------------------------------------- the ledger and the chests' touches
    // NoteTaken's line: every confirmed take notes the chest (a member's take explains its change, 5-4); the sort's own take becomes a Sort row
    private static void SortTakenNote(string chestKey, ObjectID item, int n)
    {
        if (!AITestSwitches.ChestSortActive || n <= 0 || !AIPlanCode.TileOf(chestKey, out int x, out int y)) return;
        try
        {
            SortTouch(x, y);
            string me = AIAgent.Cur.Name; var run = SortRunOf(me); var t = run.Taking;
            if (t == null || t.Item != item.ToString() || !AIPlanCode.TileOf(run.TakingFrom, out int fx, out int fy) || fx != x || fy != y) return;
            if (!SortTakeRunning(run)) return;   // review-k7 L2: only the sort's own take errand (an LLM plan's take of the same item is not a carry)
            string to = AIPlanCode.TileOf(t.To, out int tx, out int ty) ? $"chest:{tx},{ty}" : "";
            Registry.AddOwed(me, item.ToString(), n, "", to, "정리 운반(제자리 아닌 물건을 용도 상자로)", NowMs, sort: true);
            run.CarryTo[item.ToString()] = t.To;
            if (t.Slot >= 0) AIPlanner.UnusedCarryTaken(t.GearKey, t.Item, t.Variation, t.Dur, t.To);   // 안 쓰는 물건 정리 X7b: the marked piece left its chest
            _sortEver = true; M.Gate.Force();
            AIPlayerSpikeMod.Log($"SORT {me}: carry {item} {n} from ({x},{y}) for {to} (공용 장부: 정리 운반)");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: sort take note failed", e); }
    }
    internal static void SortTouch(int x, int y) { if (!AITestSwitches.ChestSortActive) return; if (_sortTouch.Count > 256) _sortTouch.Clear(); _sortTouch[x + "," + y] = NowMs; }

    // a sort carry's deposit goes into the chest its trip planned — when that chest is still a row with room for it and nobody's (5-4); the
    // count no more than that room. Else the deposit as DepositSteps chose it (its role chest now)
    private static void SortDepositWheres(World server, Entity player, IList<(string item, int count, string where)> deps)
    {
        if (deps == null || deps.Count == 0) return;
        string me = AIAgent.Cur.Name; var run = SortRunOf(me);
        if (run.CarryTo.Count == 0) return;
        foreach (var k in new List<string>(run.CarryTo.Keys)) if (Registry.SortOwed(me, k) <= 0 && run.Taking?.Item != k) run.CarryTo.Remove(k);
        if (run.CarryTo.Count == 0) return;
        float3 p = AIBody.Pos(server, player);
        if (!SortBaseAt(server, p.x, p.z, out _, out var rows, out _)) return;
        HashSet<string> skip = null;
        for (int i = 0; i < deps.Count; i++)
        {
            var (item, count, where) = deps[i];
            if (!run.CarryTo.TryGetValue(item ?? "", out var toKey)) continue;
            var to = rows.Find(c => c.Key == toKey); if (to == null) continue;
            if (skip == null) { skip = new HashSet<string>(StringComparer.Ordinal); AIChestSortIdle.Skips(SortSkipFactsOf(server, rows, NowMs), skip, new HashSet<string>(StringComparer.Ordinal), null); }
            if (skip.Contains(to.Key)) continue;
            int room = AIChestSort.Room(to, item, AIChestSort.StackOrOne(StackOfName(server, item)));
            if (room <= 0) continue;
            string at = $"chest:{to.X},{to.Y}";
            if (at == where && room >= count) continue;
            deps[i] = (item, Math.Min(count, room), at);
            AIPlayerSpikeMod.Log($"SORT {me}: deposit of the carry {item} → {at} (its trip's chest; the deposit had {where})");
        }
    }
    private static bool SortTakeRunning(SortIdleRun run) => !string.IsNullOrEmpty(run.TakingKey) && AIBody.Current != null && AIBody.Current.Key == run.TakingKey;
    // a carried item is not mine to use: the weapon / tool picks pass over it (검수 B10; off: false). review-k7 F1: only while the slots hold no
    // more of its kind than the carry — a kind I have too (in my hand, in my bag) is never passed over. buf: the player's ContainedObjectsBuffer;
    // end: count the slots below it (the main inventory: hotbar + bag); -1 all — the weapon / tool picks may count all (no worn slot holds a
    // weapon / tool), review-k7b N1: the gear checks (salvage) count the main inventory only, so a worn helmet of mine does not hide a carried one
    internal static bool SortCarried(DynamicBuffer<ContainedObjectsBuffer> buf, ObjectID id, int end = -1)
    {
        if (!AITestSwitches.ChestSortActive || !_sortEver || id == ObjectID.None) return false;
        try
        {
            int carry = Registry.SortOwed(AIAgent.Cur.Name, id.ToString()); if (carry <= 0) return false;
            int n = end < 0 ? buf.Length : Math.Min(end, buf.Length);
            long have = 0; for (int i = 0; i < n; i++) if (buf[i].objectID == id) have += AIInventory.Quantity(buf[i]);
            return AIChestSortIdle.OnlyCarry(have, carry);
        }
        catch { return false; }
    }
    internal static bool SortCarried(World server, Entity player, ObjectID id)
    {
        if (!AITestSwitches.ChestSortActive || !_sortEver || id == ObjectID.None || server == null) return false;
        try { var em = server.EntityManager; return em.HasBuffer<ContainedObjectsBuffer>(player) && SortCarried(em.GetBuffer<ContainedObjectsBuffer>(player, true), id, AIInventory.MainEnd(server, player)); }
        catch { return false; }
    }
    // review-k7 F1 · review-k7b N1: the gear kinds a carry could be mistaken for (Plan never takes one of them) — a weapon / tool only in my hand
    // or my chosen hand (one only in the bag is not: the carry check counts the bag, so it is never passed over), other gear (armor, accessories)
    // in my main inventory; worn slots never (a worn one is not in the bag). So the gear every member has a spare of in a chest is still sorted
    private static void SortMineGear(World server, Entity player, string me, Func<string, int> groupOf, HashSet<string> mine)
    {
        var em = server.EntityManager; if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        var hand = new HashSet<int>(); int held = AIBody.HeldHotbarSlot(em, player); if (held >= 0) hand.Add(held);
        if (AIInventory.TryChosenHand(server, player, false, out int w, out _, out _) && w >= 0) hand.Add(w);
        if (AIInventory.TryChosenHand(server, player, true, out int pk, out _, out _) && pk >= 0) hand.Add(pk);
        int end = Math.Min(buf.Length, AIInventory.MainEnd(server, player));
        var have = new Dictionary<string, long>(StringComparer.Ordinal);
        for (int i = 0; i < end; i++)
        {
            if (buf[i].objectID == ObjectID.None) continue;
            string it = buf[i].objectID.ToString();
            if (groupOf(it) != ChestGroup.Gear) continue;
            var info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
            if (info != null && !AIChestSortIdle.MineSlot((int)info.objectType, hand.Contains(i))) continue;
            have[it] = (have.TryGetValue(it, out long h) ? h : 0) + AIInventory.Quantity(buf[i]);
        }
        foreach (var kv in have) if (kv.Value > Registry.SortOwed(me, kv.Key)) mine.Add(kv.Key);
    }
    private static string SortCarryText(string me)
    {
        var l = new List<string>(); foreach (var r in Registry.SortRows(me)) if (r.Count > 0) l.Add($"{r.Item} {r.Count}");
        return string.Join(", ", l);
    }
    internal static List<MeBagSortEntry> CaptureSortCarry()
    {
        if (!AITestSwitches.ChestSortActive || !_sortEver) return null;
        try
        {
            var list = new List<MeBagSortEntry>();
            foreach (var r in Registry.SortRows(AIAgent.Cur.Name))
                if (r.Count > 0) list.Add(new MeBagSortEntry(r.Item, r.Count));
            return list.Count == 0 ? null : list;
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- AIShare.Tick's line
    // chestsort turned off (재검수 B'12): the Sort marks go (plain surplus rows, deposited as before). On: a carry no longer in the ledger is
    // forgotten; SORT-AUDIT of the main base every 5 min (8-3)
    internal static void SortTick(World server, Entity player)
    {
        if (!AITestSwitches.ChestSortActive)
        {
            if (!_sortEver) { if (_sortSaved != null && _sortSaved.Count > 0) SortCarryOff(); return; }   // review-k7b M3: kept rows of members never back go too (off from the start: _sortSaved null)
            _sortEver = false;
            try { int n = Registry.ClearSort(); if (n > 0) AIPlayerSpikeMod.Log($"SORT: chestsort off — {n} sort carr(y/ies) are plain surplus now (deposited as before)"); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: sort marks clear failed", e); }
            SortCarryOff();   // review-k7 L1: off means plain surplus — the kept carries go too
            return;
        }
        long ms = NowMs;
        try
        {
            string me = AIAgent.Cur.Name; var run = SortRunOf(me);
            // review-k7 L2: the idle work ended and the take errand never ran (held, refused): the take is forgotten
            if (run.Taking != null && !AIPlanner.Idle.Active && !SortTakeRunning(run)) run.TakeForget();
            if (server != null) SortCarryKeep(server, player, me, run, ms);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: sort tick failed", e); }
        if (ms - _sortAuditMs < SortAuditMs || server == null) return;
        _sortAuditMs = ms;
        try
        {
            var main = AIShareBases.Main(SharedBases());
            if (string.IsNullOrEmpty(main.Id) || !RoledOn(server, main, out var rows, out var roles, fresh: true)) return;
            AIPlayerSpikeMod.Log(AIChestSort.AuditLine(main.Id, AIChestSort.Audit(rows, roles, it => GroupOfName(server, it), it => StackOfName(server, it))));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: sort audit failed", e); }
    }

    // ---------------------------------------------------------------- review-k7 L1 (HEAD 결정: 물건 보존): the carries across a world leave
    // The world's carry file (AIPlayers/<world>/chest-sort-carry.txt) holds every member's sort carry rows: read once a world at the first
    // active tick; a member's rows come back at its own first active tick (no more than its bag holds — a sort carry again, so it goes into its
    // role chest and is never the member's own gear); every change of a member's rows writes the file (AIRecordWriter.Shared: off the main
    // thread). A member that left the world (Withdraw) keeps its saved rows and gets them back when it comes in again.
    private static Dictionary<string, List<(string item, int n, string to, string dur)>> _sortSaved; private static string _sortSavedWorld;
    private static readonly HashSet<string> _sortRestored = new HashSet<string>(StringComparer.Ordinal);
    private static volatile bool _sortCarryRetry;   // review-k7b M1: the last write failed — write again at the next tick
    private static string SortCarryPath(string world) => System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "AIPlayers", world, AIChestSortIdle.CarryFileName);
    // review-k7b N3: the states (ObjectDataCD.amount) of my main-inventory slots of a stack-1 item — all of them, and those not in my hand /
    // chosen hand (a carry is not held while it is carried: the picks pass over it)
    private static bool SortSlotStates(World server, Entity player, ObjectID id, List<int> all, List<int> bagOnly)
    {
        var info = PugDatabase.GetObjectInfo(id, 0); if (info == null || info.isStackable) return false;
        var em = server.EntityManager; if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        var hand = new HashSet<int>(); int held = AIBody.HeldHotbarSlot(em, player); if (held >= 0) hand.Add(held);
        if (AIInventory.TryChosenHand(server, player, false, out int w, out _, out _) && w >= 0) hand.Add(w);
        if (AIInventory.TryChosenHand(server, player, true, out int pk, out _, out _) && pk >= 0) hand.Add(pk);
        int end = Math.Min(buf.Length, AIInventory.MainEnd(server, player));
        for (int i = 0; i < end; i++) if (buf[i].objectID == id) { all.Add(buf[i].objectData.amount); if (!hand.Contains(i)) bagOnly.Add(buf[i].objectData.amount); }
        return true;
    }
    private static void SortCarryKeep(World server, Entity player, string me, SortIdleRun run, long ms)
    {
        string w = AIPlayerSpikeMod.WorldId; if (string.IsNullOrEmpty(w)) return;
        if (_sortSavedWorld != w)
        {
            _sortSavedWorld = w; _sortRestored.Clear();
            string path = SortCarryPath(w);
            try { _sortSaved = AIChestSortIdle.CarryParse(System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path, System.Text.Encoding.UTF8) : ""); }
            catch (Exception e) { AIPlayerSpikeMod.LogError($"SORT: {path} not read (no kept carries)", e); _sortSaved = new Dictionary<string, List<(string item, int n, string to, string dur)>>(StringComparer.Ordinal); }
            if (_sortSaved.Count > 0) AIPlayerSpikeMod.Log($"SORT: sort carries kept from the last session — {string.Join("; ", new List<string>(_sortSaved.Keys).ConvertAll(k => k + " " + string.Join(", ", _sortSaved[k].ConvertAll(r => $"{r.item} {r.n}"))))}");
        }
        if (_sortRestored.Add(me) && _sortSaved.TryGetValue(me, out var back))
            foreach (var (item, n, to, dur) in back)
            {
                if (!Enum.TryParse(item, out ObjectID id)) continue;
                int bag = AIInventory.Available(server, player, id);
                // review-k7b N3: a gear row comes back only for slots of the same id in the same state (not a gear of the kind got since)
                if (!string.IsNullOrEmpty(dur)) { var all = new List<int>(); var bagOnly = new List<int>(); bag = SortSlotStates(server, player, id, all, bagOnly) ? Math.Min(bag, AIChestSortIdle.DurMatch(dur, all)) : 0; }
                int k = AIChestSortIdle.CarryBack(n, bag) - Registry.SortOwed(me, item);
                if (k <= 0) { if (!string.IsNullOrEmpty(dur)) AIPlayerSpikeMod.Log($"SORT {me}: kept carry {item} {n} not back — no slot of it in the same state ({dur})"); continue; }
                Registry.AddOwed(me, item, k, "", to, "정리 운반(월드를 떠나기 전에 꺼낸 것)", ms, sort: true);
                _sortEver = true; M.Gate.Force();
                AIPlayerSpikeMod.Log($"SORT {me}: carry {item} {k} back from the last session (saved {n}{(string.IsNullOrEmpty(dur) ? "" : " state " + dur)}) for {to} — it goes into its role chest");
            }
        bool retry = _sortCarryRetry;
        int sig = Registry.SortSig(me);
        if (sig == run.CarrySig && !retry) return;
        run.CarrySig = sig;
        var now = new List<(string item, int n, string to, string dur)>();
        foreach (var r in Registry.SortRows(me))
        {
            if (r.Count <= 0) continue;
            string dur = "";
            if (Enum.TryParse(r.Item, out ObjectID rid)) { var all = new List<int>(); var bagOnly = new List<int>(); if (SortSlotStates(server, player, rid, all, bagOnly)) { var pick = bagOnly.Count >= r.Count ? bagOnly : all; dur = AIChestSortIdle.DurText(pick.GetRange(0, Math.Min(r.Count, pick.Count))); } }
            now.Add((r.Item, r.Count, r.ToChest ?? "", dur));
        }
        _sortSaved.TryGetValue(me, out var was);
        if (!retry && AIChestSortIdle.CarrySame(was ?? new List<(string, int, string, string)>(), now)) return;
        _sortCarryRetry = false;
        if (now.Count == 0) _sortSaved.Remove(me); else _sortSaved[me] = now;
        AIRecordWriter.Shared.Replace(SortCarryPath(w), AIChestSortIdle.CarryWrite(_sortSaved), AIRecordWriter.Utf8, null, _ => _sortCarryRetry = true);
    }
    // chestsort turned off: no carry is kept (plain surplus, 재검수 B'12)
    private static void SortCarryOff()
    {
        if (_sortSaved == null || _sortSaved.Count == 0 || string.IsNullOrEmpty(_sortSavedWorld)) return;
        _sortSaved.Clear();
        try { AIRecordWriter.Shared.Replace(SortCarryPath(_sortSavedWorld), "", AIRecordWriter.Utf8); } catch (Exception e) { AIPlayerSpikeMod.LogError("SORT: carry file not cleared", e); }
    }
    // a member left the world (AIShare.Withdraw's line): its saved carries stay in the file and come back when it comes in again
    private static void SortWithdrawn(string member) { _sortRestored.Remove(member ?? ""); _sortRuns.Remove(member ?? ""); }

    // ---------------------------------------------------------------- /ai <member> sort now|plan|off (5-2, review-k12 B6)
    // the words the host command takes (active only; off — and any other word, facts: the test command as before)
    internal static bool SortHostWord(string[] parts)
    {
        if (!AITestSwitches.ChestSortActive || parts == null || parts.Length < 3) return false;
        string w = (parts[2] ?? "").ToLowerInvariant();
        return w == "now" || w == "plan" || w == "off" || w == "지금" || w == "계획" || w == "끔";
    }
    internal static void SortCommand(World server, Entity player, string[] parts)
    {
        string me = AIAgent.Cur.Name, w = (parts[2] ?? "").ToLowerInvariant(); var run = SortRunOf(me);
        try
        {
            if (w == "off" || w == "끔")
            {
                run.Off = true; run.Trip = null;
                AIPlayerSpikeMod.Log($"SORT {me}: off by the host (until /ai {me} sort now or the world is left)");
                AIPlayerSpikeMod.Reply($"정리 끔: {me} — 다시 하려면 /ai {me} sort now (가방의 운반분은 다음 맡기기로 넣음)");
                return;
            }
            if (w == "now" || w == "지금")
            {
                run.Now(); _sortNone.Clear();
                bool idle = AIPlanner.Idle.Active, plan = AIPlanner.PlanActive;
                AIPlayerSpikeMod.Log($"SORT {me}: now by the host ({(idle ? "the idle work runs: the next look" : "not idle: the next idle work")})");
                AIPlayerSpikeMod.Reply(idle ? $"정리: {me} — 다음 살핌에 정리(쉼·한 대기 상한을 한 번 무시)" : $"정리: {me} — {(plan ? "계획 중" : "대기 작업 아님")} — 대기 작업이 되면 먼저 함");
                return;
            }
            // plan: words only (5-2)
            float3 p = AIBody.Pos(server, player);
            if (!SortBaseAt(server, p.x, p.z, out var b, out var rows, out var roles))
            {
                AIPlayerSpikeMod.Reply($"정리 계획: {me}는 정리하는 기지(본 기지, 상자 표 Live, 용도 있음) 안에 있지 않음");
                return;
            }
            long ms = NowMs;
            var pf = SortPlanFactsOf(server, player, null, b, rows, roles, AIBody.BagEmptySlots(server, player), ms, out var why);
            var m = AIChestSort.Plan(pf);
            var audit = AIChestSort.Audit(rows, roles, pf.GroupOf, pf.StackOf);
            string line = AIChestSort.AuditLine(b.Id, audit);
            AIPlayerSpikeMod.Log($"SORT {me}: plan by the host — {(m.Takes.Count > 0 ? AIChestSortIdle.TripText(m) : m.Why)}; {line}");
            var gf = new SortGateFacts { On = true, InBase = true, Me = me, Carrying = Registry.SortOwed(me) > 0, BagFree = pf.BagFree, TableLive = true, TableAgeMs = AIChestSortBase.TableAgeMs(b.Id, ms), LeaseHolder = _sortLease.Holder(b.Id, ms) };
            float now = UnityEngine.Time.realtimeSinceStartup;
            string gate = AIPlanner.Idle.Active ? new SortIdleRun { Off = run.Off, Trips = run.Trips, FirstAt = run.FirstAt, RestUntil = run.RestUntil, FailRestUntil = run.FailRestUntil, NowAsked = run.NowAsked }.Gate(gf, now) : "대기 작업 아님";
            string next = m.Takes.Count == 0 ? m.Why : $"{TileWords(m.From)}에서 " + string.Join(", ", m.Takes.ConvertAll(t => $"{t.Item} {t.N}→{roles.Label(t.To)} {TileWords(t.To)}"));
            AIPlayerSpikeMod.Reply($"정리 계획 {b.Label}: 제자리 아닌 칸 {audit.Misplaced}(상자 {audit.Chests}, 빈 {audit.Empty}) · 다음 {next}{(why.Count > 0 ? $" · 손대지 않음 {string.Join(", ", why)}" : "")} · 지금 {(gate ?? "할 수 있음")}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: /ai sort failed", e); }
    }
    private static string TileWords(string key) => AIPlanCode.TileOf(key, out int x, out int y) ? x + "," + y : key;

    // the world was left (ChestSortClear's line)
    private static void SortClear() { _sortRuns.Clear(); _sortLease.Clear(); _sortMemo.Clear(); _sortTouch.Clear(); _sortNone.Clear(); _sortAuditMs = 0; _sortEver = false; _sortSaved = null; _sortSavedWorld = null; _sortRestored.Clear(); }   // the carry file stays (L1)
}
