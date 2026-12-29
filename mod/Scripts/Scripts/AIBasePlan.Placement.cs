using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBasePlan
{
    // ②단계 N5 (H16): an item's chest group (상자 분류 sets it once merged; null: by the item's name, AIBasePlanGroups.ByName)
    public static Func<ObjectID, string> ChestGroupOf;

    static void EnterPlacementSession() { }

    static void LeavePlacementSession()
    {
        _slotNow.Clear();
        _signalAt = 0;
        AIBasePlanPlace.ResetSession();
    }

    // 3판 2.5 (J7 · S8): a base item's row kind — a chest → chest; a cooking pot (AICook.IsPotItem) → cook; a process station
    // (AISmelt.IsProcessStation) → smelt; a name with WorkBench · Anvil · Repair → make; any other station → station (the vision sim's
    // RowKindOf; no server: by name, AIBasePlanRules.RowKindByName). The place hook's slot order (Pick's Pref), the rows' ToPlace marks
    // (BasePlanAsk.RowKindOf) and the [사실] 시설 수요 line all read this one.
    public static string RowKindOf(string item, World server = null)
    {
        if (string.IsNullOrEmpty(item)) return "station";
        try
        {
            server = server ?? _liveServer ?? _readServer ?? _slotMatchCache.World;
            if (server != null && server.IsCreated && Enum.TryParse(item, out ObjectID id) && id != ObjectID.None)
            {
                bool isChest = AIBase.IsChestItem(server, id);
                bool isPot = AICook.IsPotItem(server, id);
                bool isPowerSource = AIPlaceGoal.IsPowerSourceFacility(server, id);
                bool isProcess = AISmelt.IsProcessStation(server, id);
                bool reqElec = AIPlaceGoal.RequiresElectricity(server, id);
                bool isMakeByName = AIBasePlanRules.RowKindByName(item) == "make";
                return AIFacilityRules.RowKindFor(isChest, isPot, isPowerSource, isProcess, reqElec, isMakeByName);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"baseplan: {item} row kind read failed (by name)", e); }
        return AIBasePlanRules.RowKindByName(item);
    }

    // review-B 확인1 · 3판 2.5: the use the place hook orders the slots by — a station: its row kind (the row's tiles of that kind first);
    // a chest: none (a chest row's tiles have no use)
    public static string PlaceUse(World server, Entity player, ObjectID item)
    {
        try { return AIBase.IsChestItem(server, item) ? null : RowKindOf(item.ToString(), server); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: place use read failed (none)", e); return null; }
    }

    // ------------------------------------------------------------------ B9 placing (AIBasePlanPlace reads the design through these)

    static int _waitTicks;
    /// <summary>B9 (design 6.1 '정체 시계', H1): base_plan designs accepted and slots made free — the ① rules' BaseWaitTicks (a rise is progress).</summary>
    public static int WaitTicks => _waitTicks;

    /// <summary>
    /// B9 (2.3): the slots of the main base's design of the base point now — null: off, not read, no design, or one of another point
    /// (꼭 5: its slots place nothing at the new base). pending: a base_plan judgement of the main base queued or going (4.1) — not a
    /// failed one resting while claude is down (review-b9 꼭 4: brain.FirstComing; L25 '첫 설계 전이면 지금 동작').
    /// </summary>

    public static List<BasePlanSlot> PlanSlots(out bool pending) => PlanSlots(out pending, out _);
    /// <summary>3판 2.4-1 (N3): pending — the first design on its way (brain.FirstComing: base_area's judgement or S4's file still to come
    /// included); judge — the judgement the design is of (a turn 2 keeps the holds, 2.2-8).</summary>
    public static List<BasePlanSlot> PlanSlots(out bool pending, out int judge)
    {
        pending = false; judge = 0;
        if (!On || !CurrentWorldLoaded) return null;
        var l = LookNow();
        var rec = _set.Find(l.BaseId);
        pending = _brain.FirstComing(rec, l, AIBaseArea.On && !AIBaseArea.Loaded);
        if (rec == null || !rec.AtPoint(l.X, l.Y)) return null;
        judge = rec.JudgeId;
        return rec.Slots;
    }

    /// <summary>3판 N6b: the first design's wait key — the world, the base point, the design generation (base_plan's, bumped by a move).</summary>
    public static string FirstWaitKey()
    {
        var l = LookNow();
        return $"{_world}|{l.X},{l.Y}|{(_brain != null ? _brain.Flow.Gen(AIBasePlanFlow.BasePlan.Name, l.BaseId) : 0)}";
    }

    /// <summary>B9 (사용자 결정 1): the slot key's placing stops now — stuck, or claude down (brain.Hold: its notice once) — with the step's blocked words.</summary>
    static BasePlanRecord BuildLayout() => On && CurrentWorldLoaded ? MoveRecord() : null;
    internal static bool HasBuildLayout => BuildLayout() != null;
    static int _wallReadFrame = -1;
    static readonly Dictionary<Entity, (World world, BasePlanRecord layout, BaseWallAccess access)> _wallReads =
        new Dictionary<Entity, (World world, BasePlanRecord layout, BaseWallAccess access)>();

    internal static BaseWallAccess WallAccess(World server, Entity player, AITileReader tr, HashSet<int2> occupied = null, bool fresh = false)
    {
        var layout = BuildLayout();
        int frame = Time.frameCount;
        if (_wallReadFrame != frame) { _wallReadFrame = frame; _wallReads.Clear(); }
        if (!fresh && _wallReads.TryGetValue(player, out var cached) && cached.world == server && cached.layout == layout) return cached.access;
        var access = ReadWallAccess(server, player, tr, layout, occupied);
        if (!fresh) _wallReads[player] = (server, layout, access);
        return access;
    }

    static BaseWallAccess ReadWallAccess(World server, Entity player, AITileReader tr, BasePlanRecord layout, HashSet<int2> occupied)
    {
        var doors = layout == null ? null : new HashSet<(int, int)>(AIBaseWiden.WaitTiles(layout));
        bool Reserved(int x, int y) => AIFarm.IsPlot(new int2(x, y))
            || AIEdge.ReservesWallTile(new int2(x, y))
            || (doors != null && doors.Contains((x, y)));
        if (layout == null) return new BaseWallAccess(null, null, null, null, Reserved);
        var inside = WidenBaseNow();
        var live = AIBaseWidenSteps.Objs(server, player);
        if (occupied == null)
        {
            try { occupied = AIObjects.PassOccupiedInView(server, player); }
            catch { occupied = new HashSet<int2>(); }
        }
        bool Walk(int x, int y)
        {
            var t = new int2(x, y);
            if (!tr.Loaded(t, out _)) return false;
            if (live.Doors.Contains((x, y))) return true;   // a door, whoever hung it, is walked through (the walk sees a host door at it and passes)
            if (AIPlaceGrid.SpawnPad(x, y)) return true;
            tr.Read(t, out var cell);
            return cell.Walkable && !cell.HasFence && !AIFarm.IsWater(tr, t) && !occupied.Contains(t) && !live.WalkBlockedObjs.Contains((x, y));
        }
        bool Stand(int x, int y) => !AIPlaceGrid.SpawnPad(x, y) && !live.Doors.Contains((x, y));
        return new BaseWallAccess(layout, (x, y) => inside.Contains((x, y)), Walk, Stand, Reserved);
    }

    internal sealed class BoundaryStatus
    {
        public readonly HashSet<int2> Targets = new HashSet<int2>();
        public readonly HashSet<int2> SealTargets = new HashSet<int2>();
        public readonly Dictionary<int2, string> LeftOpen = new Dictionary<int2, string>();
        public bool HasPlan, Widening;
        public int Unseen, UncountedSeals, LastSealWalls;
        public string LastSealId;
        public bool Complete => (HasPlan || LastSealId != null) && Targets.Count == 0 && Unseen == 0 && !Widening;

        static List<int2> Sample(IEnumerable<int2> tiles)
        {
            var ordered = new List<int2>(tiles);
            ordered.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
            return ordered.GetRange(0, Math.Min(4, ordered.Count));
        }

        static string Coordinates(HashSet<int2> tiles)
        {
            if (tiles.Count == 0) return "";
            return " (" + string.Join(" ", Sample(tiles).ConvertAll(t => $"({t.x},{t.y})")) + (tiles.Count > 4 ? " …)" : ")");
        }

        public string Describe()
        {
            string text = HasPlan ? $"둘레 막을 틈 {Targets.Count}칸{Coordinates(Targets)}, 확인 전 {Unseen}칸" : "본 기지 둘레 계획 없음";
            if (Widening) text += $", 넓히기 봉쇄 대상 {SealTargets.Count}칸{Coordinates(SealTargets)}" + (UncountedSeals > 0 ? $"(계산 전 일감 {UncountedSeals}개)" : "");
            if (LastSealId != null) text += $", 최근 넓히기 봉쇄 {LastSealId} 완료" + (LastSealWalls > 0 ? $"({LastSealWalls}칸 막음)" : "");
            if (LeftOpen.Count == 0) return text;
            var shown = Sample(LeftOpen.Keys).ConvertAll(t => $"({t.x},{t.y}) {LeftOpen[t]}");
            return text + $", 열린 채 둔 곳 {LeftOpen.Count}칸 (" + string.Join(", ", shown) + (LeftOpen.Count > shown.Count ? ", …)" : ")");
        }
    }

    internal static BoundaryStatus WallBoundary(World server, Entity player)
    {
        var layout = BuildLayout();
        if (layout == null) return null;
        var result = new BoundaryStatus { HasPlan = AIEdge.HasBoundaryAt(new int2(layout.BaseX, layout.BaseY)) };
        var active = new HashSet<(int, int)>();
        foreach (var d in layout.Digs)
        {
            if (!d.Open) continue;
            result.Widening = true;
            if (d.Phase == AIBaseWiden.PhSeal && AIBaseWidenSteps.LastSeal(d) is SealPlan seal)
                foreach (var t in seal.Targets()) result.SealTargets.Add(new int2(t.x, t.y));
            else if (d.Phase == AIBaseWiden.PhSeal || d.Phase == AIBaseWiden.PhDig) result.UncountedSeals++;
            if (Widen.LastR.TryGetValue(d.Id, out var r)) active.UnionWith(r);
            foreach (var l in d.LeftOpen) result.LeftOpen[new int2(l.X, l.Y)] = l.Why;
        }
        // Retain the last finished seal's declared openings for the report after its job advances.
        var last = layout.Digs.FindLast(d => !d.Open && (d.DoorsJudged || d.Dug.Count > 0));
        if (last != null)
        {
            if (last.State == BasePlanDig.Done && last.DoorsJudged && !last.Broken)
            {
                result.LastSealId = last.Id;
                result.LastSealWalls = Widen.SealWallCount(last.Id);
            }
            foreach (var l in last.LeftOpen)
            {
                var t = new int2(l.X, l.Y);
                if (!result.LeftOpen.ContainsKey(t)) result.LeftOpen.Add(t, l.Why);
            }
        }
        if (!result.HasPlan && result.LeftOpen.Count == 0) return result;
        var tr = new AITileReader(server);
        var objects = AIBaseWidenSteps.Objs(server, player);
        var me = AIBody.Pos(server, player);
        foreach (var t in new List<int2>(result.LeftOpen.Keys))
        {
            if (!AIWorldFacts.IsKnown(me, t)) continue;
            var cell = AIBaseWidenSteps.Cell(tr, objects, t.x, t.y);
            if (cell.Code != '?' && cell.Code != '\0' && (!AIBaseWiden.SealOpen(cell) || cell.Code == 'D')) result.LeftOpen.Remove(t);
        }
        if (!result.HasPlan) return result;
        var access = WallAccess(server, player, tr);
        var seen = new HashSet<int2>();
        foreach (var t in AIEdge.PlannedGapTiles())
        {
            if (!seen.Add(t)) continue;
            if (!AIWorldFacts.IsKnown(me, t)) { result.Unseen++; continue; }
            var cell = AIBaseWidenSteps.Cell(tr, objects, t.x, t.y);
            if (cell.Code == '\0' || cell.Code == '?') { result.Unseen++; continue; }
            if (!AIBaseWiden.SealOpen(cell) || cell.Code == 'D') { result.LeftOpen.Remove(t); continue; }
            if (AIEdge.ReservesWallTile(t)) { result.LeftOpen[t] = "문 자리"; continue; }
            if (access.Blocks(t.x, t.y)) { result.LeftOpen[t] = AIBaseWiden.KeepOpenWhy; continue; }
            if (active.Contains((t.x, t.y))) continue;
            result.LeftOpen.Remove(t);
            result.Targets.Add(t);
        }
        return result;
    }

    public static bool PlaceStops(string key, string item, out string why)
    {
        why = "";
        if (!On || _brain == null || _set == null) return false;
        var l = LookNow();
        var h = _brain.Hold(_set.Find(l.BaseId), l, key, item);
        why = h.Why ?? "";
        return h.Stop;
    }

    public static PlanNoSlotState NoSlotStatus(out int waitMin)
    {
        if (!On || _brain == null || _set == null) { waitMin = 0; return PlanNoSlotState.NotRequested; }
        return _brain.NoSlotStatus(LookNow().BaseId, NowMs, out waitMin);
    }

    /// <summary>
    /// review-b9 꼭 1 (HEAD, H6): the S-slot of key — stands (no free slot of that size in the design now) or not (one again) — written in
    /// the record so brain.Stopped sees it; the record saved when it changed. 기지 넓히기 W3 (B13, 4.3): the key as the hook saw it is kept
    /// for the 60 s count, and a key that newly stands is counted at once (its P3); digging — its slot is on tiles a dig job still digs:
    /// nothing changes (the widening is on its way: no new P3, the signal waiting on that job is kept).
    /// </summary>
    public static void NoteSlot(string key, bool stands, bool digging = false)
    {
        if (!On || _brain == null || _set == null || digging) return;
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        if (_brain.NoteSlot(rec, l, key, stands, UnixSec)) Save(null);
        bool had = _slotNow.TryGetValue(key ?? "", out bool was);
        if (string.IsNullOrEmpty(key)) return;
        _slotNow[key] = stands;
        if (stands && (!had || !was)) SignalLook(null, rec, l, key);   // S-slot: at once
    }

    // ------------------------------------------------------------------ 기지 넓히기 W3 (B13, plan 1.2 · 4.1 W3): the widen signals counted

    const float SignalSec = 60f;
    static float _signalAt;
    // the S-slot keys as the placing hook last saw them: true stands (no free slot of the size), false gone (one again, or busy)
    static readonly Dictionary<string, bool> _slotNow = new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>
    /// 4.3 (B13): the signals of the base counted — every 60 s (the frame) the S-slot keys the hook saw and S-farm, at once (NoteSlot) one
    /// S-slot key alone. brain.Signals decides (P3, tries, stuck, the notice); a key gone is said once and forgotten. S-farm only while a farm
    /// worker waits on the widening (N3: no worker, no count) and its room is known (the farm plan's facts read with the first member).
    /// </summary>
    static void SignalLook(World server, BasePlanRecord rec, BasePlanLook l, string only)
    {
        if (rec == null || l == null || _brain == null) return;
        // R 꼭2 (review-1): the 60 s count keeps a standing S-slot key only while a member in the world still waits on it (its placing hook
        // answered 'wait' for a judgement in the last 10 s: AIBasePlanPlace.WaitKey) — a member waiting for its planned slot to be
        // dug still needs a worker, but no second P3. The record's signal and its tries stay as they are.
        // 3판 N5: a key a no-slot deferral keeps — counted with its standing worked out again from the record now (the hook that deferred
        // it does not look again), so a slot made by the widening ends it and no try is counted for nothing
        var deferKeys = AIBasePlanPlace.DeferKeys();
        foreach (var k in deferKeys)
        {
            if (only != null && k != only || SlotWaitedByHook(k)) continue;
            var st = PlanDefers.Stands(rec.Slots, k, DigTodo());
            if (st != null) _slotNow[k] = st.Value;
        }
        if (only == null) foreach (var k in AIBaseWiden.Unwaited(_slotNow, key => SlotWaited(key) || deferKeys.Contains(key))) Log($"signal {k}: no member waits on it now — out of the count");
        var now = new List<SignalNow>();
        foreach (var kv in _slotNow) if (only == null || kv.Key == only) now.Add(new SignalNow { Key = kv.Key, Stands = kv.Value, Worker = true });
        if (only == null && rec.Signals.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var n in now) seen.Add(n.Key);
            now.AddRange(AIBasePlanFlow.ResolvedSlotSignals(rec, seen));
        }
        if ((only == null || only == SignalNow.FarmKey) && server != null) { var f = FarmSignal(server, rec); if (f != null) now.Add(f); }
        if (now.Count == 0) return;
        var called = _brain.Signals(rec, l, now, NowMs, UnixSec);
        foreach (var n in now) if (!n.Stands && n.Key != SignalNow.FarmKey) _slotNow.Remove(n.Key);
        if (called.Count > 0) Log($"P3 started for {string.Join(", ", called)}");
        if (rec.AtPoint(l.X, l.Y)) Save(null);   // the counts, tries, stuck and waits are the record's
    }

    // R 꼭2: a member in the world waits on the S-slot key now (its hook's wait, 3판: or a no-slot deferral)
    static bool SlotWaited(string key) => SlotWaitedByHook(key);
    static bool SlotWaitedByHook(string key)
    {
        foreach (var a in AIAgent.All) if (AIPlayerSpikeMod.IsJoined(a) && AIBasePlanPlace.WaitKey(a.Name, judgementOnly: true) == key) return true;
        return false;
    }

    // S-farm (4.3, 고침 3 N3): the plan's total over the farm room (known tiles only, 6A.8) — counted only with a farm worker waiting (its
    // goal had no tile left to till in the last 15 s) and the room known; else not counted (its two-in-a-row is kept)
    static SignalNow FarmSignal(World server, BasePlanRecord rec)
    {
        if (rec?.Farm == null || !rec.Zones.Exists(z => z.Kind == "farm")) return null;
        if (rec.FarmExpandBlock?.Blocked == true) return null;
        var expand = rec.Farm.Expand;
        bool checkUrgent = expand != null && !expand.Asked;
        bool checkExpandDone = expand != null && expand.Asked && rec.Signal(SignalNow.FarmKey) != null;
        if (checkUrgent || checkExpandDone)
        {
            var player = AIBaseArea.ReadPlayer(server, out _);
            if (player != Entity.Null)
            {
                try
                {
                    FarmPlanInput facts; FarmFit fit;
                    using (AIFrameProf.S("baseplan.farm")) facts = FarmFacts(server, player, rec, out fit);
                    if (facts != null && fit != null && fit.ZoneKnown)
                    {
                        if (checkExpandDone && facts.FarmRoom >= expand.NeedTiles)
                            return new SignalNow { Key = SignalNow.FarmKey, Stands = false, Worker = true };
                        if (checkUrgent && expand.NeedTiles > facts.FarmRoom)
                        {
                            return new SignalNow
                            {
                                Key = SignalNow.FarmKey,
                                Stands = true,
                                Short = expand.NeedTiles - facts.FarmRoom,
                                Worker = true,
                                Urgent = true,
                            };
                        }
                    }
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: farm expand signal read failed (not counted)", e); return null; }
            }
        }
        if (rec.Farm.Total <= 0) return null;
        AIAgent who = null; bool waiting = false;
        foreach (var a in AIAgent.All) if (AIPlayerSpikeMod.IsJoined(a)) { if (who == null) who = a; if (FarmWaiting(a.Name)) waiting = true; }
        if (who == null || !waiting) return null;
        try
        {
            FarmPlanInput facts; FarmFit fit;
            using (AIFrameProf.S("baseplan.farm")) facts = FarmFacts(server, AIPlayerSpikeMod.ServerPlayerOf(who), rec, out fit);
            if (facts == null || fit == null || !fit.ZoneKnown) { Log("signal farm: the farm room not known now — not counted"); return null; }
            return SignalNow.Farm(rec.Farm.Total, facts.FarmRoom, true);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: farm signal read failed (not counted)", e); return null; }
    }

    /// <summary>B9 (H6): the slot keys whose placing stops now — the report's can_do.place leaves their items out (brain.Stopped).</summary>
    public static List<string> StoppedKeys()
    {
        if (!On || _brain == null || _set == null) return new List<string>();
        var l = LookNow();
        return _brain.Stopped(_set.Find(l.BaseId), l);
    }

    /// <summary>B9: a slot's state changed (placed · blocked · bad — seen at the slot): one log line, the record saved; freed: a tick (H1).</summary>
    public static void SlotChanged(string what, bool freed = false)
    {
        Log("slot " + what);
        if (freed) { _waitTicks++; AIBasePlanPlace.SlotFreed(); }   // 3판 2.4-4: a deferral with a slot now ends
        if (_set != null) Save(null);
    }

    /// <summary>The design slot at (x, y) of a base facility gone from there: kept free for that item alone (named), or no longer (AIBasePlanSlots.FacilitySlot).</summary>
    internal static void FacilitySlot(string item, int x, int y, bool named)
    {
        var s = AIBasePlanSlots.FacilitySlot(PlanSlots(out _, out _), item, x, y, named);
        if (s != null) SlotChanged($"{s.Id} ({s.X},{s.Y}) free, {(named ? "kept for " + item : $"no longer kept for {item}")}", freed: true);
    }

    /// <summary>B9 (2.3 InMainBase): S4's Covers at a tile (inside, edge or moat) — null with basearea off or no range (the radius alone).</summary>
    public static bool? Covers(int x, int y) => AIBaseArea.On ? AIBaseArea.Covers(Main, x, y) : null;
}
