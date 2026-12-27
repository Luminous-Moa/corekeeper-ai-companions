// AIBaseTidyRun — 기지 설계 ②단계 N8 · N9 (design 8장의 게임 AIBasePlanMove.cs: 이 이름은 Core AIBasePlanMove와 겹치고 MoveRun 낱말은 이동 규칙 시험이 막아 기지 정리 Tidy로) (설계 2026-11-16-기지설계-2단계 design.md 4.1 · 4.3~4.6, 6장 N8 · N9): the game side of moving
// an object of the base design — the worker taken at its step boundary (Q1 (가): '바로 끼워 넣기'), the skill that strikes it, carries it
// and places it on its target (PickupSkill and PlaceSkill wrapped, never changed), the character saved right after the bag +1 and after
// the placing (only in the carrier's own tick, 고침 2 확인5), the neighbours' hp watched (H28 kept), the search when it is not in the bag
// (4.6), and a move going on taken up again after a restart (the file says where it is). The rules are Core's (AIBasePlanMove).
//   Owns(server, player, now)   AIBrain.Tick, AFTER the brain's self-defence, down, emergency, goal end and combat script lines (review-D
//                               꼭1: a fight, a down or an emergency comes first — the move skill lets go with its state kept and is taken
//                               up again after; nothing repeats while down: the brain returns before this line). What to do is Core's
//                               AIBasePlanMove.Tidy (one look a second for each member, 꼭4). The waits are seen before a claim (꼭2 · 확인4:
//                               the bag, the inside, the host using it (its window open on it), another member using it) and tried again 3 times, the gap

//                               growing, then paused (cancelled 30 min later)
//   BaseMoveSkill               check (the recheck's five, a stand) → walk to the stand (확인9) → before every swing the gate (꼭5: the item,
//                               the inside empty, the host not there; phase break written then, 확인2) → strike (PickupSkill, to: null) →
//                               carry → place (PlaceSkill on the target's anchor) → done. Every tick reads the record first (꼭3): the move
//                               ended before a strike → stop; turned to restore (the switch off, a cancel, the base moved, /ai stop) → put
//                               back on its own tile, never on the target. Not in the bag → search (the ground, a member's bag, a chest
//                               that gained it: 확인1)
//   HostStop                    AIBody's '/ai stop' (꼭3): this member's move — not struck: let go; struck or carried: put back
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIBaseTidyRun
{
    // review-D 꼭4: each member's own look clock (one shared clock let the first member in the world's order use every look)
    static readonly Dictionary<string, float> _nextLook = new Dictionary<string, float>(StringComparer.Ordinal);

    static readonly BasePlanTakeTracker _takeTracker = new BasePlanTakeTracker();

    static string Me => AIAgent.Cur?.Name ?? "";

    static BasePlanTakeStatus TakeStatusOf(object handle)
    {
        var s = handle as AISkill;
        if (s == null) return BasePlanTakeStatus.Cancelled;
        return s.Status == SkillStatus.Running ? BasePlanTakeStatus.Running
            : s.Status == SkillStatus.Done ? BasePlanTakeStatus.Done
            : s.Status == SkillStatus.Failed ? BasePlanTakeStatus.Failed
            : BasePlanTakeStatus.Cancelled;
    }
    static string TakeReasonOf(object handle) => (handle as AISkill)?.Reason ?? "";
    static string TakeKey(BasePlanRecord rec, BasePlanMove m) => BasePlanTakeTracker.TakeKey(AIPlayerSpikeMod.WorldId, rec, m);
    static void SettleTakeRun(BasePlanTakeRun tr, long unix)
        => _takeTracker.SettleTakeRun(tr, AIPlayerSpikeMod.WorldId, TakeStatusOf(tr?.Handle), TakeReasonOf(tr?.Handle), unix, AIPlayerSpikeMod.Log);
    static bool AnyTakeRunning(BasePlanRecord rec, long unix)
        => _takeTracker.AnyTakeRunning(Me, AIPlayerSpikeMod.WorldId, rec, rec != null && AIBasePlan.MoveRecord() == rec,
            AIBasePlan.On, AIBasePlan.MoveOn, unix, Joined, TakeStatusOf, TakeReasonOf, AIPlayerSpikeMod.Log);
    static bool CanTakeChest(World server, Entity player, BasePlanRecord rec, BasePlanMove m, bool danger, BasePlanTakeRun takeRun, long unix)
    {
        if (AIBrain.RealGoalChoiceBusy) return false;
        if (danger || takeRun.HostStopRev == AIGoals.GoalRevision) return false;
        if (!AIBasePlanPlace.InMain(AIBody.TileOf(AIBody.Pos(server, player)))) return false;
        if (!Enum.TryParse(m.Item, out ObjectID item) || !AIBody.BagHasRoomFor(server, player, item)) return false;
        if (_takeTracker.IsBackedOff(TakeKey(rec, m), unix)) return false;
        return true;
    }

    /// <summary>AIBrain.Tick, after the self-defence · down · emergency · goal end · combat script lines: true — this member's move or chest-take skill runs
    /// (or was started now); the brain waits this frame. In a fight, down, or danger the skill lets go and returns false.</summary>
    public static bool Owns(World server, Entity player, float now)
    {
        try
        {
            AIBaseTidyWatch.SaveHanded(server, player, Me);   // a move handed to this member since: saved in its own tick
            var cur = AIBody.Current;
            bool running = cur != null && cur.Status == SkillStatus.Running, mine = running && cur is BaseMoveSkill;
            var rec = AIBasePlan.MoveRecordAny();   // review-D 확인7: read once a frame (AIBasePlan caches it)
            long unix = AIBasePlan.Unix;
            var takeRun = _takeTracker.TakeOf(Me);
            bool myTake = running && takeRun.Handle != null && ReferenceEquals(cur, takeRun.Handle);
            if (takeRun.Handle != null && !myTake) SettleTakeRun(takeRun, unix);
            if (myTake)
            {
                bool valid = BasePlanTakeTracker.SameScopeAndMoveValid(AIPlayerSpikeMod.WorldId, rec,
                    rec != null && AIBasePlan.MoveRecord() == rec, AIBasePlan.On, AIBasePlan.MoveOn, takeRun, Me);
                if (!valid)
                {
                    AIPlayerSpikeMod.Log($"BASEPLAN take stopped {takeRun.MoveId} {Me}: move or scope changed");
                    BasePlanTakeTracker.ClearTakeRun(takeRun);
                    AIBody.Stop(server, player, now, "기지 설계 상자 꺼내기 중단(대상·범위 변경)");
                    return false;
                }
            }
            if (!mine && !myTake && (rec == null || !rec.Moves.Exists(m => !m.Ended))) return false;
            bool danger = Danger(server, player, now);
            var em = server.EntityManager;
            int hp = em.Exists(player) && em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : 1;
            var k = new TidyLook
            {
                Me = Me, On = AIBasePlan.On, MoveOn = AIBasePlan.MoveOn, Here = rec != null && AIBasePlan.MoveRecord() == rec,
                Combat = AIBrain.InCombatNow || AIBrain.CombatModeOn, Down = hp <= 0, Running = running, RunningMine = mine, RunningTake = myTake,
                AnyTakeRunning = AnyTakeRunning(rec, unix), Now = now, Unix = unix,
                Nearest = m => Nearest(server, player, m), Joined = n => Joined(n), Danger = danger,
                InBag = m => Enum.TryParse(m.Item, out ObjectID id) && AIBody.InventoryCounts(server, player).TryGetValue(id, out int n) && n > m.Bag0,
                OnTile = m => Sight(server, rec, m).ItemThere == m.Item,
                CanTakeChest = m => CanTakeChest(server, player, rec, m, danger, takeRun, unix),
            };
            var (act, mv) = AIBasePlanMove.Tidy(rec, k, _nextLook);
            switch (act)
            {
                case AIBasePlanMove.TidyAct.Hold:
                    if (myTake && now - takeRun.StartAt > BasePlanTakeTracker.TakeLimitSeconds)
                    {
                        if (!takeRun.StopSent)
                        {
                            takeRun.StopSent = true;
                            _takeTracker.RecordFail(takeRun.MoveKey, unix);
                            AIPlayerSpikeMod.Log($"BASEPLAN take timeout {takeRun.MoveId} {Me}: over {BasePlanTakeTracker.TakeLimitSeconds:F0}s");
                            AIBody.Stop(server, player, now, $"기지 설계 상자 꺼내기 {BasePlanTakeTracker.TakeLimitSeconds:F0}초 넘음");
                        }
                        if (ReferenceEquals(AIBody.Current, takeRun.Handle) && TakeStatusOf(takeRun.Handle) == BasePlanTakeStatus.Running) return true;
                        BasePlanTakeTracker.ClearTakeRun(takeRun);
                        return false;
                    }
                    return true;
                case AIBasePlanMove.TidyAct.Pause:
                    // review-CD2 꼭3 (b): carrying it — put it down first (its own tile, else the nearest free base tile), then the fight
                    if (!k.Down && cur is BaseMoveSkill bs && bs.Shelter(server, player, now)) return true;
                    if (myTake)
                    {
                        AIPlayerSpikeMod.Log($"BASEPLAN take let go ({(k.Down ? "down" : k.Combat ? "combat" : "danger")}) {Me}");
                        BasePlanTakeTracker.ClearTakeRun(takeRun);
                        AIBody.Stop(server, player, now, "기지 설계 상자 꺼내기 잠시 멈춤(" + (k.Down ? "쓰러짐" : k.Combat ? "전투" : "위험") + ")");
                        return false;
                    }
                    AIPlayerSpikeMod.Log($"BASEPLAN move skill let go ({(k.Down ? "down" : "combat")}) {Me} — taken up again after");
                    AIBody.Stop(server, player, now, "기지 정리 잠시 멈춤(" + (k.Down ? "쓰러짐" : k.Combat ? "전투" : "위험") + ") — 끝나면 이어 감");
                    return false;
                case AIBasePlanMove.TidyAct.Free:
                    AIBasePlanMove.Unclaim(mv, true);   // TPC R2 B7ⓐ: given back only when not struck or still on its tile (Tidy saw it)
                    AIBasePlan.MoveChanged($"BASEPLAN move {mv.Id} given back: its worker left the world (another member may take it)");
                    return false;
                case AIBasePlanMove.TidyAct.Resume:
                    return StartSkill(server, player, mv, now, "resume");
                case AIBasePlanMove.TidyAct.Claim:
                {
                    // review-D 꼭2 · 확인4: the waits seen before the claim (no skill started, so no skill end said every second)
                    var sight = Sight(server, rec, mv);
                    // TPC R2 B4: another item (or none) on the tile fails at once — before any wait
                    if (HostUsing(mv) && !AIBasePlanMove.HostUsingNow(mv, true, unix) && AIBaseWidenSteps.SayOnce("movehost|" + mv.Id)) { AIBasePlan.MoveChanged($"BASEPLAN move {mv.Id}: the host has used it {(unix - mv.HostWait) / 60} min — moved anyway (A8)"); Tell($"{AIBasePlanAsk.NameOf(mv.Item)}을(를) 30분째 쓰고 있어서 그대로 옮길게요."); }
                    var (changed, wait) = AIBasePlanMove.ClaimWhy(mv, BagRoom(server, player), sight, AIBasePlanMove.HostUsingNow(mv, HostUsing(mv), unix), UsedBy(mv));   // 기지 넓히기 1차 X5 (3.10 A8): 30 min, then on
                    // not on its tile: who picked it up, a chest, the host, a drop round it, or a seek (no 'I'll move it' line, no wait)
                    if (changed) return AIBaseTidyWatch.Settle(server, rec, mv, sight, Me, unix) == AIBaseTidyWatch.Settled.Seek && StartSkill(server, player, mv, now, "seek");
                    if (wait != "") { Retried(rec, mv, "wait " + wait, unix); return false; }
                    string why = AIBasePlanMove.Claim(mv, Me, unix);
                    if (why != "") { AIBasePlan.MoveChanged($"BASEPLAN move {mv.Id} not claimed: {why}"); return false; }
                    AIBasePlan.MoveChanged($"BASEPLAN move {mv.Id} claim {Me}");
                    // 3.2 (review-D 확인4): an AI's object moved — one line told (the first try only); a person's was asked
                    if (mv.Owner == BasePlanMove.OwnerAi && mv.Tries == 1) Tell($"{AIBasePlanAsk.NameWith(mv.Item, "를")} 기지 설계 자리로 옮길게요.");
                    return StartSkill(server, player, mv, now, "claim");
                }
                case AIBasePlanMove.TidyAct.TakeChest:
                    return StartTakeChest(server, player, rec, mv, now, unix, takeRun);
                default: return false;
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: move hook failed (the brain goes on)", e); return false; }
    }

    /// <summary>review-D 꼭2: a wait or a failure — tried again (3, the gap growing), then paused / held. The log line on each change; the
    /// host told once (paused, or a carried object that cannot be put down).</summary>
    internal static AIBasePlanMove.RetryOut Retried(BasePlanRecord rec, BasePlanMove m, string why, long unix)
    {
        var o = AIBasePlanMove.RetryAfter(rec, m, why, unix);
        AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} {why} → {o} (try {m.Retry}/{AIBasePlanMove.MaxRetries}{(m.NextTry > 0 ? $", next in {m.NextTry - unix}s" : "")})");
        if (o == AIBasePlanMove.RetryOut.Paused) Tell($"{AIBasePlanAsk.NameOf(m.Item)} 옮기기를 잠시 쉬어요({why.Replace("wait ", "")}) — 30분 뒤에도 안 되면 그만둘게요.");
        if (o == AIBasePlanMove.RetryOut.Held) Tell($"옮기던 {AIBasePlanAsk.NameWith(m.Item, "를")} 놓지 못했어요 — 들고 있다가 30분마다 다시 놓아 볼게요.");
        return o;
    }

    /// <summary>review-D 꼭3: '/ai stop' (AIBody, this member's scope) — its move not struck is let go; one struck or carried is put back on its
    /// own tile (the skill takes it up at the next step boundary to do that).</summary>
    public static void HostStop()
    {
        try
        {
            var rec = AIBasePlan.MoveRecordAny(); if (rec == null) return;
            string me = Me;
            // every move of this member going on (it may carry several handed over)
            foreach (var m in rec.Moves.FindAll(x => AIBasePlanMove.Going(x) && (x.Carrier == me || x.Carrier == "" && x.Worker == me)))
                if (AIBasePlanMove.HostStop(rec, m, AIBasePlan.Unix))
                    AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} stopped by the host (/ai stop) → {(m.Phase == "restore" ? "put back on its tile" : m.State)}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: move stop failed", e); }
    }

    /// <summary>Stops this member's chest-take skill on /ai stop without backoff and blocks new takes until the goal revision changes.</summary>
    public static void TakeHostStop()
    {
        try
        {
            var run = _takeTracker.TakeOf(Me);
            run.HostStopRev = AIGoals.GoalRevision;
            if (run.Handle != null) AIPlayerSpikeMod.Log($"BASEPLAN take host stop {run.MoveId} {Me}: let go without backoff");
            BasePlanTakeTracker.ClearTakeRun(run);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: take stop failed", e); }
    }

    // review-CD2 꼭3 (a) · 확인6: an enemy within 8 tiles, hit in the last 10 s, or health under half — no new move, a running one put down
    // first (read twice a second for each member; the observation only then)
    static readonly Dictionary<string, (float at, bool danger, int hp, float hitAt)> _danger = new Dictionary<string, (float at, bool danger, int hp, float hitAt)>(StringComparer.Ordinal);
    const float DangerEvery = 0.5f, EnemyNearTiles = 8f, HitSeconds = 10f;
    internal static bool Danger(World server, Entity player, float now)
    {
        string me = Me;
        _danger.TryGetValue(me, out var d);
        if (d.at > 0 && now - d.at < DangerEvery) return d.danger;
        try
        {
            var em = server.EntityManager;
            if (!em.Exists(player) || !em.HasComponent<HealthCD>(player)) return false;
            var h = em.GetComponentData<HealthCD>(player);
            float hitAt = d.hitAt; if (d.at > 0 && h.health < d.hp) hitAt = now;
            bool near = false;
            var o = AIObservation.Take(server, player, false);
            foreach (var e in o.enemies) if (e.dist <= EnemyNearTiles && e.health > 0) { near = true; break; }
            bool hot = AIBrain.HasActiveDangerAtLive(server, player, o.pos.x, o.pos.z, now);
            bool danger = near || hot || hitAt > 0 && now - hitAt < HitSeconds || h.maxHealth > 0 && h.health * 2 < h.maxHealth;
            _danger[me] = (now, danger, h.health, hitAt);
            return danger;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: danger read failed (none)", e); return false; }
    }

    static bool StartSkill(World server, Entity player, BasePlanMove m, float now, string why)
    {
        var c = new AICandidate { kind = "basemove", key = "basemove:" + m.Id, tile = new int2(m.EntX, m.EntY) };
        var s = AIActions.Make(c);
        if (s == null) return false;
        AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} skill start ({why}) {Me}");
        AIBody.StartSkill(server, player, s, now);
        return AIBody.Current == s && s.Status == SkillStatus.Running;
    }

    static bool StartTakeChest(World server, Entity player, BasePlanRecord rec, BasePlanMove mv, float now, long unix, BasePlanTakeRun takeRun)
    {
        if (rec == null || mv == null || !AIBasePlanMove.ChestOf(mv, out int cx, out int cy)) return false;
        if (!Enum.TryParse(mv.Item, out ObjectID item)) return false;
        string tk = TakeKey(rec, mv);
        var tile = new int2(cx, cy);
        var em = server.EntityManager;
        ObjectID chestKind = ObjectID.None;
        int has = 0;
        foreach (var e in AIBaseStockReader.ChestEntities(server))
        {
            if (!math.all(AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position) == tile)) continue;
            var v = AIBase.View(server, e, float3.zero);
            if (v == null) continue;
            chestKind = v.id;
            v.items.TryGetValue(item, out has);
            break;
        }
        if (chestKind == ObjectID.None || has <= 0)
        {
            _takeTracker.RecordFail(tk, unix);
            AIPlayerSpikeMod.Log($"BASEPLAN take {mv.Id} skip: chest ({cx},{cy}) missing or no {mv.Item}");
            return false;
        }
        var mem = AIBase.KnownChests().Find(c => c.id == chestKind && math.all(c.tile == tile));
        if (mem == null)
        {
            _takeTracker.SetBackoff(tk, unix + BasePlanTakeTracker.TakeMemWaitBackoffSeconds);
            AIPlayerSpikeMod.Log($"BASEPLAN take {mv.Id} wait {BasePlanTakeTracker.TakeMemWaitBackoffSeconds}s: chest ({cx},{cy}) not in KnownChests yet");
            return false;
        }
        string route = AIInventory.ErrandRoute(server, player, mem, out int steps, out string noWayWhy);
        if (steps < 0)
        {
            _takeTracker.RecordFail(tk, unix);
            AIPlayerSpikeMod.Log($"BASEPLAN take {mv.Id} skip: no route to chest ({cx},{cy}) ({noWayWhy})");
            return false;
        }
        string label = $"기지 설계 준비: 상자({cx},{cy})에서 {AIBasePlanAsk.NameOf(mv.Item)} 1개 꺼내기 ({route})";
        var move = AIInventory.ErrandMove("errand_take", mem, item, -1, 1, -1, default, label);
        move.silentFailure = true;
        string stale = AIInventory.Stale(server, player, move);
        if (stale != null)
        {
            _takeTracker.RecordFail(tk, unix);
            AIPlayerSpikeMod.Log($"BASEPLAN take {mv.Id} skip: stale ({stale})");
            return false;
        }
        const string why = "기지 설계 상자 꺼내기";
        AIBrain.CancelPendingChoices(why);
        AIBrain.StepScriptDropPicks(why);
        var skill = AIActions.Make(AIInventory.MenuCandidate(move));
        if (skill == null)
        {
            _takeTracker.RecordFail(tk, unix);
            AIPlayerSpikeMod.Log($"BASEPLAN take {mv.Id} skip: AIActions.Make returned null");
            return false;
        }
        AIPlayerSpikeMod.Log($"BASEPLAN take start {mv.Id} {Me}: {mv.Item} from ({cx},{cy}) ({route})");
        AIBody.StartSkill(server, player, skill, now);
        if (AIBody.Current != skill || skill.Status != SkillStatus.Running)
        {
            _takeTracker.RecordFail(tk, unix);
            AIPlayerSpikeMod.Log($"BASEPLAN take not started {mv.Id} {Me}: {skill.Status} {skill.Reason}");
            return false;
        }
        takeRun.Handle = skill;
        takeRun.WorldId = AIPlayerSpikeMod.WorldId ?? "";
        takeRun.BaseId = rec.BaseId ?? "";
        takeRun.BaseX = rec.BaseX;
        takeRun.BaseY = rec.BaseY;
        takeRun.MoveId = mv.Id ?? "";
        takeRun.MoveKey = tk;
        takeRun.Item = mv.Item ?? "";
        takeRun.ChestX = cx;
        takeRun.ChestY = cy;
        takeRun.StartAt = now;
        takeRun.StopSent = false;
        return true;
    }

    static bool Joined(string name)
    {
        if (string.IsNullOrEmpty(name)) return true;
        foreach (var a in AIAgent.All) if (a.Name == name) return AIPlayerSpikeMod.IsJoined(a);
        return false;
    }

    // Q1 (가): this member is the joined member in the main base nearest the object (the others' positions read on the server)
    static bool Nearest(World server, Entity player, BasePlanMove m)
    {
        float3 me = AIBody.Pos(server, player);
        if (!AIBasePlanPlace.InMain(AIBody.TileOf(me))) return false;   // 기지범위-판정-통일: the one base judgement (was Covers == false: out of the range only; no range: no check)
        float mine = math.distance(me.xz, new float2(m.EntX, m.EntY));
        var em = server.EntityManager;
        foreach (var a in AIAgent.All)
        {
            if (a == AIAgent.Cur || !AIPlayerSpikeMod.IsJoined(a)) continue;
            var p = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (p == Entity.Null || !em.Exists(p)) continue;
            float d = math.distance(em.GetComponentData<LocalTransform>(p).Position.xz, new float2(m.EntX, m.EntY));
            if (d < mine - 0.01f) return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ what the skill reads

    internal static int BagRoom(World server, Entity player)
    {
        int n = 0;
        for (int i = AIInventory.MainStart(server, player); i < AIInventory.MainEnd(server, player); i++)
            if (AIInventory.Read(server, player, i, out var x) && x.objectID == ObjectID.None) n++;
        return n;
    }

    // 확인4: the host's distance to the object in tiles (-1: no host)
    // 사용자 결정 2026-11-17 (호스트 쓰는 중): the host uses the move's object — the Core rule (AIHostUse.Using) on what the host's game shows
    internal static bool HostUsing(BasePlanMove m) => AIHostUse.Using(HostUse(), m.EntX, m.EntY, m.W, m.H);

    /// <summary>The host's windows, read thinly on this machine (the host plays here): a chest window, a crafting window of a building (the
    /// host's own inventory crafting is none), and each window's object tile — from the object's LocalTransform in the host's client world
    /// (the same position → tile as the server's entity, the placed tile: m0 F) [실기 확인]. Not readable with the window open: not known
    /// (Core counts it as using).</summary>
    static string _hostReadErr;
    internal static HostUseSight HostUse()
    {
        var s = new HostUseSight();
        try
        {
            var pc = Manager.main != null ? Manager.main.player : null;
            if (pc == null || Manager.ui == null) return s;

            bool chestUi = Manager.ui.isChestInventoryUIShowing, craftUi = Manager.ui.isCraftingUIShowing, salvageUi = Manager.ui.isSalvageAndRepairUIShowing, forgeUi = Manager.ui.isUpgradeForgeUIShowing;
            int cx = 0, cy = 0, kx = 0, ky = 0;
            bool chestRead = chestUi && pc.activeInventoryHandler != null && TileOf(pc.world, pc.activeInventoryHandler.inventoryEntity, out cx, out cy);
            var ch = pc.activeCraftingHandler; bool own = ch != null && ch == pc.playerCraftingHandler;
            bool craftRead = (craftUi || salvageUi || forgeUi) && ch != null && !own && TileOf(pc.world, ch.craftingEntity, out kx, out ky);
            s = AIHostUse.Of(chestUi, chestRead, cx, cy, craftUi, salvageUi, forgeUi, ch == null, own, craftRead, kx, ky);
            _hostReadErr = null;
        }
        catch (Exception e)
        {
            // review-hostuse 확인4: logged once a why (not every tick); an open window stays 'not known' (using, 결정 1)
            string why = e.GetType().Name + ": " + e.Message;
            if (_hostReadErr != why) { _hostReadErr = why; AIPlayerSpikeMod.LogError("baseplan: host window read failed (not known)", e); }
            s.ChestKnown = s.CraftKnown = false;
        }
        return s;
    }
    // the window object's tile in the host's client world (the player's own world: the window objects live there)
    static bool TileOf(World w, Entity e, out int x, out int y)
    {
        x = y = 0;
        try
        {
            if (w == null || !w.IsCreated) return false;
            var em = w.EntityManager;

            if (e == Entity.Null || !em.Exists(e) || !em.HasComponent<LocalTransform>(e)) return false;
            var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
            x = t.x; y = t.y; return true;
        }
        catch { return false; }
    }


    // 확인4 (3.4): another member's plan or goal works at this station (the team board)
    static int UsedBy(BasePlanMove m)
    {
        try { var l = AIShare.Board.WaitingFor(AIShareBoard.StationKey(m.Item, m.EntX, m.EntY)); l.Remove(Me); return l.Count; }
        catch { return 0; }
    }

    // 4.4 다시 보기: the entity on the move's tile now, its item, its inside (ContainedObjectsBuffer, read on the server, never opened: as
    // AIBase.View · AISmelt · AICook read it), the target still the move's
    internal static MoveSight Sight(World server, BasePlanRecord rec, BasePlanMove m)
    {
        var s = new MoveSight();
        var e = AIEdge.PlacedAt(server, new int2(m.EntX, m.EntY), out ObjectID id);
        if (e == Entity.Null) return s;
        s.EntSeen = true; s.ItemThere = id.ToString();
        Inner(server, e, out s.InnerKnown, out s.Inner);
        var t = rec.Slots.Find(x => x.Id == m.To);
        s.TargetMine = t != null && t.State == BasePlanSlot.Free && (t.ForMove == "" || t.ForMove == m.Id);
        return s;
    }
    internal static void Inner(World server, Entity e, out bool known, out int n)
    {
        var em = server.EntityManager; known = true; n = 0;
        if (!em.HasBuffer<ContainedObjectsBuffer>(e)) return;   // no inside at all (a workbench): empty
        var buf = em.GetBuffer<ContainedObjectsBuffer>(e, true);
        for (int i = 0; i < buf.Length; i++) if (buf[i].objectID != ObjectID.None) n++;
    }

    // H28 kept: the placed objects on the four sides and their hp now
    internal static Dictionary<(int x, int y), int> NeighbourHp(World server, BasePlanMove m)
    {
        var d = new Dictionary<(int x, int y), int>();
        var em = server.EntityManager;
        foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            var t = new int2(m.EntX + dx, m.EntY + dy);
            var e = AIEdge.PlacedAt(server, t, out _);
            if (e != Entity.Null && em.HasComponent<HealthCD>(e)) d[(t.x, t.y)] = em.GetComponentData<HealthCD>(e).health;
        }
        return d;
    }

    // 4.4: a stand tile beside the object — no wall and no placed object on it (walked to: review-D 확인9)
    internal static bool StandOk(World server, AITileReader tr, int x, int y) =>
        tr.Ok && !tr.HasWall(new int2(x, y), out _, out _, out _) && AIEdge.PlacedAt(server, new int2(x, y), out _) == Entity.Null;

    // the search: a drop of it near its tile (the observation), another member whose own count (less the other moves' share) rose, a main base
    // chest whose count rose (read on the server; a chest not in chestsBefore: chestFallback is its count before, or below 0 its first
    // count is; chestsNow: the counts read lately, null: read now), the host's bag
    internal static MoveSearchSight SearchSight(World server, Entity player, BasePlanRecord rec, BasePlanMove m, Dictionary<string, int> bagsBefore, Dictionary<string, int> chestsBefore, int chestFallback, Dictionary<string, int> chestsNow = null)
    {
        var s = new MoveSearchSight();
        if (!Enum.TryParse(m.Item, out ObjectID id)) return s;
        try
        {
            var o = AIObservation.Take(server, player, false);
            foreach (var it in o.items) { var t = AIBody.TileOf(it.pos); if (it.id == id && AIBasePlanMove.InGroundTiles(m, t.x, t.y)) { s.OnGround = true; break; } }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: move search ground read failed", e); }
        foreach (var a in AIAgent.All)
        {
            if (a == AIAgent.Cur || !AIPlayerSpikeMod.IsJoined(a)) continue;
            var p = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (p == Entity.Null) continue;
            AIBody.InventoryCounts(server, p).TryGetValue(id, out int n);
            n = AIBasePlanMove.Own(rec, m, a.Name, n);
            int before = bagsBefore != null && bagsBefore.TryGetValue(a.Name, out int b) ? b : 0;
            if (n > before) { s.MemberWithIt = a.Name; break; }
        }
        foreach (var kv in chestsNow ?? AIBaseTidyWatch.ChestCounts(server, m.Item))
        {
            int before;
            if (chestsBefore != null && chestsBefore.TryGetValue(kv.Key, out int b)) before = b;
            else if (chestFallback >= 0) before = chestFallback;
            else { if (chestsBefore != null) chestsBefore[kv.Key] = kv.Value; continue; }
            if (kv.Value > before) { s.ChestWithIt = kv.Key; break; }
        }
        try { var h = AIBody.HostEntity(server); if (h != Entity.Null) { AIBody.InventoryCounts(server, h).TryGetValue(id, out int hn); s.HostHasIt = hn > 0; } } catch { }
        return s;
    }

    // The move has its object off its tile (struck, picked up, found in a chest): the base facility ledger lets go of it there and then, and
    // gets it again where it is put down (PlaceSkill's confirm). Called before the change of state; a carried one is off the ledger already
    internal static void Off(BasePlanMove m) { if (AIBasePlanMove.FromItsTile(m)) AIPlacedObjectBook.Moved(m.EntX, m.EntY, m.Item); }

    // the host told once (a lost or stuck object, a neighbour hit, a duplicate): the member says it
    // The member at work says it, else one that has joined; with nobody in the world yet it waits for the first (TellUntold).
    internal static void Tell(string line)
    {
        try
        {
            var a = AIAgent.InScope;
            if (a == null || !AIPlayerSpikeMod.IsJoined(a)) a = Array.Find(AIAgent.All, AIPlayerSpikeMod.IsJoined);
            if (a != null) AIPlanner.SayFor(a, line); else _untold.Add(line);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: move notice failed", e); }
    }
    private static readonly List<string> _untold = new List<string>();
    internal static void TellUntold()
    {
        if (_untold.Count == 0 || !Array.Exists(AIAgent.All, AIPlayerSpikeMod.IsJoined)) return;
        var l = _untold.ToArray(); _untold.Clear();
        foreach (var line in l) Tell(line);
    }
    internal static void ForgetUntold() => _untold.Clear();
}

/// <summary>
/// ②단계 N8 (4.3 · 4.4 · 4.6) · review-D: one move carried out by this member — check, walk to the stand, the gate before every swing,
/// strike (PickupSkill, to: null), carry (the character saved), place on the target (PlaceSkill), done (saved); the target lost → put back
/// on its own tile; a neighbour hit → stop; not in the bag → search. Every tick reads the record first (the switch off, a cancel, the base
/// moved, a stop). Every step change is written to base-plan.json (a restart goes on from it). The Core rules decide; this only acts.
/// </summary>
public class BaseMoveSkill : AISkill
{
    enum Ph { Walk, Strike, Place, Restore, Search, Seek }
    const float HpEvery = 0.25f, WalkSeconds = 60f, SaveWaitSeconds = 10f, GroundEvery = 0.5f, ChestEvery = 2f, SeekArrive = 1f;
    static readonly StallPolicy WalkPolicy = StallPolicy.HardSeconds(WalkSeconds);
    readonly string _id;
    Ph _ph; PickupSkill _pick; PlaceSkill _place;
    readonly AIWalkStep _walk = new AIWalkStep(); int2 _stand;
    Dictionary<(int x, int y), int> _hpBefore; float _hpAt;
    Dictionary<string, int> _bags, _chests, _chestNow; int _chestFallback = -1; float _chestAt;
    float _searchAt, _breakAt, _groundAt; int _bagBefore; bool _broke;
    bool _seekGround; float2 _seekAt;   // a seek: walking to a drop of it (else to look round its tile) and where
    Entity _ent;
    ObjectID _item;
    MoveSearchSight _lastSearch;

    public BaseMoveSkill(string moveId) { _id = moveId; Name = "기지 정리"; string rawKey = "basemove:" + moveId; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, "basemove:m#")); }

    // review-D 꼭3: the record holding the move whatever the base point or the switch (a struck object is put back on its own tile)
    BasePlanRecord Rec => AIBasePlan.MoveRecordAny();
    BasePlanMove M => AIBasePlan.MoveById(_id);
    string Me => AIAgent.Cur?.Name ?? "";

    bool Fail(string why) { Status = SkillStatus.Failed; Reason = why; return false; }
    void Subs(World server)
    {
        if (_pick != null) { _pick.Status = SkillStatus.Cancelled; _pick.Cleanup(server); _pick = null; }
        if (_place != null) { _place.Status = SkillStatus.Cancelled; _place.Cleanup(server); _place = null; }
        _walk.Stop();
    }

    public override bool Start(World server, Entity player, float now)
    {
        var rec = Rec; var m = M;
        if (rec == null || m == null) return Fail("기지 설계의 옮기기가 없음");
        if (!Enum.TryParse(m.Item, out _item)) { AIBasePlanMove.Failed(rec, m, "unknown item", AIBasePlan.Unix); AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} unknown item {m.Item} → failed"); return Fail($"모르는 품목 {m.Item}"); }   // review-CD2 확인8: no start every frame
        AIBody.InventoryCounts(server, player).TryGetValue(_item, out int have);
        long unix = AIBasePlan.Unix;
        _bagBefore = m.Bag0; _bags = AIBaseTidyWatch.MemberCounts(server, rec, m); _chests = null; _chestFallback = -1;   // the chests before: read right before the first swing
        // a seek (re)started: it stands again → the check; else judged again (who has it now, a drop round it)
        if (m.State == BasePlanMove.Doing && m.Phase == "seek")
        {
            if (AIBaseTidyWatch.JustSettled(rec, m)) return StartSeek(server, player, now, rec, m);   // judged a moment ago (the claim)
            var again = AIBaseTidyRun.Sight(server, rec, m);
            if (again.ItemThere != m.Item) return OnGone(server, player, now, rec, m, again);
            m.Phase = "check";
            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} seek: on its tile again → check");
        }
        // a move going on (a restart or a cut skill): 4.6 확인11 — where to go on from; in the bag = more than right before the strike (확인2)
        if (m.State == BasePlanMove.Carry || m.State == BasePlanMove.Grave || m.State == BasePlanMove.Doing && m.Phase != "check" && m.Phase != "walk" && m.Phase != "")
        {
            bool back = AIBaseTidyRun.Sight(server, rec, m).ItemThere == m.Item;
            var act = AIBasePlanMove.Resume(m, have > m.Bag0, back);
            switch (act)
            {
                case AIBasePlanMove.ResumeAct.Duplicate:
                    AIBaseTidyRun.Tell($"{AIBasePlanAsk.NameWith(m.Item, "가")} 하나 더 생겼어요(게임 저장 때 어긋남) — 가방 것을 새 자리에 놓을게요.");
                    AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} duplicate after restart");
                    return StartPlace(server, player, now, false);
                case AIBasePlanMove.ResumeAct.Place:
                    AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} resume carrier {Me}");
                    return StartPlace(server, player, now, m.Phase == "restore");
                case AIBasePlanMove.ResumeAct.Restore: return StartPlace(server, player, now, true);
                case AIBasePlanMove.ResumeAct.Restored:
                    AIBasePlanMove.Restored(rec, m, m.Fail, unix);
                    AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} restore: back on its tile, nothing to put back");
                    Status = SkillStatus.Done; Reason = "원래 칸에 그대로 있음"; return false;
                case AIBasePlanMove.ResumeAct.Search: AIBaseTidyRun.Off(m); _ph = Ph.Search; _searchAt = now; m.Phase = m.Phase == "restore" ? "restore" : "search"; AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} search (resume)"); return true;
                default:
                    // not struck after all (the world went back, or cut before the first swing landed): a fresh start from the check
                    if (m.Phase == "restore") { AIBasePlanMove.Restored(rec, m, m.Fail, unix); AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} restore: nothing struck"); Status = SkillStatus.Done; return false; }
                    m.Phase = "check"; break;
            }
        }
        // 4.3 check (the waits were seen before the claim — AIBaseTidyRun.Owns): the recheck, a stand
        var sight = AIBaseTidyRun.Sight(server, rec, m);
        string bad = AIBasePlanMove.Recheck(m, sight, unix);
        if (bad.StartsWith("inner", StringComparison.Ordinal)) { AIBaseTidyRun.Retried(rec, m, "wait " + bad, unix); return Fail("안에 물건이 있어 기다림"); }
        if (bad == "tile" || bad.StartsWith("id ", StringComparison.Ordinal)) return OnGone(server, player, now, rec, m, sight);
        if (bad != "")
        {
            AIBasePlanMove.Failed(rec, m, "object changed: " + bad, unix);
            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} recheck fail {bad}");
            return Fail("옮길 물건이 바뀜: " + bad);
        }
        AIBaseTidyWatch.StandsAgain(rec, m);
        var tr = new AITileReader(server);
        var stands = AIBasePlanMove.Stands(m, (x, y) => AIBaseTidyRun.StandOk(server, tr, x, y));
        if (stands.Count == 0)
        {
            AIBasePlanMove.Failed(rec, m, "no stand", unix);
            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} no clear stand → failed");
            return Fail("칠 자리 없음");
        }
        var st = stands[0];
        _stand = new int2(st.x, st.y);
        _hpBefore = AIBaseTidyRun.NeighbourHp(server, m); _hpAt = now + HpEvery;
        _bagBefore = have;
        _ent = AIEdge.PlacedAt(server, new int2(m.EntX, m.EntY), out _);
        // 확인2: walking is no strike — the phase walk; break is written right before the first swing (the gate)
        m.Phase = "walk";
        AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} recheck ok · walk to stand ({st.x},{st.y}) face {st.face}");
        _walk.Start(server, player, _stand, 0.45f, now, WalkPolicy); _ph = Ph.Walk;
        Facts.Add($"move {m.Id} {m.Item} ({m.EntX},{m.EntY}) → {m.To} stand ({st.x},{st.y})");
        return true;
    }

    bool StartPick(World server, Entity player, float now)
    {
        var rec = Rec; var m = M;
        // review-CD2 꼭4: the tile read again after the walk — the entity struck is the one standing there now, and it must be the move's item
        _ent = AIEdge.PlacedAt(server, new int2(m.EntX, m.EntY), out ObjectID nowId);
        if (_ent == Entity.Null || nowId.ToString() != m.Item)
            return OnGone(server, player, now, rec, m, new MoveSight { EntSeen = _ent != Entity.Null, ItemThere = _ent != Entity.Null ? nowId.ToString() : "" });
        _pick = new PickupSkill(new int2(m.EntX, m.EntY), null, _stand, false) { StartTime = now, StartPos = AIBody.Pos(server, player) };
        if (!_pick.Start(server, player, now)) { var pick = _pick; _pick = null; string why = Carry(pick, ""); AIBasePlanMove.Failed(rec, m, "strike: " + why, AIBasePlan.Unix); AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} strike not started: {why}"); return Fail(why); }
        _ph = Ph.Strike;
        return true;
    }

    // its object not on its tile (before it is struck): judged on the server (AIBaseTidyWatch.Settle) — handed to me: placed now; a seek:
    // walked; anything else ends this skill (another member carries it, a chest wait, lost, another object there)
    bool OnGone(World server, Entity player, float now, BasePlanRecord rec, BasePlanMove m, MoveSight sight)
    {
        var st = AIBaseTidyWatch.Settle(server, rec, m, sight, Me, AIBasePlan.Unix);
        if (st == AIBaseTidyWatch.Settled.Seek) return StartSeek(server, player, now, rec, m);
        if (m.State == BasePlanMove.Carry && m.Carrier == Me) return StartPlace(server, player, now, m.Phase == "restore");
        if (m.State == BasePlanMove.Failed) return Fail("옮길 물건이 바뀜: 다른 물건");
        Status = SkillStatus.Done; Reason = $"{m.Item} 옮기기: 원래 칸에 없음 → {m.State}{(m.Carrier != "" ? " " + m.Carrier : "")}";
        return false;
    }

    // a seek: to the nearest drop of it round its tile (read on the server; picked up there), else to where its tile is looked round
    // (SeekSees); then the search. The counts it compares with are read now.
    bool StartSeek(World server, Entity player, float now, BasePlanRecord rec, BasePlanMove m)
    {
        AIBody.InventoryCounts(server, player).TryGetValue(_item, out _bagBefore);
        _bags = AIBaseTidyWatch.MemberCounts(server, rec, m);
        _chests = AIBaseTidyWatch.SeekChests(rec, m, out _chestFallback);
        _seekGround = AIBaseTidyWatch.GroundAt(server, m, out float3 drop);
        _seekAt = _seekGround ? drop.xz : new float2(m.EntX, m.EntY);
        var me = AIBody.Pos(server, player);
        if (SeekThere(server, player, me, m)) { _ph = Ph.Search; _searchAt = now; return true; }
        var to = _seekGround ? AIBody.TileOf(drop) : new int2(m.EntX, m.EntY);
        AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} seek: walk to ({to.x},{to.y}){(_seekGround ? " (a drop)" : "")}");
        _walk.Start(server, player, to, SeekArrive, now, WalkPolicy); _ph = Ph.Seek;
        return true;
    }
    bool SeekThere(World server, Entity player, float3 me, BasePlanMove m)
    {
        if (!_seekGround) return AIBasePlanMove.SeekSees(m, me.x, me.z);
        var em = server.EntityManager;
        float reach = em.HasComponent<AutoPickUpItemCD>(player) ? em.GetComponentData<AutoPickUpItemCD>(player).pickupDistance : 1.4f;
        return math.distance(me.xz, _seekAt) <= reach;
    }
    // the end of a step that may hand the move on (Done: not a failure)
    BodyInput Next(bool going) => going ? BodyInput.Idle : Finish(Status == SkillStatus.Done ? SkillStatus.Done : SkillStatus.Failed, Reason);

    bool StartPlace(World server, Entity player, float now, bool restore)
    {
        var rec = Rec; var m = M;
        var t = rec?.Slots.Find(s => s.Id == m.To);
        int2 at = restore || t == null ? new int2(m.EntX, m.EntY) : new int2(t.X, t.Y);
        if (!restore && t == null) restore = true;
        m.Phase = restore ? "restore" : "place";
        if (m.State != BasePlanMove.Carry) { AIBaseTidyRun.Off(m); m.State = BasePlanMove.Carry; m.Carrier = Me; }
        _place = new PlaceSkill(_item, at) { StartTime = now, StartPos = AIBody.Pos(server, player) };
        _placeAt = now; _placeTile = at;
        AIBody.InventoryCounts(server, player).TryGetValue(_item, out _placeBag);
        if (!_place.Start(server, player, now))
        {
            var place = _place; _place = null;
            string why = place.Reason;
            var trs = new AITileReader(server);
            bool wall = trs.Ok && trs.HasWall(at, out _, out _, out _);
            // TPC R2 (결함 후보 5): right after the bag +1 the struck object's entity may still be on its tile for a moment — try again each second (5);
            // TPC R3: a wall there is no passing entity — no such tries
            if (restore && !wall && _pickedAt >= 0f && now - _pickedAt < 5f && _startTries < 5)
            {
                _startTries++; _ph = Ph.Restore; _startAgainAt = now + 1f;
                AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} restore not started yet ({why}) — again in 1 s ({_startTries}/5)");
                return true;
            }
            // TPC R3 A9: the target cannot be started on — put back on its own tile
            if (!restore)
            {
                m.Fail = "target: " + why;
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} place at ({at.x},{at.y}) not started: {why} → put back");
                return StartPlace(server, player, now, true);
            }
            // TPC R3 A9: the put back cannot even start — the nearest free base tile (once), then held and told once (no 1 · 3 · 10 min ladder)
            RestoreFailed(server, player, now, rec, m, why, place);
            return Status == SkillStatus.Running;

        }
        _ph = restore ? Ph.Restore : Ph.Place;
        AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} {(restore ? "restore" : "place")} at ({at.x},{at.y})");
        return true;
    }

    // review-D 꼭3: the move turned to restore while this skill ran — put back on its own tile (in the bag: place it there; still on its tile:
    // nothing was taken; neither: look for it, then put it back)
    BodyInput PutBack(World server, Entity player, float now, BasePlanRecord rec, BasePlanMove m)
    {
        Subs(server);
        AIBody.InventoryCounts(server, player).TryGetValue(_item, out int bag);
        if (bag > _bagBefore || m.State == BasePlanMove.Carry && bag > m.Bag0)
        {
            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} turned to restore ({m.Fail}) — put back on its tile");
            return StartPlace(server, player, now, true) ? BodyInput.Idle : Finish(SkillStatus.Failed, Reason);
        }
        if (AIBaseTidyRun.Sight(server, rec, m).ItemThere == m.Item)
        {
            AIBasePlanMove.Restored(rec, m, m.Fail, AIBasePlan.Unix);
            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} turned to restore ({m.Fail}) — still on its tile, nothing taken");
            return Finish(SkillStatus.Done, $"{m.Item} 그대로 둠(치기 전에 멈춤)");
        }
        _ph = Ph.Search; _searchAt = now;
        AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} turned to restore ({m.Fail}) — not in the bag → search");
        return BodyInput.Idle;
    }

    // 4.6 (고침 2 확인5): the character saved in the carrier's own tick only (AIAgent.Cur is the carrier)
    void SaveChar(World server, Entity player, BasePlanMove m, string why)
    {
        if (AIAgent.Cur == null || AIAgent.Cur.Name != m.Carrier) { AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} save skipped: {AIAgent.Cur?.Name} is not the carrier {m.Carrier}"); return; }
        try { AICharacterStore.SaveFromServer(server, player, why); AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} carry save ok ({why})"); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: character save failed", e); }
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var rec = Rec; var m = M;
        if (rec == null || m == null) { Subs(server); return Finish(SkillStatus.Failed, "기지 설계의 옮기기가 사라짐"); }
        _lastTile = AIBody.TileOf(AIBody.Pos(server, player));
        long unix = AIBasePlan.Unix;
        // review-D 꼭3: what the record says now comes first (the switch off, a cancel, the base moved, a stop)
        switch (AIBasePlanMove.SkillNow(m, _ph == Ph.Restore || _ph == Ph.Search && m.Phase == "restore"))
        {
            case AIBasePlanMove.SkillAct.Stop: Subs(server); AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} ended ({m.State} {m.Fail}) — the skill stops"); return Finish(SkillStatus.Cancelled, $"옮기기 그만둠({m.Fail})");
            case AIBasePlanMove.SkillAct.PutBack: return PutBack(server, player, now, rec, m);
        }
        switch (_ph)
        {
            case Ph.Walk:
            {
                var me = AIBody.Pos(server, player);
                float2 dir = AIBody.DirTo(me, new float2(_stand.x, _stand.y));
                var ns = _walk.Step(server, player, now, out var walkIn, arriveNow: math.distance(me.xz, new float2(_stand.x, _stand.y)) <= 0.6f, holdSlot: 0, directOk: () => AIEdge.DirectStepOk(server, me, dir), directDir: dir);
                if (ns == WalkStatus.Arrived) { _walk.Stop(); return Next(StartPick(server, player, now)); }
                if (ns == WalkStatus.Failed)
                {
                    Subs(server); AIBaseTidyRun.Retried(rec, m, "walk: " + _walk.FailReason, unix);
                    return FinishWalkFail(_walk, "설 칸까지 못 감: ");
                }
                return walkIn;
            }
            case Ph.Strike:
            {
                // H28 kept: a neighbour's hp falling → stop at once (read 4 times a second: 확인7)
                if (now >= _hpAt)
                {
                    _hpAt = now + HpEvery;
                    var hit = AIBasePlanMove.NeighborHit(_hpBefore, AIBaseTidyRun.NeighbourHp(server, m));
                    if (hit != null)
                    {
                        Subs(server);
                        AIBasePlanMove.Failed(rec, m, $"neighbour hit ({hit.Value.x},{hit.Value.y})", unix);
                        AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} neighbor hit ({hit.Value.x},{hit.Value.y}) → stop");
                        AIBaseTidyRun.Tell($"{AIBasePlanAsk.NameOf(m.Item)} 옆 물체가 맞아서 옮기기를 멈췄어요.");
                        return Finish(SkillStatus.Failed, "옆 물체 맞음");
                    }
                }
                // review-D 꼭5: right before every swing (in reach) the object is seen again — its item, its inside, the host
                var em = server.EntityManager;
                bool there = _ent != Entity.Null && em.Exists(_ent);
                if (_broke && (!there || em.HasComponent<EntityDestroyedCD>(_ent) && em.IsComponentEnabled<EntityDestroyedCD>(_ent))) AIBaseTidyRun.Off(m);
                if (!there && !_broke) { _ent = AIEdge.PlacedAt(server, new int2(m.EntX, m.EntY), out _); there = _ent != Entity.Null; }   // review-CD2 꼭4: something else put there
                if (there)
                {
                    float d = math.distance(AIBody.Pos(server, player).xz, em.GetComponentData<LocalTransform>(_ent).Position.xz);
                    if (d <= PickupState.HitRange + 0.3f)
                    {
                        string itemThere = em.HasComponent<ObjectDataCD>(_ent) ? em.GetComponentData<ObjectDataCD>(_ent).objectID.ToString() : "";
                        AIBaseTidyRun.Inner(server, _ent, out bool known, out int inner);
                        string gate = AIBasePlanMove.StrikeGate(m, true, itemThere, known, inner, AIBasePlanMove.HostUsingNow(m, AIBaseTidyRun.HostUsing(m), unix));
                        if (gate != "")
                        {
                            Subs(server);
                            if (gate.StartsWith("inner", StringComparison.Ordinal) || gate == "host using") { AIBaseTidyRun.Retried(rec, m, "wait " + gate, unix); return Finish(SkillStatus.Failed, "치기 전 기다림: " + gate); }
                            AIBasePlanMove.Failed(rec, m, "object changed: " + gate, unix);
                            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} strike gate fail {gate}");
                            if (gate.StartsWith("id ", StringComparison.Ordinal)) AIBaseTidyRun.Tell(AIBasePlanAsk.OtherText(m.Item, m.EntX, m.EntY, itemThere));
                            return Finish(SkillStatus.Failed, "옮길 물건이 바뀜: " + gate);
                        }
                        if (!_broke)
                        {
                            // the phase break and the bag count (read again now: the walk may have picked up more of it) written right before the
                            // first swing; no swing before the file is written (10 s at most — then no strike now: tried again later)
                            AIBody.InventoryCounts(server, player).TryGetValue(_item, out _bagBefore);
                            _chests = AIBaseTidyWatch.ChestCounts(server, m.Item);   // the main base chests before the strike (the search compares with them)
                            _broke = true; _breakAt = now; m.Phase = "break"; m.Bag0 = _bagBefore;
                            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} gate ok · break (bag {_bagBefore})");
                        }
                        if (!AIBasePlan.SaveSettled)
                        {
                            if (now - _breakAt < SaveWaitSeconds) return BodyInput.Idle;
                            Subs(server); m.Phase = "walk"; AIBaseTidyRun.Retried(rec, m, "wait save", unix);
                            return Finish(SkillStatus.Failed, "기지 설계 파일 쓰기가 늦어 치지 않음");
                        }
                    }
                }
                var bi = _pick.Tick(server, player, now);
                if (_pick.Status == SkillStatus.Running) return bi;
                var pick = _pick; _pick = null;
                var done = pick.Status == SkillStatus.Done; string why = pick.Reason; pick.Cleanup(server);
                AIBody.InventoryCounts(server, player).TryGetValue(_item, out int bag);
                if (bag > _bagBefore)
                {
                    AIBaseTidyRun.Off(m);
                    AIBasePlanMove.Picked(m, Me, unix); _pickedAt = now;   // a restore turned while struck stays restore (review-D 꼭3)

                    AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} break → bag +1 ({why})");
                    SaveChar(server, player, m, "basemove picked");
                    return StartPlace(server, player, now, m.Phase == "restore") ? BodyInput.Idle : Finish(SkillStatus.Failed, Reason);
                }
                var sight = AIBaseTidyRun.Sight(server, rec, m);
                if (sight.ItemThere == m.Item)
                {
                    AIBaseTidyRun.Retried(rec, m, "strike did not end: " + why, unix);
                    return Finish(SkillStatus.Failed, Carry(pick, "치기 실패: "));
                }
                // struck, not in the bag: 4.6 search
                AIBaseTidyRun.Off(m);
                _ph = Ph.Search; _searchAt = now; m.Phase = m.Phase == "restore" ? "restore" : "search";
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} not in the bag ({(done ? "done" : why)}) → search");
                return BodyInput.Idle;
            }
            case Ph.Place:
            case Ph.Restore:
            {
                if (_place == null) { if (now < _startAgainAt) return BodyInput.Idle; return StartPlace(server, player, now, _ph == Ph.Restore) ? BodyInput.Idle : Finish(SkillStatus.Failed, Reason); }
                // TPC R2 A9: the place watched — its tile taken (a wall, another object while the bag still holds as many as when the place
                // began) or 20 s → failed
                {
                    var trp = new AITileReader(server);
                    AIBody.InventoryCounts(server, player).TryGetValue(_item, out int inBag);
                    bool taken = trp.Ok && trp.HasWall(_placeTile, out _, out _, out _) || inBag >= _placeBag && AIEdge.PlacedAt(server, _placeTile, out _) != Entity.Null && now - _placeAt > 1f;
                    string stuck = AIBasePlanMove.PlaceStuck(now - _placeAt, taken);
                    if (stuck != "")
                    {
                        _place.Status = SkillStatus.Cancelled; _place.Cleanup(server); _place = null;
                        AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} {(_ph == Ph.Restore ? "restore" : "place")} at ({_placeTile.x},{_placeTile.y}) stopped: {stuck}");
                        if (_ph == Ph.Place) { m.Fail = "target: " + stuck; return StartPlace(server, player, now, true) ? BodyInput.Idle : Finish(SkillStatus.Failed, Reason); }
                        return RestoreFailed(server, player, now, rec, m, stuck);
                    }
                }
                var bi = _place.Tick(server, player, now);
                if (_place.Status == SkillStatus.Running) return bi;
                var place = _place; _place = null;
                bool ok = place.Status == SkillStatus.Done; string why = place.Reason; place.Cleanup(server);
                if (ok && _ph == Ph.Place)
                {
                    AIBasePlanMove.Placed(rec, m, unix);
                    AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} placed {m.To} origin={(m.Origin == BasePlanMove.OwnerUnknown ? "user" : "ai")}");
                    SaveChar(server, player, m, "basemove placed");
                    return Finish(SkillStatus.Done, $"{m.Item}을 설계 자리로 옮김");
                }
                if (ok)
                {
                    if (m.Fail == "danger" && _movedFrom.HasValue) AIBasePlanMove.SafeDown(rec, m, _movedFrom.Value.x, _movedFrom.Value.y, unix);   // TPC R2 B6: dropped (safe), chosen again later
                    else AIBasePlanMove.Restored(rec, m, string.IsNullOrEmpty(m.Fail) ? "target" : m.Fail, unix);
                    AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} restore ({m.EntX},{m.EntY}) → {m.State} {m.Fail}");
                    SaveChar(server, player, m, "basemove restored");
                    return Finish(SkillStatus.Done, $"{m.Item}을 원래 칸에 되놓음");
                }
                if (_ph == Ph.Place)
                {
                    // 4.3 · H8: the target blocked — put back on its own tile (a person's is asked again once; an AI's ends failed)
                    m.Fail = "target: " + why;
                    return StartPlace(server, player, now, true) ? BodyInput.Idle : Finish(SkillStatus.Failed, Reason);
                }
                return RestoreFailed(server, player, now, rec, m, why, place);
            }
            case Ph.Seek:
            {
                // walking to a drop of it (picked up on the way or there) or to look round its tile; then the search
                AIBody.InventoryCounts(server, player).TryGetValue(_item, out int got);
                var me = AIBody.Pos(server, player);
                bool reached = got > _bagBefore || SeekThere(server, player, me, m);
                if (!_walk.Active) { _ph = Ph.Search; _searchAt = now; return BodyInput.Idle; }
                float2 dir = AIBody.DirTo(me, _seekAt);
                var ns = _walk.Step(server, player, now, out var walkIn, arriveNow: reached, holdSlot: 0, directOk: () => AIEdge.DirectStepOk(server, me, dir), directDir: dir);
                if (ns == WalkStatus.Arrived)
                {
                    _walk.Stop();
                    _ph = Ph.Search; _searchAt = now;
                    return BodyInput.Idle;
                }
                if (ns == WalkStatus.Failed)
                {
                    Subs(server); AIBaseTidyRun.Retried(rec, m, "seek walk: " + _walk.FailReason, unix);
                    return FinishWalkFail(_walk, "찾으러 못 감: ");
                }
                return walkIn;
            }
            default:
            {
                AIBody.InventoryCounts(server, player).TryGetValue(_item, out int bag);
                if (bag > _bagBefore)
                {
                    if (m.Phase == "seek") m.Bag0 = _bagBefore;   // a seek's pick-up: in the bag = more than before it
                    AIBaseTidyRun.Off(m);
                    AIBasePlanMove.Picked(m, Me, unix); SaveChar(server, player, m, "basemove picked"); return StartPlace(server, player, now, m.Phase == "restore") ? BodyInput.Idle : Finish(SkillStatus.Failed, Reason);
                }
                if (_chests == null) _chests = new Dictionary<string, int>(StringComparer.Ordinal);   // no count before the strike (a restart): each chest's first count is its before
                if (_chestNow == null || now >= _chestAt) { _chestAt = now + ChestEvery; _chestNow = AIBaseTidyWatch.ChestCounts(server, m.Item); }
                if (_lastSearch == null || now >= _groundAt) { _groundAt = now + GroundEvery; _lastSearch = AIBaseTidyRun.SearchSight(server, player, rec, m, _bags, _chests, _chestFallback, _chestNow); }
                var (act, who) = AIBasePlanMove.Search(_lastSearch, (long)(now - _searchAt));
                switch (act)
                {
                    case AIBasePlanMove.SearchAct.Member:
                        AIBaseTidyWatch.Apply(server, rec, m, AIBasePlanMove.GoneAct.Hand, who, Me, unix);
                        return Finish(SkillStatus.Done, $"{who}가 주웠음 — 그 멤버가 이어 놓음");
                    case AIBasePlanMove.SearchAct.Chest when m.Phase != "restore":
                        AIBaseTidyWatch.Apply(server, rec, m, AIBasePlanMove.GoneAct.ChestWait, who, Me, unix);
                        return Finish(SkillStatus.Done, $"기지 상자({who})에 있음 — 꺼내면 놓음");
                    case AIBasePlanMove.SearchAct.Lost:
                    case AIBasePlanMove.SearchAct.Chest:
                        // a put back found in a chest: the move ends (said with the chest's tile)
                        AIBasePlanMove.Lost(rec, m, unix);
                        AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} search {(act == AIBasePlanMove.SearchAct.Chest ? "chest " + who : "lost " + who)}");
                        var ct = AIBaseTidyWatch.KeyTile(who);
                        AIBaseTidyRun.Tell(act == AIBasePlanMove.SearchAct.Chest ? AIBasePlanAsk.ChestLostText(m.Item, ct.x, ct.y)
                            : who == "host" ? AIBasePlanAsk.HostText(m.Item)
                            : who == "ground" ? $"{AIBasePlanAsk.NameWith(m.Item, "가")} 원래 자리 근처 바닥에 떨어져 있어요 — 주워 주세요."
                            : AIBasePlanAsk.LostText(m.Item, AIPlanner.UpperUsable()));   // the member's skill tick: its upper LLM
                        return Finish(SkillStatus.Failed, "찾지 못함");
                    default:
                        return BodyInput.Idle;   // the ground (it comes to the bag by itself) or still looking
                }
            }
        }
    }

    // review-CD2 꼭3 (b): danger while carrying — put it down first: its own tile when near (6 tiles) and free, else the nearest free tile in the
    // base beside this member (the move's tile becomes that one: the object stays a person's there, MovedOrigin). Once; 6 s at most, then
    // the fight. True: the skill goes on putting it down.
    bool _sheltered; float _shelterAt;
    public bool Shelter(World server, Entity player, float now)
    {
        var rec = Rec; var m = M;
        if (_sheltered) return _ph == Ph.Restore && _place != null && now - _shelterAt < 6f;
        _sheltered = true; _shelterAt = now;
        if (rec == null || m == null || m.State != BasePlanMove.Carry) return false;
        var me = AIBody.Pos(server, player); var mt = AIBody.TileOf(me);
        var tr = new AITileReader(server);
        bool Free(int x, int y) => AIBaseTidyRun.StandOk(server, tr, x, y) && AIBasePlanPlace.InMain(new int2(x, y));   // 기지범위-판정-통일: in the main base by the one judgement
        int2 at = new int2(m.EntX, m.EntY);
        if (!(math.distance(me.xz, new float2(at.x, at.y)) <= 6f && AIEdge.PlacedAt(server, at, out _) == Entity.Null))
        {
            bool found = false;
            foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (-1, 1), (1, -1), (-1, -1) })
                if (Free(mt.x + dx, mt.y + dy)) { at = new int2(mt.x + dx, mt.y + dy); found = true; break; }
            if (!found) { AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} danger while carrying — no free tile to put it down, the fight first"); return false; }
            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} danger while carrying — put down at ({at.x},{at.y}) (its own tile ({m.EntX},{m.EntY}) too far or taken)");
            if (!_movedFrom.HasValue) _movedFrom = (m.EntX, m.EntY);
            m.EntX = at.x; m.EntY = at.y;
        }
        Subs(server);
        m.Fail = "danger"; m.Phase = "restore";
        if (!StartPlace(server, player, now, true)) return false;
        AIBaseTidyRun.Tell($"위험해서 들고 있던 {AIBasePlanAsk.NameWith(m.Item, "를")} 먼저 내려놓을게요.");
        return true;
    }

    // TPC R2 A9: a put back that failed — the nearest free base tile by its own tile (once), then held: told once, tried again every 30 min
    float _placeAt, _startAgainAt, _pickedAt = -1f; int2 _placeTile; int _startTries, _placeBag; bool _triedNear; (int x, int y)? _movedFrom;
    BodyInput RestoreFailed(World server, Entity player, float now, BasePlanRecord rec, BasePlanMove m, string why, AISkill failedPlace = null)
    {
        var tr = new AITileReader(server);
        int2 near = default; bool found = false;
        if (!_triedNear)
            foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (-1, 1), (1, -1), (-1, -1), (2, 0), (-2, 0), (0, 2), (0, -2) })
            {
                int x = m.EntX + dx, y = m.EntY + dy;
                if (AIBaseTidyRun.StandOk(server, tr, x, y) && AIBasePlanPlace.InMain(new int2(x, y))) { near = new int2(x, y); found = true; break; }   // 기지범위-판정-통일: the one judgement
            }
        if (!AIBasePlanMove.AfterRestoreFail(_triedNear, found).Equals(AIBasePlanMove.RestoreNext.Near))
        {
            var o = AIBasePlanMove.HoldNow(rec, m, "restore failed: " + why, AIBasePlan.Unix);
            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} restore failed ({why}) → {o}: held, again in 30 min");
            if (o == AIBasePlanMove.RetryOut.Held) AIBaseTidyRun.Tell($"옮기던 {AIBasePlanAsk.NameWith(m.Item, "를")} 놓을 칸이 없어 들고 있을게요 — 30분마다 다시 놓아 볼게요.");
            if (failedPlace != null) return Finish(SkillStatus.Failed, Carry(failedPlace, "되놓기 실패: "));
            string whyShape = why == "not placed in 20 s" ? "not placed in # s" : why;
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("되놓기 실패: " + why, "되놓기 실패: " + whyShape));
        }
        _triedNear = true;
        if (!_movedFrom.HasValue) _movedFrom = (m.EntX, m.EntY);
        AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} restore failed ({why}) — the nearest free tile ({near.x},{near.y})");
        m.EntX = near.x; m.EntY = near.y;
        return StartPlace(server, player, now, true) ? BodyInput.Idle : Finish(SkillStatus.Failed, Reason);
    }

    public override void Cleanup(World server)
    {
        Subs(server);
        // down while carrying — the object is in the grave (where it went down), not lost; placed when it is in the bag again
        if (End == SkillEnd.Down) AIBaseTidyWatch.CarrierDown(Me, _lastTile);
    }
    int2 _lastTile;
}
