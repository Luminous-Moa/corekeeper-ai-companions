// 상자분류정리 D-S1 (사용자 결정 C, 2026-11-16, work/2026-11/2026-11-15-상자분류정리/impl-ds1.md): the game side of 'a store with no where,
// received outside every base, is carried until the sorted main base'. The rules are Core (Core/AIChestSortDefer.cs); the plan side is
// AIPlanner.StoreRoute.cs (the step-start gate, step 1, the return when the bag is full). No new walk, chest pick or transfer: in the main
// base the carried items join the deposit's own list (DepositSteps → DepositChestIn by the roles: IdleDeposits, a new plan's front, before
// a step leaves the base); the bag full → the A path's expansion (StoreRouteExpand) as deposit steps.
// Everything returns 'as before' (nothing, null, "", AsBefore) unless AITestSwitches.ChestSortActive and AIPlayers/chestsort-defer.off is
// absent (DeferActive): off, no fact is read, no file is touched and nothing is logged.
//   StoreDeferPick     the gate's question: as before / carried / to the role chests now
//   StoreDefer         the step's items into the member's list (merged), the file written
//   DeferDeposits      DepositSteps' line: the carried items, cut to the bag, in the sorted main base only
//   DeferStored        NoteStored's line: a confirmed put into the main base takes them off the list (another's share first)
//   DeferReturnSteps   the bag full while carrying: the A path's role chest steps
//   DeferJson          the report's me.bag_defer ('기지에 들어가면 넣을 것')
//   DeferLock          an item locked: its carried count cut to what the lock leaves over
//   DeferTick          AIShare.Tick's line: the world's file read once, the list cut to the bag once a second
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIShare
{
    private static readonly DeferBook _defer = new DeferBook();
    private static string _deferWorld;                      // the world whose file was read
    private static volatile bool _deferRetry;               // the last write failed — write again at the next tick
    private static bool _deferDirty;
    private static readonly Dictionary<string, long> _deferCountAt = new Dictionary<string, long>(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> _deferBackAt = new Dictionary<string, long>(StringComparer.Ordinal);
    private static readonly DeferFails _deferFails = new DeferFails();   // review-ds1 C4
    private static readonly Dictionary<string, string> _deferIdleItem = new Dictionary<string, string>(StringComparer.Ordinal);   // review-ds1 C4: the idle deposit's item in flight
    internal static bool DeferActive => AITestSwitches.ChestSortActive && AITestSwitches.ChestSortDefer;
    private static string DeferPath(string world) => System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "AIPlayers", world, AIChestSortDefer.FileName);

    // ---------------------------------------------------------------- the step's turn (규칙 1 · 6)
    // hostPlan (review-ds1 C6): the plan answers the host's own words — as before (the A path), as /ai goal 보관
    internal static DeferPick StoreDeferPick(World server, Entity player, PlanStep st, bool hostPlan)
    {
        if (!AITestSwitches.ChestSortActive || !AITestSwitches.ChestSortDefer || st == null || server == null) return DeferPick.AsBefore;
        try
        {
            if (st.Do != "store" || !st.StoreRoute || !AIChestSortDefer.NoWhere(st.Where)) return DeferPick.AsBefore;
            float3 p = AIBody.Pos(server, player);
            var main = AIShareBases.Main(SharedBases());
            return AIChestSortDefer.Pick(new DeferFacts { On = true, DeferOn = true, Store = true, Where = st.Where, InAnyBase = AIChestSortBase.BaseAt(p.x, p.z, out _),
                MainFull = !string.IsNullOrEmpty(main.Id) && ScopeOfBase(main) == ChestSortScope.Full, BagEmpty = AIBody.BagEmptySlots(server, player), HostPlan = hostPlan });
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: store defer check failed (as before)", e); return DeferPick.AsBefore; }
    }
    // 규칙 2 · 3: the items the step would put now into the member's list (null: nothing to put, or an item not read — the old path says so)
    internal static List<(string item, int n)> StoreDefer(World server, Entity player, PlanStep st)
    {
        if (!DeferActive || st == null || server == null) return null;
        try
        {
            if (!string.IsNullOrEmpty(st.Item) && st.Item != "null" && st.Item != "none" && StoreItemName(st.Item) == null) return null;
            var ask = AIStoreRoute.AskOf(st, 0, StoreItemName);
            var items = AIChestSortDefer.Amounts(ask, StoreItemsNow(server, player, ask));
            if (items.Count == 0) return null;
            string me = AIAgent.Cur.Name;
            DeferLoad();
            _defer.Add(me, items, it => AIPlanner.HasStoreProtection(it)); _deferDirty = true;
            DeferRecount(server, player, me, true);
            DeferSave();
            AIPlayerSpikeMod.Log($"STORE-DEFER {me}: '{st.Text}' outside every base — carried until the main base: {AIChestSortDefer.ListText(items)}; the list now [{AIChestSortDefer.ListText(_defer.Of(me))}]");
            return items;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: store defer failed (as before)", e); return null; }
    }

    // ---------------------------------------------------------------- 규칙 5: DepositSteps' line (null: none / not here)
    internal static List<(string item, int n)> DeferDeposits(World server, Entity player, ShareBase dbase)
    {
        if (!DeferActive || server == null) return null;
        try
        {
            string me = AIAgent.Cur.Name;
            if (!_defer.Has(me)) return null;
            var main = AIShareBases.Main(SharedBases());
            if (!AIChestSortDefer.DepositHere(true, true, !string.IsNullOrEmpty(main.Id) && dbase.Id == main.Id, ScopeOfBase(dbase) == ChestSortScope.Full)) return null;
            DeferRecount(server, player, me, true);
            var l = _defer.Of(me);
            return l.Count == 0 ? null : l;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: carried deposit list failed (none)", e); return null; }
    }
    // DepositSteps(true) may go on with no owed entry while something is carried
    internal static bool DeferAny() => DeferActive && _defer.Has(AIAgent.Cur.Name);

    // ---------------------------------------------------------------- NoteStored's line (before the ledger takes its part)
    private static void DeferStored(int x, int y, ObjectID item, int n)
    {
        if (!DeferActive || n <= 0 || item == ObjectID.None) return;
        try
        {
            string me = AIAgent.Cur.Name, it = item.ToString();
            if (_defer.Count(me, it) <= 0) return;
            var main = AIShareBases.Main(SharedBases());
            if (string.IsNullOrEmpty(main.Id) || !AIChestSortBase.BaseAt(x, y, out var b) || b.Id != main.Id) return;   // put elsewhere: the bag count cuts it (규칙 4)
            int cut = _defer.Stored(me, it, n);   // review-ds1 F1: the whole put (the carried count holds the ledger's share as the A path's store would)
            if (cut <= 0) return;
            _deferFails.Ok(me, it); _deferBackAt.Remove(me);   // C4: the failures in a row end; C5: a return that put something does not rest
            M.Deposits.Watch.Stored(it, cut);   // review-ds1 R1: a plan's deposit step that put some of a carried item is no failure (B-1's watch; NoteStored notes it only with owed)
            _deferDirty = true; DeferSave();
            AIPlayerSpikeMod.Log($"STORE-DEFER {me}: {it} {cut} put into chest:{x},{y} (main base) — the list now [{AIChestSortDefer.ListText(_defer.Of(me))}]");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: carried put note failed", e); }
    }

    // ---------------------------------------------------------------- 규칙 6: the bag full while carrying → the A path's steps
    internal static List<PlanStep> DeferReturnSteps(World server, Entity player, bool hostPlan, string kind)
    {
        if (!DeferActive || server == null) return null;
        try
        {
            string me = AIAgent.Cur.Name;
            if (!_defer.Has(me)) return null;
            float3 p = AIBody.Pos(server, player); long ms = NowMs;
            var main = AIShareBases.Main(SharedBases());
            _deferBackAt.TryGetValue(me, out long last);
            if (!AIChestSortDefer.ReturnDue(true, true, true, AIChestSortBase.BaseAt(p.x, p.z, out _), !string.IsNullOrEmpty(main.Id) && ScopeOfBase(main) == ChestSortScope.Full,
                AIBody.BagEmptySlots(server, player), hostPlan, kind, ms, last)) return null;
            _deferBackAt[me] = ms;
            DeferRecount(server, player, me, true);
            var res = new List<PlanStep>(); var why = new List<string>();
            int toMain = SharedBases().FindIndex(b => b.Id == main.Id);
            foreach (var (item, carried) in _defer.Of(me))
            {
                int n = Enum.TryParse(item, out ObjectID id) ? LockCap(item, carried, AIInventory.Available(server, player, id), toMain) : carried;
                if (n <= 0) { why.Add($"{item}: locked"); continue; }
                var r = StoreRouteExpand(server, player, new PlanStep("store", item, n), 0, out _);
                if (r != null && r.Next == ExpandNext.Run) res.AddRange(AIStoreRoute.StepsOf(r));
                else why.Add($"{item}: {(r == null ? "not the sorted base" : r.Why)}");
            }
            AIPlayerSpikeMod.Log($"STORE-DEFER {me}: the bag is full while carrying [{AIChestSortDefer.ListText(_defer.Of(me))}] — {(res.Count > 0 ? "to the main base's role chests: " + string.Join(" → ", res.ConvertAll(s => s.Text)) : "no role chest step")}{(why.Count > 0 ? "; left: " + string.Join("; ", why) : "")}");
            return res;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: carried return failed (none)", e); return null; }
    }

    internal static List<MeBagDeferEntry> CaptureDeferCarry()
    {
        if (!AITestSwitches.ChestSortActive || !AITestSwitches.ChestSortDefer) return null;
        try
        {
            var raw = _defer.Of(AIAgent.Cur.Name);
            if (raw == null || raw.Count == 0) return null;
            var list = new List<MeBagDeferEntry>(raw.Count);
            for (int i = 0; i < raw.Count; i++) list.Add(new MeBagDeferEntry(raw[i].item, raw[i].n));
            return list;
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- AIShare.Tick's line
    internal static void DeferTick(World server, Entity player)
    {
        using var prof = AIFrameProf.D("share", "defer");
        if (!AITestSwitches.ChestSortActive || !AITestSwitches.ChestSortDefer || server == null) return;
        try
        {
            DeferLoad();
            DeferRecount(server, player, AIAgent.Cur.Name, false);
            if (_deferDirty || _deferRetry) DeferSave();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: carried list tick failed", e); }
    }
    // 규칙 4: cut to the bag (once a second at most unless now)
    private static void DeferRecount(World server, Entity player, string me, bool now)
    {
        if (!_defer.Has(me)) return;
        long ms = NowMs;
        if (!now && _deferCountAt.TryGetValue(me, out long at) && ms - at < AIChestSortDefer.RecountMs) return;
        _deferCountAt[me] = ms;
        var was = AIChestSortDefer.ListText(_defer.Of(me));
        if (_defer.Recount(me, it => Enum.TryParse(it, out ObjectID id) ? AIInventory.Available(server, player, id) : 0))
        {
            _deferDirty = true;
            AIPlayerSpikeMod.Log($"STORE-DEFER {me}: the bag holds less than carried — [{was}] → [{AIChestSortDefer.ListText(_defer.Of(me))}]");
        }
    }
    // A lock just set on item: what is carried of it drops to what the lock leaves over (all locked: none) and no longer goes over the lock.
    internal static void DeferLock(World server, Entity player, string item)
    {
        if (!DeferActive || server == null) return;
        try
        {
            string me = AIAgent.Cur.Name; int keep = AIPlanner.EffectiveStoreKeep(server, player, item);
            DeferLoad();
            _defer.LockChanged(me, item);
            if (keep == 0 || _defer.Count(me, item) <= 0) return;
            int free = keep == AIBagLock.All || !Enum.TryParse(item, out ObjectID id) ? 0 : Math.Max(0, AIInventory.Available(server, player, id) - keep);
            if (!_defer.Recount(me, it => it == item ? free : int.MaxValue)) return;
            _deferDirty = true; DeferSave();
            AIPlayerSpikeMod.Log($"STORE-DEFER {me}: {item} locked — the list now [{AIChestSortDefer.ListText(_defer.Of(me))}]");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: carried list not cut to the lock", e); }
    }
    // 규칙 3: the world's file (AIPlayers/<world>/chest-sort-defer.txt), read once a world
    private static void DeferLoad()
    {
        string w = AIPlayerSpikeMod.WorldId; if (string.IsNullOrEmpty(w) || _deferWorld == w) return;
        _deferWorld = w; _defer.Clear(); _deferCountAt.Clear(); _deferBackAt.Clear(); _deferFails.Clear(); _deferIdleItem.Clear(); _deferDirty = false;
        string path = DeferPath(w);
        try { _defer.Load(System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path, System.Text.Encoding.UTF8) : ""); }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"STORE-DEFER: {path} not read (nothing carried)", e); _defer.Clear(); }
        var ms = _defer.Members();
        if (ms.Count > 0) AIPlayerSpikeMod.Log($"STORE-DEFER: carried from the last session — {string.Join("; ", ms.ConvertAll(m => m + " " + AIChestSortDefer.ListText(_defer.Of(m))))}");
    }
    private static void DeferSave()
    {
        if (string.IsNullOrEmpty(_deferWorld) || _deferWorld != AIPlayerSpikeMod.WorldId) return;
        _deferDirty = false; _deferRetry = false;
        AIRecordWriter.Shared.Replace(DeferPath(_deferWorld), _defer.Write(), AIRecordWriter.Utf8, null, _ => _deferRetry = true);
    }
    // the world was left (ChestSortClear's line): memory only — the file stays
    private static void DeferClear() { _defer.Clear(); _deferWorld = null; _deferDirty = false; _deferCountAt.Clear(); _deferBackAt.Clear(); _deferFails.Clear(); _deferIdleItem.Clear(); }

    // ---------------------------------------------------------------- review-ds1 C4: a carried item's deposit failed (3 in a row → let go)
    // the idle deposit row found none (IdlePick), its errand ended not done (CraftScriptEnded), a plan's deposit step passed with nothing
    // stored (DepositsPassed). Only an item on the carried list counts; a confirmed put (DeferStored) clears it
    internal static void DeferDepositFailed(string item)
    {
        if (!DeferActive || string.IsNullOrEmpty(item)) return;
        try
        {
            string me = AIAgent.Cur.Name;
            if (_defer.Count(me, item) <= 0) return;
            if (!_deferFails.Fail(me, item)) { AIPlayerSpikeMod.Log($"STORE-DEFER {me}: the deposit of carried {item} failed ({_deferFails.Of(me, item)}/{AIChestSortDefer.FailMax} in a row)"); return; }
            _defer.Remove(me, item); _deferDirty = true; DeferSave();
            AIPlayerSpikeMod.Log($"STORE-DEFER {me}: carried {item} let go — its deposit failed {AIChestSortDefer.FailMax} times in a row (it stays in the bag)");
            AIPlanner.AddEventRecord(EventRecord.StorageDeferLetGo(item), force: true);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: carried deposit failure note failed", e); }
    }
    internal static void DeferIdleTry(string item) { if (DeferActive) _deferIdleItem[AIAgent.Cur.Name] = item ?? ""; }
    internal static void DeferIdleEnded(bool ok)
    {
        if (!DeferActive || !_deferIdleItem.TryGetValue(AIAgent.Cur.Name, out string it)) return;
        _deferIdleItem.Remove(AIAgent.Cur.Name);
        if (!ok) DeferDepositFailed(it);
    }
    internal static void DeferIdleYield()
    {
        if (!DeferActive) return;
        _deferIdleItem.Remove(AIAgent.Cur.Name);
    }
    // Returns true when the item is only carried (no owed entries) and deferred for the base.
    internal static bool DeferCarriedOnly(string item, bool owedOf) => DeferActive && !owedOf && _defer.Count(AIAgent.Cur.Name, item) > 0;
}
