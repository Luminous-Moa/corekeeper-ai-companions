// AIShare — 안 쓰는 물건 정리 (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 묶음 ① X1 · X2 · X2b): the game side of the bag tidy the LLM
// names — the bag as the tidy reads it, the kind with chest sorting active, the stash and the foretold defaults on the tidy rows (the rules are
// Core/AIShareRules.cs KeepOf and Core/AIBagStash.cs). Everything here runs only with AITestSwitches.ChestSortActive (off: AIShare.cs
// as before).
using System;
using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

public static partial class AIShare
{
    // 안 쓰는 물건 정리 X2: per member, the idle work's tidy (T3) — the stopped plan it guards (snapped when the idle work starts: the answer
    // that keeps the idle work going forgets the stopped plan, ForgetStopped), the items that failed, the errand running and its words.
    // Not state the W check list reads (a static readonly table, as AIShare's Mine)
    private sealed class BagRun
    {
        public string T3Source = ""; public List<PlanStep> T3Rest = new List<PlanStep>(); public Dictionary<string, int> T3Taken = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> T1Kept;   // 가방 남김 실기 D3: what the last T1 (chest sorting on) kept as this plan's takes — the next T3 keeps it too, once
        public string T1KeptSource = "", LastPlanSource = "";   // 재검수 3 사소-1: that T1's plan, the plan set last (AIShare.TidyPlanSet)
        public readonly HashSet<string> T3Failed = new HashSet<string>(StringComparer.Ordinal);
        public readonly Dictionary<string, int> T3WalkRetries = new Dictionary<string, int>(StringComparer.Ordinal);
        public bool T3Running;
        public string Doing = "", DoingItem = "", DoingWhere = ""; public int DoingCount;   // me.bag_tidy while an errand runs
        public string RowsSig = "", WaitSig = "";   // the last T3 / ⑥ rows logged (one line when they change)
        public readonly AITidyGoalKept GoalKept = new AITidyGoalKept();   // 기지 선택 실기 결함 1·2: what a goal not of a plan left in the bag (T3 · ⑥ keep it until the next goal / plan)
    }
    private static readonly Dictionary<string, BagRun> _bagRuns = new Dictionary<string, BagRun>(StringComparer.Ordinal);
    private static BagRun Bag { get { string n = AIAgent.Cur.Name ?? ""; if (!_bagRuns.TryGetValue(n, out var r)) _bagRuns[n] = r = new BagRun(); return r; } }

    // the idle work starts (AIPlanner.IdleStart): the stopped plan's rest and what it took out are what T3 keeps (design 2-5, 검수 A1)
    internal static void TidyIdleStart(string source, PlanStep at, IList<PlanStep> rest, IList<PlanStep> done)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var r = Bag; r.T3Source = source ?? ""; r.T3Rest = new List<PlanStep>(); r.T3Failed.Clear(); r.T3WalkRetries.Clear(); r.T3Running = false; r.RowsSig = "";
        if (at != null) r.T3Rest.Add(at);
        if (rest != null) r.T3Rest.AddRange(rest);
        r.T3Taken = AIShareRules.MergeTaken(AIShareRules.PlanTaken(done), AIShareRules.T1KeptFor(r.T1KeptSource, r.LastPlanSource) ? r.T1Kept : null); r.T1Kept = null;   // 가방 남김 실기 D3 · 재검수 3 사소-1
    }
    // 재검수 3 사소-1: a plan was set (AIPlanner Apply) — a T1 record of an earlier plan no longer counts at the next T3
    internal static void TidyPlanSet(string source) { if (AITestSwitches.ChestSortActive) { Bag.LastPlanSource = source ?? ""; TidyGoalKeptRelease("plan"); } }
    // 기지 선택 실기 결함 1·2 (사용자 결정 2026-11-26 "다음 목표·계획까지"): a goal ended (AIGoals.ClearGoal, the goal not cleared yet) — a take or a
    // counted store not of a plan that ended well keeps what it left in the bag for T3 and ⑥; a new goal (AIGoals.SetGoal) or plan (TidyPlanSet) ends it
    internal static void TidyGoalEnded(GoalKind kind, string item, int count, int keep, bool endedWell, bool planStep, int bagAfter)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var k = Bag.GoalKept; k.Ended(kind, item, count, keep, endedWell, planStep, bagAfter);
        if (k.Kept.TryGetValue(item ?? "", out int n)) AIPlayerSpikeMod.Log($"SHARE {AIAgent.Cur.Name}: tidy keeps {item} {n} (the ended goal's, until the next goal / plan)");
    }
    internal static void TidyGoalKeptRelease(string why)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var k = Bag.GoalKept; if (k.Kept.Count == 0) return;
        AIPlayerSpikeMod.Log($"SHARE {AIAgent.Cur.Name}: tidy keeps no more {string.Join(",", new List<string>(k.Kept.Keys))} (new {why})");
        k.Release();
    }
    internal static bool TidyIdleRunning => AITestSwitches.ChestSortActive && Bag.T3Running;
    internal static string TidyIdleSource => AITestSwitches.ChestSortActive ? Bag.T3Source : "";   // 고침 1 (하-4): the stopped plan T3 guards (its names kept)

    // 안 쓰는 물건 정리 X2 (design 2-5 T3 · 2-9 ⑥): the tidy's store rows in the main base — the defaults (torch, Special only once foretold)
    // and the LLM's stash, guarded like T1 · T2: T3 keeps the stopped plan's rest (the walk record's later use; no record: an item a rest
    // step names is not put), what it took out, what is owed, a carried station; ⑥ has no plan (the unbound names only). Items that failed
    // in this wait are left out. One log line when the rows change: "SHARE <me>: tidy T3: …" / "TIDYWAIT take …" (재검수 9-4)
    internal static List<(string item, int count, string where)> TidyIdleRows(World w, Entity p, bool wait)
    {
        var res = new List<(string item, int count, string where)>();
        if (!AITestSwitches.ChestSortActive) return res;
        var m = M; string me = AIAgent.Cur.Name;
        if (!m.Placed || w == null || !InMainBase(m.X, m.Y)) return res;
        var r = Bag; var pl = AIPlanner.Cur;
        var needs = TidyIdleNeeds(wait, out string src);
        var items = ReadTidyItems(w, p, needs, on: true, keepCarried: true);
        StashOn(items, src, AIShareRules.TidyAt.Idle, null);
        var main = AIShareBases.Main(SharedBases());
        foreach (var t in AIShareRules.TidyPlan(items, wait ? (ICollection<string>)pl.TidyWait.Failed : r.T3Failed, AIShareRules.TidyAt.Idle))
        {
            var spot = TidyChest(w, p, main, t);
            if (spot == null) continue;
            res.Add((t.Item, t.Put, spot.Key));
        }
        res.AddRange(AIPlanner.UnusedRows(w, p, wait, wait ? (ICollection<string>)pl.TidyWait.Failed : r.T3Failed, Time.realtimeSinceStartup));   // 안 쓰는 물건 정리 X7a (5-1): the marked gear (T3 · ⑥), after the bag rows
        string sig = string.Join(" → ", res.ConvertAll(x => $"{x.item} {x.count} {x.where}"));
        if (wait ? sig != r.WaitSig : sig != r.RowsSig)
        {
            if (wait) { r.WaitSig = sig; if (sig != "") AIPlayerSpikeMod.Log($"TIDYWAIT take {me}: {sig}"); }
            else { r.RowsSig = sig; if (sig != "") AIPlayerSpikeMod.Log($"SHARE {me}: tidy T3: {sig}"); }
        }
        return res;
    }

    // what T3 / ⑥ keep in the bag: T3 the stopped plan's rest (its walk record, else the names of its steps) and its takes; both the
    // ended goal's takes; ⑥ has no plan
    private static TidyBagNeeds TidyIdleNeeds(bool wait, out string src)
    {
        var r = Bag; var m = M;
        src = wait ? "" : r.T3Source;
        var rest = wait ? new List<PlanStep>() : r.T3Rest;
        var taken = AIShareRules.MergeTaken(wait ? null : r.T3Taken, r.GoalKept.Kept);   // 기지 선택 실기 결함 1·2: the ended goal's too, in T3 and ⑥
        var walk = !wait && src != "" && m.Walk != null && m.Walk.PlanSource == src ? m.Walk : null;
        HashSet<string> named = null;
        if (walk == null && rest.Count > 0)
        {
            named = new HashSet<string>(StringComparer.Ordinal);
            foreach (var step in rest) if (step?.Item != null) named.Add(step.Item);
        }
        return new TidyBagNeeds(rest, walk, taken, named);
    }

    // an idle tidy errand (T3 or ⑥) was applied: its words for me.bag_tidy until it ends
    internal static void TidyErrandApplied(bool wait, string item, int count, string where)
    {
        var r = Bag; if (!wait) r.T3Running = true;
        r.DoingItem = item ?? ""; r.DoingCount = count; r.DoingWhere = where ?? "";
        string role = RoleAt(where);
        r.Doing = $"{item} {count} → 상자 {Tile(where)}{(role == "" ? "" : "(" + role + ")")}에 넣는 중";
        AIPlanner.UnusedRowApplied(item, where);   // 안 쓰는 물건 정리 X7a: the gear move this row carries (none: a bag row)
    }
    // Records the end of an idle tidy errand; WalkBlocked allows up to ShareTidyGate.MaxWalkRetries retries before excluding the item.
    internal static void TidyErrandEnded(bool wait, bool ok, TidyFailKind failKind = TidyFailKind.SkillFailed, string skillReason = "", ErrandFailKind errandFail = ErrandFailKind.Other)
    {
        var r = Bag; string item = r.DoingItem, where = r.DoingWhere; int n = r.DoingCount;
        if (!wait) r.T3Running = false;
        r.Doing = ""; r.DoingItem = ""; r.DoingWhere = "";
        AIPlanner.UnusedRowEnded(ok);
        if (item == "") return;
        string logWhy = failKind == TidyFailKind.NoChestRoute ? "넣을 상자 줄을 만들지 못함(길·자리)" : (skillReason ?? "");
        if (ok) { AIPlanner.AddEventRecord(EventRecord.StorageTidyMoved(item, n, RoleFactAt(where), Tile(where)), force: true); TidyPut(item, where); }
        else if (failKind != TidyFailKind.NoChestRoute && errandFail == ErrandFailKind.WalkBlocked)
        {
            var retries = wait ? AIPlanner.Cur.TidyWait.WalkRetries : r.T3WalkRetries;
            int tries = (retries.TryGetValue(item, out int cur) ? cur : 0) + 1;
            retries[item] = tries;
            if (tries <= ShareTidyGate.MaxWalkRetries)
            {
                AIPlayerSpikeMod.Log($"{(wait ? "TIDYWAIT" : "SHARE " + AIAgent.Cur.Name + ": tidy T3")} row {item} {n} {where} walk blocked retry {tries}/{ShareTidyGate.MaxWalkRetries}: {logWhy}");
                return;
            }
            if (wait) AIPlanner.Cur.TidyWait.Failed.Add(item); else r.T3Failed.Add(item);
            AIPlanner.AddEventRecord(EventRecord.StorageTidyFailed(item, failKind, skillReason), force: true);
        }
        else
        {
            if (wait) AIPlanner.Cur.TidyWait.Failed.Add(item); else r.T3Failed.Add(item);
            AIPlanner.AddEventRecord(EventRecord.StorageTidyFailed(item, failKind, skillReason), force: true);
        }
        AIPlayerSpikeMod.Log($"{(wait ? "TIDYWAIT" : "SHARE " + AIAgent.Cur.Name + ": tidy T3")} row {item} {n} {where} {(ok ? "ok" : "failed: " + logWhy)}");
    }
    internal static void TidyErrandYield(bool wait)
    {
        var r = Bag;
        if (!wait) r.T3Running = false;
        r.Doing = "";
        r.DoingItem = "";
        r.DoingWhere = "";
        AIPlanner.UnusedRowYield();
    }
    internal static string CaptureBagTidyDoing()
    {
        if (!AITestSwitches.ChestSortActive) return "";
        if (AIQuickStack.BusyNow) return AIQuickStackRules.DoingText;
        return Bag.Doing ?? "";
    }
    static string Tile(string where) => AIPlanCode.TileOf(where, out int x, out int y) ? $"{x},{y}" : where ?? "";

    // ---------------------------------------------------------------- X2b: the report side (design 2-4 · 2-8 · 4-2)
    // a confirmed tidy store (an idle errand, or a plan's tidy step: AIPlanner.ShareAfterDone) — noted for stored_special (Special) and
    // BAGTIDY-MISSING (every item)
    internal static void TidyPut(string item, string where)
    {
        if (!AITestSwitches.ChestSortActive || string.IsNullOrEmpty(item)) return;
        bool special = false;
        try { var m = M; if (m.Server != null && Enum.TryParse(item, out ObjectID id)) special = KindOn(m.Server, id) == ShareKind.Special; } catch { }
        AIPlanner.Cur.BagStash.Put(item, special, where, Time.realtimeSinceStartup);
    }
    // tidy_ask's rows (4-2 조건 3): bag — what stays unless named (2-1 '물을 물건', gear out), less what the plan's stash names already;
    // soon — the deferred defaults (torch, Special) not foretold and not named. Each with its role chest and word, '(남은 단계가 씀)' when
    // the rest of the plan (the running one, or the stopped one T3 guards) names it
    internal static void TidyAskRows(World w, Entity p, string planSource, out List<AIBagTidy.Row> bag, out List<AIBagTidy.Row> soon, List<AIBagTidy.Row> put = null, AITunnel.MaterialPlans materialPlans = null)
    {
        bag = new List<AIBagTidy.Row>(); soon = new List<AIBagTidy.Row>();
        if (!AITestSwitches.ChestSortActive) return;
        var m = M; string me = AIAgent.Cur.Name;
        if (!m.Placed || w == null) return;
        var led = AIPlanner.Cur.BagStash; float now = Time.realtimeSinceStartup;
        { var cp = AIPlanner.Cur.Plan; led.Carry(cp.KeepsSource, now); }   // 가방 남김 D5: the carried names count (not asked, not in put)
        var pl = AIPlanner.Cur.Plan; var rest = pl.Active ? pl.Rest() : pl.IsHeld ? pl.HeldRest() : Bag.T3Rest;
        var main = AIShareBases.Main(SharedBases());
        foreach (var kv in TidyBag(w, p, true))
        {
            string it = kv.Key.ToString();
            int held = AIBasePlan.Carried(me, it); if (held >= kv.Value) continue;
            var k = KindOn(w, kv.Key);
            bool ask = AIShareRules.AskKind(k), defer = AIShareRules.Deferred(k);
            bool tell = put != null && AIShareRules.PutTellKind(k);   // 가방 남김 실기 D1: the put row (null: none, as before)
            if (!ask && !defer && !tell || led.Named(it, planSource, now) || defer && led.Foretold(it, now)) continue;
            string to = "";
            if (ask || defer) try { var spot = DepositChestInInternal(w, p, kv.Key, m.X, m.Y, main, materialPlans: materialPlans); if (spot != null) { string role = RoleAt(spot.Key); to = (role == "" ? "" : role + " ") + Tile(spot.Key); } } catch { }   // a put row's chest is resolved only when it is sent (PutRowsTo)
            var row = new AIBagTidy.Row { Item = it, N = kv.Value - held, To = to, Word = AIBagTidy.KindWord(k, it, PugDatabase.GetObjectInfo(kv.Key, 0)?.objectType.ToString()), Rest = rest != null && rest.Exists(s => s != null && s.Item == it) };
            (ask ? bag : defer ? soon : put).Add(row);
        }
        bag.Sort((a, b) => string.CompareOrdinal(a.Item, b.Item)); soon.Sort((a, b) => string.CompareOrdinal(a.Item, b.Item)); put?.Sort((a, b) => string.CompareOrdinal(a.Item, b.Item));
    }
    // me.stored_special (2-8): the Special items a tidy put in, found by name in the main base's chests (the table's rows / the chest
    // memory: AIBase.KnownChests) — a move to another chest only changes the place; none left: the row goes with one event. The rows
    // found, for StoredSpecialJson; null off / none / failed
    internal static List<(string item, int n, string where)> StoredSpecialGather()
    {
        if (!AITestSwitches.ChestSortActive) return null;
        var led = AIPlanner.Cur.BagStash;
        if (led.Stored.Count == 0) return null;
        var found = new List<(string item, int n, string where)>(); var gone = new List<string>();
        try
        {
            var chests = AIBase.KnownChests().FindAll(c => InMainBase(c.tile.x, c.tile.y));
            foreach (var kv in led.Stored)
            {
                if (!Enum.TryParse(kv.Key, out ObjectID id)) { gone.Add(kv.Key); continue; }
                AIBase.ChestMem at = null; int n = 0;
                foreach (var c in chests) if (c.items.TryGetValue(id, out int k) && k > 0) { if (at == null || AIPlaces.ObjectId("chest", c.id.ToString(), c.tile.x, c.tile.y) == kv.Value) { at = c; n = k; } }
                if (at == null) { gone.Add(kv.Key); continue; }
                found.Add((kv.Key, n, AIPlaces.ObjectId("chest", at.id.ToString(), at.tile.x, at.tile.y)));
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("bag tidy: stored_special failed", e); return null; }
        foreach (var f in found) led.Stored[f.item] = f.where;
        foreach (var g in gone) { led.Stored.Remove(g); AIPlanner.AddEventRecord(EventRecord.StorageTidySpecialMissing(g), force: true); }
        return found;
    }
    // 재검수 3 사소-2: the put rows' chests (the role and tile, as the bag / soon rows) — read only for a report that carries them
    internal static void PutRowsTo(World w, Entity p, List<AIBagTidy.Row> put, AITunnel.MaterialPlans materialPlans = null)
    {
        var m = M; if (put == null || put.Count == 0 || !m.Placed || w == null) return;
        var main = AIShareBases.Main(SharedBases());
        foreach (var r in put)
            try { if (Enum.TryParse(r.Item, out ObjectID id)) { var spot = DepositChestInInternal(w, p, id, m.X, m.Y, main, materialPlans: materialPlans); if (spot != null) { string role = RoleAt(spot.Key); r.To = (role == "" ? "" : role + " ") + Tile(spot.Key); } } } catch { }
    }
    static string RoleAt(string where) => RoleFactAt(where).Text;
    static ChestRoleFact RoleFactAt(string where)
    {
        if (!AIPlanCode.TileOf(where, out int x, out int y)) return ChestRoleFact.None;
        var c = AIBase.KnownChests().Find(k => k.tile.x == x && k.tile.y == y);
        return c == null ? ChestRoleFact.None : ChestRoleOf(c.id, x, y);
    }

    // 안 쓰는 물건 정리 X2 ① (design 2-3, 검수 M3 · 재검수 L3-3): the new plan's front at the main base — the stash and the foretold torch /
    // Special; the new plan's own walk record (ReceiveFill published it before ShareSetFront) keeps what its steps use, craft materials
    // included. No record (ReceiveFill failed): an item a step names or a craft step's material is not put
    internal static List<PlanStep> FrontTidySteps(World w, Entity p) => NamedTidySteps(w, p, AIShareRules.TidyAt.Front, "①", 0);
    // ② (design 2-3 · 2-9, 검수 H3): after a step that ended in the main base with a step after it — the stash only, the rest guarded
    internal static List<PlanStep> StepEndTidySteps(World w, Entity p) => NamedTidySteps(w, p, AIShareRules.TidyAt.StepEnd, "②", AIPlanner.Cur.Plan.Index + 1);
    private static List<PlanStep> NamedTidySteps(World w, Entity p, AIShareRules.TidyAt at, string label, int from)
    {
        var res = new List<PlanStep>();
        if (!AITestSwitches.ChestSortActive) return res;
        var m = M; string me = AIAgent.Cur.Name;
        if (!m.Placed || w == null || !InMainBase(m.X, m.Y)) return res;
        var st = AIPlanner.Cur.Plan; string source = st.Source ?? "";
        var all = st.Steps(); var rest = from <= 0 ? all : from < all.Count ? all.GetRange(from, all.Count - from) : new List<PlanStep>();
        var walk = m.Walk != null && m.Walk.PlanSource == source ? m.Walk : null;
        HashSet<string> named = null;
        if (walk == null)
        {
            named = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in rest)
            {
                if (s == null || string.IsNullOrEmpty(s.Item)) continue;
                named.Add(s.Item);
                if (s.Do == "craft" && Enum.TryParse(s.Item, out ObjectID cid))
                    try { foreach (var mat in AICraft.Materials(w, p, cid, Math.Max(1, s.Count))) named.Add(mat.id.ToString()); } catch (Exception e) { AIPlayerSpikeMod.LogError("bag tidy: craft materials of " + s.Item + " failed", e); }
            }
        }
        // 고침 1 (검수 하-3): ② keeps what this plan's takes took out (PlanTaken, the steps done and the one that just ended); ① has a new plan
        Dictionary<string, int> taken = null;
        if (at == AIShareRules.TidyAt.StepEnd) taken = TidyBagNeeds.Taken(st, includeCurrent: true);
        var needs = new TidyBagNeeds(rest, walk, taken, named);
        var items = ReadTidyItems(w, p, needs, on: true, keepCarried: true);
        StashOn(items, source, at, label);
        AppendTidySteps(res, w, p, items, source, at, label);
        if (res.Count > 0) AIPlayerSpikeMod.Log($"SHARE {me}: tidy {label}{(walk == null ? " (no walk record of " + source + ": the steps' names kept)" : "")}: {string.Join(" → ", res.ConvertAll(x => x.Text))}");
        return res;
    }

    // 안 쓰는 물건 정리 X1 (design 2-1, 검수 B8 · L4): the bag as the tidy reads it — the main inventory, variation 0 (as before); with
    // chest sorting includes food and Special items of any variation (a cooked dish, a pet), one count per item name
    private static Dictionary<ObjectID, int> TidyBag(World w, Entity p, bool on)
    {
        var bag = new Dictionary<ObjectID, int>();
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++)
        {
            if (!AIInventory.Read(w, p, i, out var x) || x.objectID == ObjectID.None) continue;
            if (x.variation != 0) { if (!on) continue; var k = KindOn(w, x.objectID, x.variation); if (k != ShareKind.Food && k != ShareKind.Special) continue; }
            bag[x.objectID] = (bag.TryGetValue(x.objectID, out int n) ? n : 0) + AIInventory.Quantity(x);
        }
        return bag;
    }
    // 안 쓰는 물건 정리 X1: the LLM's stash (AIBagStash, the plan planSource; "" the unbound names only) and the foretold defaults on the
    // rows; an item named but kept by the plan's need is said once per plan (design 2-3: 'stash: Furnace 1 남김 — 남은 단계가 씀')
    private static void StashOn(List<TidyItem> items, string planSource, AIShareRules.TidyAt at, string trigger)
    {
        var led = AIPlanner.Cur.BagStash; float now = Time.realtimeSinceStartup; var m = M;
        { var pl = AIPlanner.Cur.Plan; led.Carry(pl.KeepsSource, now); }   // 가방 남김 D5: an ended / stopped plan's names carried before they are read
        foreach (var t in items)
        {
            t.On = true;
            if (!AIShareRules.IsGearKind(t.Kind)) t.Stash = led.KeepFor(t.Item, planSource, now);
            t.Foretold = led.Foretold(t.Item, now);
            if (trigger != null && t.Stash != AIBagStash.NoStash && t.Stash >= 0 && t.PlanNeed > 0 && t.Bag > t.Stash && m.Said.Add("stash-need:" + planSource + ":" + t.Item))
                AIPlanner.AddEventRecord(EventRecord.StorageStashPlanKept(t.Item, Math.Min(t.Bag, t.PlanNeed + t.Stash)), force: false);
        }
    }
    // 안 쓰는 물건 정리 X1 (design 2-1 갈래 가리기): the kind with chest sorting active — gear first (its own answer, never stash), the Special items
    // (grave item, unique parts, key items, pets: put by default, KeepAlways not read), then the old split, and the stations, chests and
    // explosives apart (their words in tidy_ask; they stay unless named, as Other did). variation: a cooked dish's heal info
    internal static ShareKind KindOn(World server, ObjectID id, int variation = 0)
    {
        string n = id.ToString();
        var info = PugDatabase.GetObjectInfo(id, variation) ?? PugDatabase.GetObjectInfo(id, 0);
        if (info != null && AIChestSort.IsGearType((int)info.objectType)) return ShareKind.Tool;
        if (AIShareRules.IsSpecial(n, info?.objectType.ToString())) return ShareKind.Special;
        if (AIBase.StorableKind(server, id, 0)) return info != null && info.objectType == ObjectType.PlaceablePrefab ? ShareKind.Block : ShareKind.Material;
        if (n.Contains("Torch")) return ShareKind.Torch;
        if (AIFarm.IsSeed(server, id)) return ShareKind.Seed;
        if (!string.IsNullOrEmpty(AIItems.HealInfo(server, id, variation))) return n.Contains("Potion") || n.Contains("Salve") || n.Contains("Bandage") ? ShareKind.Healing : ShareKind.Food;
        if (info != null && (int)info.objectType == AIChestSort.TypeEatable) return ShareKind.Food;   // a dish whose heal is not read
        if (AIBase.IsStationItem(server, id)) return ShareKind.Station;
        if (AIBase.IsChestItem(server, id)) return ShareKind.Chest;
        if (AIBase.IsExplosiveItem(server, id)) return ShareKind.Explosive;
        return ShareKind.Other;
    }
}
