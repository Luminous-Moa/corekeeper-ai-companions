// AIFirstRepair — 수리대 챙기기 (2026-11-20, 설계 work/2026-11/2026-11-20-수리대-설계.md, 검수 -설계-검수.md 6절): the game side of the first
// repair station. The rules are Core/AIFirstRepairRules.cs (core-tests FIRSTREPAIR); here the facts are gathered, the per-world state kept
// and the hooks answered. firstrepair.off (AIPlayers/): every entry returns at once — no field, no note, no notice, no ToPlace, no slot
// order, no first written.
//   ReportField  AIPlanReport after the base fields: first_repair_station (F · Fb · Fc) or repair_station_note, "" none
//   Answered     AIExpedition.UpperAnswered: an answer to this member ends its wait (lock (a))
//   GoalEnding   AIGoals.ClearGoal beside AIExperience.GoalEnding (중-A): a place SalvageAndRepairStation that ended blocked / exhausted counts
//   Placed       PlaceSkill's station confirm (AIPlace.cs): the first in a base's reach; the host notice when an AI placed it (not moved, 중-4)
//   Seen         AIShare.UploadMemory: a repair station a member remembers standing in a base's reach — the first, no notice
//   (the state)  per world: another world id starts it again (하-2; FirstRepairState.Sync at every entry)
//   PlanInput    AIBasePlan.InputOf: S2 — the main base's design input gets ToPlace SalvageAndRepairStation while none was ever placed
//   NearSlots    AIBasePlanPlace.Options: S1 — the workbench / anvil slots a repair station goes nearest to (null for any other item)
using System;
using System.Collections.Generic;
using System.IO;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIFirstRepair
{
    public const ObjectID Station = ObjectID.SalvageAndRepairStation;
    static readonly string Item = AIFirstRepairRules.Item;
    static readonly FirstRepairState St = new FirstRepairState();
    static bool? _onSaid;
    static string _offPath;

    public static bool On
    {
        get
        {
            bool on;
            try
            {
                string path = _offPath;
                if (path == null)
                {
                    string root = Application.persistentDataPath;
                    path = Path.Combine(root ?? "", "AIPlayers", AIFirstRepairRules.OffFile);
                    if (!string.IsNullOrEmpty(root)) _offPath = path;
                }
                on = !AIFileFlags.Exists(path);
            }
            catch { on = false; }
            if (_onSaid != on) { _onSaid = on; AIPlayerSpikeMod.Log($"SWITCH-FILE first repair station: {(on ? "ON (default; AIPlayers/firstrepair.off turns it off)" : "OFF (firstrepair.off)")}"); }
            return on;
        }
    }

    static void Sync() => St.Sync(AIPlayerSpikeMod.WorldId);
    static List<(int x, int y)> Bases()
    {
        var l = new List<(int x, int y)>();
        foreach (var b in AIBase.WorldBases()) l.Add((b.x, b.y));
        return l;
    }

    // Gathers first-repair-station status values from the shared RepairStationSnapshot.
    public static FirstRepairSnapshot ReportGather(World server, Entity player, string trigger, int reportId, bool goalReal, bool planActive, AIHostOrders orders, RepairStationSnapshot rs)
    {
        var empty = new FirstRepairSnapshot();
        if (!On) return empty;
        try
        {
            Sync();
            var me = AIAgent.Cur; string id = me?.Id ?? ""; float now = Time.realtimeSinceStartup;
            var f = new FirstRepairFacts { Trigger = trigger ?? "", GoalReal = goalReal, PlanActive = planActive };
            f.EverPlaced = AIPlacedObjectBook.EverPlaced(Item, out f.LedgerKnown);
            f.LineOpen = AIFacilityBook.HasLine(Item);
            f.StationInMyBag = rs != null && rs.StationInMyBag;
            f.Mats = new List<FirstRepairMat>();
            if (rs?.BuildRecipe != null && rs.BuildRecipe.Count > 0)
                foreach (var m in rs.BuildRecipe) f.Mats.Add(new FirstRepairMat { Item = m.ItemId, Need = m.Need, Bag = m.Bag, Shared = m.Shared });
            else
                foreach (var m in AIFirstRepairRules.DefaultRecipe) f.Mats.Add(m);
            if (f.LedgerKnown && f.EverPlaced)
            {
                f.BoardStationInBase = rs != null && rs.BoardStationInBase;
                f.MemoryStationInBase = rs != null && rs.MemoryStationInBase;
                f.JustPlaced = St.JustPlaced(now);
            }
            else if (f.LedgerKnown)
            {
                f.BoardStationInBase = rs != null && rs.BoardStationInBase;
                f.MemoryStationInBase = rs != null && rs.MemoryStationInBase;
                var states = new List<string>();
                if (orders != null) foreach (var o in orders.All) states.Add(o?.State);
                var g = AIGoals.Goal;
                f.HostBusy = AIFirstRepairRules.HostBusy(states, g != null && g.IsReal && GoalSource.IsHost(g.source));
                f.BaseSet = AIBase.WorldBase().set;
                f.Near = f.BaseSet && AIBasePlanPlace.InMain(AIBody.TileOf(AIBody.Pos(server, player)));
                f.OtherWaiting = St.OtherWaiting(id, now, x => { var a = AIAgent.ById(x); return a != null && AIPlayerSpikeMod.IsJoined(a); });
                Others(server, me, out f.OtherPlans, out f.StationInOtherBag);
                Chests(out f.ChestKey, out f.ChestN, out f.StationInChestAny);
                f.Resting = St.Resting(id, now);
            }
            var p = AIFirstRepairRules.Decide(f);
            St.Sent(id, reportId, now, p.Carry);
            if (St.WhyChanged(id, p.Why)) AIPlayerSpikeMod.Log($"FIRSTREPAIR {(p.Carry ? "carry" : p.Form == 'N' ? "note" : "skip")} {me?.Name} report #{reportId} {trigger}: {p.Why}");
            return new FirstRepairSnapshot { Form = p.Form, ChestKey = f.ChestKey ?? "", ChestN = f.ChestN };
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("FIRSTREPAIR: report gather failed (none)", e); return empty; }
    }

    // ④ (b) · (c): another member in the world plans (goal, or the plan's steps from the running one) or carries a repair station
    static void Others(World server, AIAgent me, out bool plans, out bool carries)
    {
        plans = carries = false;
        foreach (var a in AIAgent.All)
        {
            if (a == me || !AIPlayerSpikeMod.IsJoined(a)) continue;
            try
            {
                using (AIAgent.Enter(a))
                {
                    var g = AIGoals.Goal; var pl = AIPlanner.Cur.Plan;
                    string gd = g != null && g.IsReal ? AIGoalKinds.Of(g.kind).WireName : "";
                    if (AIFirstRepairRules.PlansStation(gd, g != null ? g.item.ToString() : "", pl.Active ? pl.Steps() : null, pl.Index)) plans = true;
                }
                var p = AIPlayerSpikeMod.ServerPlayerOf(a); var em = server.EntityManager;
                if (p != Entity.Null && em.Exists(p) && em.HasBuffer<ContainedObjectsBuffer>(p))
                {
                    var buf = em.GetBuffer<ContainedObjectsBuffer>(p, true);
                    for (int i = 0; i < buf.Length; i++) if (buf[i].objectID == Station) { carries = true; break; }
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError($"FIRSTREPAIR: {a.Name} read failed", e); }
        }
    }

    // Fc: of the board chests holding a repair station, the first whose station this member may take (고침 하-3: the share cap of that chest,
    // AIInventory.ShareTakeCap — another's share stays; AIShare.Usable says it may take some at all); any board chest holding one
    static void Chests(out string key, out int n, out bool any)
    {
        int may = 0;
        try { may = Math.Max(0, AIShare.Usable(Item).MineChestNow); } catch { }
        var l = new List<(string key, int seen, int may)>();
        foreach (var c in AIShare.Board.Chests.Values)
        {
            if (!c.Items.TryGetValue(Item, out int k) || k <= 0) continue;
            int cap = 0;
            if (may > 0) try { cap = AIInventory.ShareTakeCap(new int2(c.X, c.Y), Station, k, k); } catch { cap = 0; }
            l.Add((c.Key, k, cap));
        }
        (key, n, any) = AIFirstRepairRules.PickChest(l);
    }

    internal static bool MemoryStationInBase()
    {
        var bases = Bases();
        foreach (var s in AIMemory.AllStations())
            if (s.id == Station && !AIShare.IsBaseGone(AIPlaces.ObjectId("station", s.id.ToString(), s.tile.x, s.tile.y), s.seenUnix) && AIFirstRepairRules.NearBase(s.tile.x, s.tile.y, bases)) return true;
        return false;
    }

    internal static bool BoardStationInBase()
    {
        var bases = Bases();
        foreach (var s in AIShare.Board.Stations.Values) if (s.Kind == Item && AIFirstRepairRules.NearBase(s.X, s.Y, bases)) return true;
        return false;
    }

    // ------------------------------------------------------------------ the hooks
    public static void Answered()
    {
        try { if (!On) return; Sync(); St.Answered(AIAgent.Cur?.Id); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("FIRSTREPAIR: answered failed", e); }
    }

    public static void Lost(string memberId, int reportId)
    {
        try { if (!On) return; Sync(); St.Lost(memberId, reportId); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("FIRSTREPAIR: lost failed", e); }
    }

    // 중-A: from AIGoals.ClearGoal (every kind of goal ends there), beside AIExperience.GoalEnding
    public static void GoalEnding(AIGoal g, GoalEnd e)
    {
        try
        {
            if (!On || g == null) return;
            Sync();
            var me = AIAgent.Cur;
            string line = St.Ended(me?.Id, g.kind == GoalKind.Place && g.item == Station, e.Outcome, Time.realtimeSinceStartup);
            if (line != null) AIPlayerSpikeMod.Log($"FIRSTREPAIR {me?.Name}: {line} — {e.Why}");
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("FIRSTREPAIR: goal end failed", ex); }
    }

    // 2.4 (중-4): PlaceSkill saw this member's repair station placed at pos (before its ledger note); movedPerson — a person's station moved here with the
    // host's yes (AIBasePlan.MovedOrigin, as the confirm reads it)
    public static void Placed(float3 pos)
    {
        try
        {
            if (!On) return;
            Sync();
            var t = AIBody.TileOf(pos); var bases = Bases(); bool movedPerson = AIBasePlan.MovedOrigin(t, Station);
            bool near = AIFirstRepairRules.NearBase(t.x, t.y, bases);
            bool had = AIPlacedObjectBook.EverPlaced(Item, out bool known, false);
            St.NotePlaced(Time.realtimeSinceStartup);   // 고침 중-1: no note for a while after a placing (the board catches up)
            var (record, tell) = AIFirstRepairRules.Placed(known, near, movedPerson, had);
            string who = AIAgent.Cur?.Name ?? "";
            if (!record) { AIPlayerSpikeMod.Log($"FIRSTREPAIR {who}: placed at ({t.x},{t.y}) — {(!known ? "ledger not known (not read or broken): not recorded" : !near ? "outside every base's reach: not recorded" : "a first was there: nothing new")}"); return; }
            bool fresh = AIPlacedObjectBook.NoteFirst(Item, $"placed by {who} at ({t.x},{t.y}){(movedPerson ? " (a person's moved here: no notice)" : "")}");
            if (!tell || !fresh) return;
            var (bx, by) = Nearest(bases, t.x, t.y);
            AIBaseTidyRun.Tell(AIFirstRepairRules.Notice(AIBaseWiden.Dir(bx, by, new[] { (t.x, t.y) })));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("FIRSTREPAIR: placed failed", e); }
    }
    static (int x, int y) Nearest(List<(int x, int y)> bases, int x, int y)
    {
        (int x, int y) best = (0, 0); long bd = long.MaxValue;
        foreach (var b in bases) { long dx = x - b.x, dy = y - b.y, d = dx * dx + dy * dy; if (d < bd) { bd = d; best = b; } }
        return best;
    }

    // 2.4: a repair station a member remembers standing at (x, y) — the host's or one there before: the first in a base's reach, no notice
    public static void Seen(int x, int y)
    {
        try
        {
            if (!On || !AIFirstRepairRules.NearBase(x, y, Bases())) return;
            Sync();
            if (AIPlacedObjectBook.NoteFirst(Item, $"seen standing at ({x},{y}) (no notice)")) St.NotePlaced(Time.realtimeSinceStartup);   // 고침 중-1
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("FIRSTREPAIR: seen failed", e); }
    }

    // ------------------------------------------------------------------ the base design (1.2)
    // S2: the main base's design input gets the station to place while none was ever placed (the ledger known) — a new judgement only
    public static void PlanInput(List<(string item, int w, int h)> toPlace, string baseId)
    {
        try
        {
            if (!On || toPlace == null || baseId != AIWorldBaseSet.MainId) return;
            bool ever = AIPlacedObjectBook.EverPlaced(Item, out bool known);
            var size = AIPlaceSpot.SizeOf(Station);
            if (AIFirstRepairRules.PlanInput(toPlace, baseId, AIWorldBaseSet.MainId, true, known, ever, size.x, size.y))   // 고침 하-4: the rule in Core (FIRSTREPAIR off bytes)
                AIPlayerSpikeMod.Log($"FIRSTREPAIR base design: ToPlace {Item} {size.x}x{size.y} (none placed yet)");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("FIRSTREPAIR: base design input failed", e); }
    }

    // S1: the design's seen / placed workbench and anvil slots — for a repair station only (null: the order as before)
    public static IList<(int x, int y)> NearSlots(ObjectID item, IList<BasePlanSlot> slots)
    {
        if (item != Station || slots == null || !On) return null;
        try { var l = AIFirstRepairRules.NearSlots(slots); return l.Count > 0 ? l : null; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("FIRSTREPAIR: near slots failed", e); return null; }
    }
}
