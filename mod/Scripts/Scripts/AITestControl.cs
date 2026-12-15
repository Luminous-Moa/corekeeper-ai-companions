// AITestControl — TEST ONLY controls of one AI character for setting up test sites (치트명령-이식 추가 범위, 2026-11-08;
// session 코어키퍼-AI-캐릭터, work/2026-11/2026-11-08-cheat-commands). Behind AIPlayers/testcmds.on like the other test
// commands.
//   /ai <member> hold [on|off]   no argument = toggle. Hold pauses upper reports and automatic actions, stops the
//                                running skill and drops the report in flight. The body stands still while memory and
//                                vitals keep reading. Release resumes the held goal from current facts and sends the
//                                pending report trigger. Hold is local to this game session.
//   /ai <member> tp <x> <z>      teleport the character the way /ai arena go does (the game's player Teleporting state,
//   /ai <member> tp host         ~6 s) to the nearest walkable tile within 3 of x z (world tiles, "~N" from the AI, as the
//                                other test commands) or of the host; no walkable tile there = no teleport (the game would
//                                send a stuck body to the core spawn). The running skill stops and the brain waits until
//                                arrival or a 20 s timeout, then acts again from the new place.
// 치트모드-전투보완 (2026-11-10, work/2026-11/2026-11-10-치트모드-전투보완/2-설계.md): states that stay on. Each works
// only while AIPlayers/testcmds.on exists, and turns itself off (Frame, once per mod frame) when that file is gone or
// the world is left.
//   /ai <member> nodeath on|off  never down: ConditionID.CheatDeath value 100 for 3 s, given again every second (the
//                                game sets the health back to 20 % of the max whenever it would reach 0). Damage comes
//                                in as usual. Not covered: the stuck death (ResolveStuckPositionSystem).
//   /ai <member> invincible on|off  no damage at all: PlayerInvincibilityCD.isInvincible kept true every frame (the game
//                                clears it when a teleport ends). While on, held items and armor lose no durability and
//                                the game's stuck resolve does not run for this player.
//   /ai hostsafe on|off          the same no-damage state for the human host: the player entity found at "on" is
//                                kept and the flag is taken back from that same entity at "off" (and when the states
//                                are reset); when that entity is gone the state turns itself off.
//   /ai <member> arena return on|off  after a down: the bag slots from 10 on are put back as they were at the last frame
//                                alive and the member's own grave of that down is removed (the frame the health is
//                                back; only the grave that was not there while it was alive — earlier graves stay,
//                                and when that cannot be told neither the grave nor the bag is touched), then the
//                                member is teleported to the arena spot (AIArena.Spot) with the tp below; the request
//                                is asked again every 0.5 s until the game takes it (20 s limit). From the health
//                                coming back to the arrival (or the give-up) the brain makes no decision.
//                                The mod's own down records (downs.log, the back_up report) stay as they are.
//   /ai mark begin|end <name>    a scene mark in the Player.log:
//                                "TEST-ONLY scene begin name=<name> wall=<clock> tick=<server tick>" / "... end ... dur=<s>"
//                                (Tools/frame-hitch/hitch.mjs and Tools/combat-script-tally.mjs --scene <name> cut by it).
//   /ai run <name> | stop        a command script (AITestScript.cs)
//   /ai arena keep on [r]|off    (AIArena, AICombat.cs) strangers inside the arena radius are removed every 0.75 s
//   /ai upper off|on             the upper LLM (AIPlanner.Report -> bridge /v1/plan) is not called for any member; also
//                                off while the file AIPlayers/upper.off exists. A report made meanwhile is dropped (not
//                                kept for later), the request on the way is dropped as /ai hold does; the host's words
//                                of that time (an @mention, the one on the way) are dropped too and the host is told
//                                in the chat. What does NOT ride on the first report after: the events of the off time
//                                and its talk as "new". What still does (재검수 R5 — state, not events): a gear / smelt
//                                alert raised meanwhile, the last goal's end reason, the down count, and with /ai hold
//                                the trigger that waited. No report is sent at "on"; the first one is the next event
//                                or the periodic look. The action model and the host's /ai goal work as before; the
//                                "request_plan" option stays and only logs.
// Test note: the game makes a respawned player immune to damage (ConditionID.ImmuneToDamageAfterRespawn, no duration)
// until it moves or presses attack/interact/off-hand, then for 2 s more (ConditionsFromMovementSystem). A held character
// gives no such input, so after a death (also the stuck death of a teleport into a wall) it takes no damage until it acts.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AITestControl
{
    private const float TpLimitSeconds = 20f;

    // ------------------------------------------------------------------ gates (read by the brain, body and planner)

    public static bool Held => AIAgent.Cur != null && AIAgent.Cur.Hold;
    // the body runs the held frame (AIBody.HeldTick: no planner, so no AIExperience.Tick and the play clock stops) — held, unless
    // the detonation lock makes it run the whole frame (B13 fix: AIExperience.ChatExtra reads the same for the W9 audience)
    public static bool HoldsBody => Held && !AIDetonate.Locked;

    // True while the brain must not run this frame: held, or a test teleport still on its way. The frame the teleport
    // has arrived, the brain drops what it prepared at the old place and decides again (and runs this frame).
    // 결함 4 (2026-11-16): a frame the brain does not run is noted (AIBrain.BrainBlocked: hold, tp, arena-return); the first frame
    // it runs again closes a fight whose 3 s quiet the block hid (AIBrain.CombatAfterBlock)
    public static bool BlocksBrain(World server, Entity player, float now)
    {
        bool b = BlocksBrainNow(server, player, now);
        var a = AIAgent.Cur;
        if (b && a != null) AIBrain.BrainBlocked(a.Hold ? "hold" : a.TpPending ? "tp" : "arena-return", now);
        return b;
    }

    private static bool BlocksBrainNow(World server, Entity player, float now)
    {
        var a = AIAgent.Cur;
        if (a == null) return false;
        if (a.Hold) return true;
        var em = server.EntityManager;
        // 치트모드-전투보완 2 (/ai arena return; 검수 반영 G2): no decision at the respawn spot — from the health coming back
        // (the Death state still runs) until the arrival at the arena or the give-up. Only with testcmds.on and arena
        // return on; at health 0 the brain's own down stop runs as in every down.
        bool ret = false;
        if (a.ArenaReturn)   // off: nothing read, nothing blocked (the down and stand-up go as without the test)
        {
            bool hpDown = em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0;
            ret = AITestRules.ReturnBlocksBrain(_switchOn, a.ArenaReturn, hpDown, a.RetDown, a.RetPending);
        }
        if (!a.TpPending) return ret;
        float3 p = em.GetComponentData<LocalTransform>(player).Position;
        bool teleporting = false;
        if (em.HasComponent<PlayerState.PlayerStateCD>(player))
        {
            var ps = em.GetComponentData<PlayerState.PlayerStateCD>(player);
            teleporting = ps.HasAnyState(PlayerState.PlayerStateEnum.Teleporting) || ps.IsNextState(PlayerState.PlayerStateEnum.Teleporting);
        }
        bool arrived = !teleporting && math.distance(p.xz, new float2(a.TpX, a.TpZ)) <= 2f;
        bool late = now - a.TpSince > TpLimitSeconds;
        if (!arrived && !late) return true;
        a.TpPending = false;
        string why = arrived ? $"순간이동 도착({a.TpX},{a.TpZ})" : $"순간이동 {TpLimitSeconds:F0}초 안에 도착 확인 못함(지금 {p.x:F1},{p.z:F1})";
        AIPlayerSpikeMod.Log($"TEST-ONLY tp: {AIAgent.Cur.Name} {(arrived ? "arrived" : "not confirmed")} after {now - a.TpSince:F1}s at ({p.x:F1},{p.z:F1}); deciding again from here");
        AIBrain.ForgetPlace(why);
        return ret;   // an arena return still on its way (the teleport not confirmed in 20 s) keeps the brain waiting
    }

    // 재검수 R1: the member in scope sends no upper report while its arena return runs (AIPlanner.ReportImpl / Tick).
    public static bool ReturnHoldsReport
    {
        get { var a = AIAgent.Cur; return a != null && AITestRules.ReturnHoldsReport(_switchOn, a.ArenaReturn, a.RetHpDown, a.RetDown, a.RetPending); }
    }

    // 재검수 R3: a grave the member in scope had before this down (the list read alive, kept at the restore) is not this
    // down's grave for the vitals' loss record (AIVitals.LossAtStandUp took the nearest own grave within 3 tiles — an
    // earlier one left standing — as this down's). False without testcmds.on / arena return, so the record is as before.
    public static bool EarlierGrave(Entity grave)
    {
        var a = AIAgent.Cur;
        return a != null && AITestRules.EarlierGrave(_switchOn, a.ArenaReturn, a.RetEarlier, GraveId(grave));
    }

    // ------------------------------------------------------------------ states that stay on (치트모드-전투보완)

    private static bool _switchOn, _upperCmdOff, _upperFileOff, _hostSafe;
    private static Entity _hostSafeAt;   // 검수 반영 1: the player entity hostsafe was turned on for
    private static float _lastSwitchCheck = -10f;
    private static World _world;
    private static string Dir => System.IO.Path.Combine(Application.persistentDataPath, "AIPlayers");

    // The upper LLM is off for the test (read by AIPlanner.ReportImpl and UpperAskable).
    public static bool UpperOff => AITestRules.UpperOff(_switchOn, _upperCmdOff, _upperFileOff);

    // Once per mod frame, before the members' ticks (AIPlayerSpikeMod.Update): reads the switch files once a second and
    // turns every state off when testcmds.on is gone or the hosted world is left.
    public static void Frame(bool hosted, World server)
    {
        float now = Time.realtimeSinceStartup;
        if (!hosted || server == null || !server.IsCreated)
        {
            // 검수 반영 6: "not hosted" can come while the server world still lives (InHostedGame is also false without
            // the local player): the conditions and flags are taken back there, then the states are forgotten
            if (_world != null) { World was = _world; _world = null; Reset(was.IsCreated ? was : null, "월드를 나감", true); }
            return;
        }
        if (_world != server)
        {
            if (_world != null) Reset(_world.IsCreated ? _world : null, "다른 월드", true);
            _world = server; _lastSwitchCheck = -10f;
        }
        if (now - _lastSwitchCheck >= 1f)
        {
            _lastSwitchCheck = now;
            bool on = AIBody.TestCommandsOn, fileOff = false;
            try { fileOff = on && AIFileFlags.Exists(System.IO.Path.Combine(Dir, "upper.off")); } catch { }   // logbg: the switch snapshot (Core/AIFileWatch.cs), no file look here
            if (!on) Reset(server, "testcmds.on 없음");   // every check while the switch is away (a state turned on just before the file went)
            SetUpper(on, _upperCmdOff, fileOff, fileOff != _upperFileOff ? "upper.off file" : "testcmds.on");
        }
        // the command script first: what its lines turn on is kept from this frame on
        try { AITestScript.Frame(server, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("test script frame failed", e); }
        try { AIArena.KeepTick(server, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("arena keep failed", e); }
        try { Maintain(server, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("test states: maintain failed", e); }
    }

    // nodeath / invincible / hostsafe, kept every frame for the members in the world and the host.
    private static void Maintain(World server, float now)
    {
        var em = server.EntityManager;
        foreach (var a in AIAgent.All)
        {
            if (!a.NoDeath && !a.Invincible && !a.ArenaReturn) continue;
            Entity p = AIPlayerSpikeMod.IsJoined(a) ? AIPlayerSpikeMod.ServerPlayerOf(a) : Entity.Null;
            if (p == Entity.Null || !em.Exists(p)) continue;
            if (a.ArenaReturn)
                using (AIAgent.Enter(a))
                {
                    // an error ends this return (the brain is not left waiting for it)
                    try { ReturnTick(server, p, a, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("arena return failed", e); a.RetPending = false; a.RetDown = false; }
                }
            if (a.NoDeath && AITestRules.RefreshDue(a.NoDeathAt, now)) { a.NoDeathAt = now; GiveNoDeath(em, p); }
            if (a.Invincible) SetInvincible(em, p, true);
        }
        if (_hostSafe)
        {
            // 검수 반영 1: the entity it was turned on for, not "the first player that is no AI" of this frame (an AI
            // still joining, a second human player: the flag would stay on whoever was found meanwhile)
            if (em.Exists(_hostSafeAt)) SetInvincible(em, _hostSafeAt, true);
            else
            {
                _hostSafe = false; _hostSafeAt = Entity.Null;
                using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log("TEST-ONLY hostsafe state=off why='the player it was turned on for is gone'");
                AIPlayerSpikeMod.Reply("[시험용] 호스트 보호 꺼짐: 켤 때의 호스트 플레이어가 없어짐. 다시 켜기: /ai hostsafe on");
            }
        }
    }

    // The game's own way to give a condition (NewConditionsBuffer, as /ai buff): the same condition given again
    // replaces the one there (EntityUtility.AddOrRefreshCondition), so the buffer does not grow.
    private static bool GiveNoDeath(EntityManager em, Entity player)
    {
        if (!em.HasBuffer<NewConditionsBuffer>(player)) return false;
        em.GetBuffer<NewConditionsBuffer>(player).Add(new NewConditionsBuffer { conditionData = new ConditionData { conditionID = ConditionID.CheatDeath, value = AITestRules.NoDeathValue, duration = AITestRules.NoDeathSeconds, valueMultiplier = 1f } });
        return true;
    }

    private static void TakeNoDeath(World server, Entity player)
    {
        var em = server.EntityManager;
        if (em.Exists(player) && em.HasBuffer<ConditionsBuffer>(player)) EntityUtility.RemoveCondition(ConditionID.CheatDeath, player, server);
    }

    // off: left to the game while a teleport runs (it holds the flag itself and clears it at its end).
    private static bool SetInvincible(EntityManager em, Entity player, bool on)
    {
        if (!em.Exists(player) || !em.HasComponent<PlayerInvincibilityCD>(player)) return false;
        var inv = em.GetComponentData<PlayerInvincibilityCD>(player);
        if (inv.isInvincible == on) return true;
        if (!on && em.HasComponent<PlayerState.PlayerStateCD>(player) && em.GetComponentData<PlayerState.PlayerStateCD>(player).HasAnyState(PlayerState.PlayerStateEnum.Teleporting)) return true;
        inv.isInvincible = on;
        em.SetComponentData(player, inv);
        return true;
    }

    // ------------------------------------------------------------------ arena return (치트모드-전투보완 2)

    public static void ReturnCommand(World server, Entity player, string[] parts)
    {
        var a = AIAgent.Cur;
        if (parts.Length != 4 || !AITestRules.OnOff(parts[3], out bool on)) { AIPlayerSpikeMod.Reply($"[시험용] {a.Name} 시험장 되살리기 지금 {(a.ArenaReturn ? "켜짐" : "꺼짐")}. 사용법: /ai <멤버> arena return on|off"); return; }
        a.ArenaReturn = on; a.RetHpDown = false; a.RetDown = false; a.RetPending = false; a.RetBag = null; a.RetGraves = null; a.RetEarlier = null; a.RetGravesAt = -10f;
        AIPlayerSpikeMod.Log($"TEST-ONLY arena return state={(on ? "on" : "off")} member={a.Id} spot=({AIArena.Spot.x},{AIArena.Spot.y})");
        AIPlayerSpikeMod.Reply(on
            ? $"[시험용] {a.Name} 시험장 되살리기 켬: 쓰러졌다 일어나면 가방(10번 칸부터)을 되돌리고 그 쓰러짐의 무덤만 지운 뒤(예전 무덤은 그대로) 경기장 ({AIArena.Spot.x},{AIArena.Spot.y})로 순간이동. 끄기: /ai {a.Id} arena return off"
            : $"[시험용] {a.Name} 시험장 되살리기 끔");
    }

    // Every mod frame for a member with arena return on, inside its scope and before its own tick (so the vitals' loss
    // count at the stand-up already sees the bag put back and no grave).
    private static void ReturnTick(World server, Entity player, AIAgent a, float now)
    {
        var em = server.EntityManager;
        if (!em.HasComponent<HealthCD>(player) || !em.HasComponent<PlayerState.PlayerStateCD>(player)) return;
        var ps = em.GetComponentData<PlayerState.PlayerStateCD>(player);
        float3 pos = em.GetComponentData<LocalTransform>(player).Position;
        bool hpDown = em.GetComponentData<HealthCD>(player).health <= 0;

        // the frame's state changes (AITestRules.ReturnFrame, checked offline)
        var f = new AITestRules.ReturnFlags { HpDown = a.RetHpDown, Down = a.RetDown, Pending = a.RetPending };
        var ev = AITestRules.ReturnFrame(ref f, hpDown, ps.HasAnyState(PlayerState.PlayerStateEnum.Death));
        a.RetHpDown = f.HpDown; a.RetDown = f.Down; a.RetPending = f.Pending;
        // the health is back: the bag and the grave, at once
        if (ev.Restore)
        {
            a.RetEarlier = a.RetGraves == null ? null : new HashSet<long>(a.RetGraves);   // 재검수 R3: the graves from before this down
            // 재검수 R8: an error in the restore ends the restore only — the return goes on and the brain stays blocked
            // (before, the catch of the whole tick let the brain decide once at the core spot)
            try { RestoreAfterDown(server, player, a); } catch (Exception e) { AIPlayerSpikeMod.LogError("arena return: bag restore failed (the way back goes on)", e); }
            a.RetGravesAt = -10f;
        }
        if (ev.Fell) { a.RetDownX = pos.x; a.RetDownZ = pos.z; }
        // the body is up again (also after a stuck death, which has no health 0 and no grave): the way back starts
        if (ev.Up)
        {
            a.RetSince = now; a.RetTryAt = now; a.RetAsks = 0;
            AIPlayerSpikeMod.Log($"TEST-ONLY arena return up member={a.Id} at=({pos.x:F1},{pos.z:F1}) spot=({AIArena.Spot.x},{AIArena.Spot.y})");
        }
        // alive: the bag as it is now (the frame the health reaches 0 keeps the one of the frame before), and every
        // 0.5 s the own graves there are (a grave of this member appears only at its own down, so the ones read alive
        // are the earlier ones; after a restore they are read again at once: a grave left there is an earlier one now)
        if (ev.Alive)
        {
            SnapshotBag(server, player, a);
            if (AITestRules.RefreshDue(a.RetGravesAt, now, 0.5f))
            {
                a.RetGravesAt = now;
                if (a.RetGraves == null) a.RetGraves = new HashSet<long>(); else a.RetGraves.Clear();
                foreach (var g in OwnGraves(em, player)) a.RetGraves.Add(GraveId(g));
            }
        }

        if (!a.RetPending) return;
        bool teleporting = ps.HasAnyState(PlayerState.PlayerStateEnum.Teleporting) || ps.IsNextState(PlayerState.PlayerStateEnum.Teleporting);
        bool near = math.distance(pos.xz, a.RetAsks > 0 ? new float2(a.TpX, a.TpZ) : (float2)AIArena.Spot) <= AITestRules.ReturnNear;
        switch (AITestRules.ReturnNext(teleporting, near, now - a.RetSince, now >= a.RetTryAt))
        {
            case AITestRules.ReturnStep.Arrived:
                a.RetPending = false;
                AIPlayerSpikeMod.Log($"TEST-ONLY arena return arrived member={a.Id} at=({pos.x:F1},{pos.z:F1}) seconds={now - a.RetSince:F1} asks={a.RetAsks}");
                break;
            case AITestRules.ReturnStep.GaveUp:
                a.RetPending = false;
                AIPlayerSpikeMod.Log($"TEST-ONLY arena return failed member={a.Id} at=({pos.x:F1},{pos.z:F1}) seconds={now - a.RetSince:F1} asks={a.RetAsks} teleporting={teleporting}");
                AIPlayerSpikeMod.Reply($"[시험용] {a.Name} 시험장으로 되돌리지 못함: {now - a.RetSince:F0}초 동안 순간이동이 {(teleporting ? "끝나지" : "받아들여지지")} 않음(지금 {pos.x:F0},{pos.z:F0})");
                break;
            case AITestRules.ReturnStep.Ask:
                a.RetTryAt = now + AITestRules.ReturnRetry;
                // the next state is locked by the game (the respawn still runs): asked again at the next retry
                if (ps.nextStateLocked) break;
                if (!TeleportTo(server, player, AIArena.Spot, false, now, "/ai arena return", out int2 to))
                {
                    a.RetPending = false;
                    AIPlayerSpikeMod.Log($"TEST-ONLY arena return failed member={a.Id} why='no walkable tile within 3 of the spot ({AIArena.Spot.x},{AIArena.Spot.y})'");
                    AIPlayerSpikeMod.Reply($"[시험용] {a.Name} 시험장으로 되돌리지 못함: 경기장 ({AIArena.Spot.x},{AIArena.Spot.y}) 주변 3칸 안에 걸을 수 있는 칸이 없음");
                    break;
                }
                a.RetAsks++;
                AIPlayerSpikeMod.Log($"TEST-ONLY arena return ask member={a.Id} n={a.RetAsks} to=({to.x},{to.y}) seconds={now - a.RetSince:F1}");
                break;
        }
    }

    private static void SnapshotBag(World server, Entity player, AIAgent a)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = math.min(AIInventory.MainEnd(server, player), buf.Length), n = math.max(0, end - AITestRules.ReturnBagFrom);
        if (a.RetBag == null || a.RetBag.Length != n) a.RetBag = new ContainedObjectsBuffer[n];
        for (int i = 0; i < n; i++) a.RetBag[i] = buf[AITestRules.ReturnBagFrom + i];
    }

    private static long GraveId(Entity e) => ((long)e.Index << 32) | (uint)e.Version;

    // The graves claimed by this player's guid (the game makes one at each down of a player).
    private static List<Entity> OwnGraves(EntityManager em, Entity player)
    {
        var l = new List<Entity>();
        if (!em.HasComponent<PlayerGhost>(player)) return l;
        var guid = em.GetComponentData<PlayerGhost>(player).playerGuid;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGraveCD>(), ComponentType.ReadOnly<ClaimedByPlayerGuidCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
            foreach (var e in ents) if (em.GetComponentData<ClaimedByPlayerGuidCD>(e).playerGuid == guid) l.Add(e);
        return l;
    }

    // The member's own grave of this down is removed and the bag slots from 10 on are written back as they were alive.
    // 검수 반영 G1: this down's grave = the own grave within 3 tiles of where it fell that was not there while the
    // member was alive (AITestRules.PickGrave). Earlier graves (from before the switch, from another down) stay. When
    // it cannot be told (the graves were never read alive, or two new ones) nothing is removed and nothing put back.
    private static void RestoreAfterDown(World server, Entity player, AIAgent a)
    {
        var em = server.EntityManager;
        var own = OwnGraves(em, player);
        var list = new List<(long id, float dist)>();
        foreach (var e in own) list.Add((GraveId(e), math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, new float2(a.RetDownX, a.RetDownZ))));
        var pick = AITestRules.PickGrave(list, a.RetGraves, out int at);
        int put = 0, graves = pick == AITestRules.GravePick.One ? 1 : 0;
        // without a bag taken alive (turned on while down) the grave is left: the items are only there
        bool restore = AITestRules.ReturnRestoresBag(pick == AITestRules.GravePick.One, a.RetBag != null);
        if (restore)
        {
            em.DestroyEntity(own[at]);
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
            for (int i = 0; i < a.RetBag.Length && AITestRules.ReturnBagFrom + i < buf.Length; i++)
            {
                if (a.RetBag[i].objectID != ObjectID.None) put++;
                buf[AITestRules.ReturnBagFrom + i] = a.RetBag[i];
            }
        }
        // pick: one = this down's grave found · none = no new grave near · unknown / many = not told apart (left alone)
        AIPlayerSpikeMod.Log($"TEST-ONLY arena return bag member={a.Id} graves={graves} restored={(restore ? "yes" : "no")} items={put} down=({a.RetDownX:F1},{a.RetDownZ:F1}) pick={pick.ToString().ToLowerInvariant()} own={own.Count} snapshot={(a.RetBag != null ? "yes" : "no")}");
        if (pick == AITestRules.GravePick.Unknown || pick == AITestRules.GravePick.Many)
            AIPlayerSpikeMod.Reply($"[시험용] {a.Name} 되살리기: 이번 쓰러짐의 무덤을 가릴 수 없어({(pick == AITestRules.GravePick.Many ? "새 무덤이 둘 이상" : "쓰러지기 전 무덤 목록이 없음")}) 무덤과 가방을 건드리지 않음 — 물품은 무덤에 있음");
    }

    private static void NoDeathCommand(World server, Entity player, string[] parts, float now)
    {
        var a = AIAgent.Cur;
        if (parts.Length != 3 || !AITestRules.OnOff(parts[2], out bool on)) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> nodeath on|off (쓰러지지 않음, 피해는 그대로)"); return; }
        if (on && !server.EntityManager.HasBuffer<NewConditionsBuffer>(player)) { AIPlayerSpikeMod.Reply("[시험용] 조건 버퍼 없음"); return; }
        a.NoDeath = on;
        if (on) { a.NoDeathAt = now; GiveNoDeath(server.EntityManager, player); }
        else TakeNoDeath(server, player);
        AIPlayerSpikeMod.Log($"TEST-ONLY nodeath state={(on ? "on" : "off")} member={a.Id} condition=CheatDeath value={AITestRules.NoDeathValue} seconds={AITestRules.NoDeathSeconds:F0} refresh={AITestRules.NoDeathRefresh:F0}");
        AIPlayerSpikeMod.Reply(on
            ? $"[시험용] {a.Name} 쓰러지지 않음 켬: 체력이 0이 될 때 최대의 20%로 되돌아옴(피해는 그대로 들어옴, 벽에 갇혀 죽는 것은 못 막음). 끄기: /ai {a.Id} nodeath off"
            : $"[시험용] {a.Name} 쓰러지지 않음 끔");
    }

    private static void InvincibleCommand(World server, Entity player, string[] parts)
    {
        var a = AIAgent.Cur;
        if (parts.Length != 3 || !AITestRules.OnOff(parts[2], out bool on)) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> invincible on|off (피해 0)"); return; }
        if (!SetInvincible(server.EntityManager, player, on)) { AIPlayerSpikeMod.Reply("[시험용] 이 캐릭터는 무적 컴포넌트(PlayerInvincibilityCD)가 없음"); return; }
        a.Invincible = on;
        AIPlayerSpikeMod.Log($"TEST-ONLY invincible state={(on ? "on" : "off")} member={a.Id}");
        AIPlayerSpikeMod.Reply(on
            ? $"[시험용] {a.Name} 무적 켬: 피해 0. 켜져 있는 동안 든 물품·방어구 내구가 줄지 않고, 갇힘 해소가 멈춤(벽 속에 들어가면 꺼내지지 않음). 끄기: /ai {a.Id} invincible off"
            : $"[시험용] {a.Name} 무적 끔");
    }

    // /ai hostsafe on|off (not a member's command)
    public static void HostSafeCommand(World server, string[] parts)
    {
        if (parts.Length != 3 || !AITestRules.OnOff(parts[2], out bool on)) { AIPlayerSpikeMod.Reply($"[시험용] 호스트 보호 지금 {(_hostSafe ? "켜짐" : "꺼짐")}. 사용법: /ai hostsafe on|off (호스트 피해 0)"); return; }
        var em = server.EntityManager;
        // 검수 반영 1: on = the host found now is kept; off = the flag is taken back from the entity kept at "on"
        Entity was = _hostSafeAt;
        if (on)
        {
            Entity h = AIBody.HostEntity(server);
            if (h == Entity.Null || !SetInvincible(em, h, true)) { AIPlayerSpikeMod.Reply("[시험용] 호스트 플레이어(무적 컴포넌트)를 찾지 못함"); return; }
            if (_hostSafe && was != h) SetInvincible(em, was, false);   // on again for another entity: the earlier one is let go
            _hostSafe = true; _hostSafeAt = h;
        }
        else
        {
            if (!_hostSafe) { AIPlayerSpikeMod.Reply("[시험용] 호스트 보호 이미 꺼짐"); return; }
            SetInvincible(em, was, false);
            _hostSafe = false; _hostSafeAt = Entity.Null;
        }
        Entity t = on ? _hostSafeAt : was;
        using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"TEST-ONLY hostsafe state={(on ? "on" : "off")} target={t.Index}:{t.Version}");
        AIPlayerSpikeMod.Reply(on
            ? "[시험용] 호스트 보호 켬: 호스트 피해 0. 켜져 있는 동안 호스트의 내구가 줄지 않고 갇힘 해소가 멈춤. 끄기: /ai hostsafe off"
            : "[시험용] 호스트 보호 끔");
    }

    // Every state off. server == null: nothing to write to (the world is gone). worldGone: the hosted game was left —
    // what belongs to that world (made-enemy list, teleport targets, scene marks, the switch flags) is forgotten too.
    private static void Reset(World server, string why, bool worldGone = false)
    {
        bool any = _upperCmdOff || _hostSafe || AIArena.Keep || AITestScript.Running;
        AITestScript.Stop(why);
        // through SetUpper: the switch back on is logged and the off time is forgotten for every member (검수 반영 5)
        // 재검수 R7: the world left = the file switch is forgotten too, through SetUpper (off by upper.off, the log had no
        // "upper state=on" line for the leave and the off time was not forgotten)
        SetUpper(worldGone ? false : _switchOn, false, worldGone ? false : _upperFileOff, why);
        AIArena.KeepOff(why, worldGone);
        // nodeath / invincible / hostsafe: the condition and the flag are taken back while the world is there
        foreach (var a in AIAgent.All)
        {
            if (worldGone) a.TestTpSet = false;
            if (a.ArenaReturn) { any = true; a.ArenaReturn = false; a.RetHpDown = false; a.RetDown = false; a.RetPending = false; a.RetBag = null; a.RetGraves = null; a.RetEarlier = null; a.RetGravesAt = -10f; }
            if (!a.NoDeath && !a.Invincible) continue;
            any = true;
            Entity p = server != null && AIPlayerSpikeMod.IsJoined(a) ? AIPlayerSpikeMod.ServerPlayerOf(a) : Entity.Null;
            if (p != Entity.Null)
            {
                try { if (a.NoDeath) TakeNoDeath(server, p); if (a.Invincible) SetInvincible(server.EntityManager, p, false); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("test states: reset failed", e); }
            }
            a.NoDeath = false; a.Invincible = false;
        }
        if (_hostSafe)
        {
            if (server != null) { try { SetInvincible(server.EntityManager, _hostSafeAt, false); } catch (Exception e) { AIPlayerSpikeMod.LogError("test states: host reset failed", e); } }
            _hostSafe = false; _hostSafeAt = Entity.Null;
        }
        if (worldGone) { _switchOn = false; _upperFileOff = false; _sceneBegan.Clear(); }
        if (any) using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"TEST-ONLY reset why='{why}': the test states that stay on are off");
    }

    private static void SetUpper(bool switchOn, bool cmdOff, bool fileOff, string source)
    {
        bool was = UpperOff;
        _switchOn = switchOn; _upperCmdOff = cmdOff; _upperFileOff = fileOff;
        bool off = UpperOff;
        if (off == was) return;
        int dropped = 0;
        foreach (var a in AIAgent.All)
            using (AIAgent.Enter(a))
            {
                try
                {
                    if (off) { if (AIPlanner.DropRequestForUpperOff()) dropped++; }
                    else AIPlanner.ForgetUpperOffTime();   // 검수 반영 5: nothing of the off time rides on the first report
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("upper switch: drop failed", e); }
            }
        using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"TEST-ONLY upper state={(off ? "off" : "on")} source='{source}' dropped={dropped}");
    }

    // ------------------------------------------------------------------ scene marks (치트모드-전투보완 7)

    private static readonly Dictionary<string, float> _sceneBegan = new Dictionary<string, float>();

    // /ai mark begin|end <name> (not a member's command)
    public static void MarkCommand(World server, string[] parts)
    {
        var w = new List<string>(); for (int i = 2; i < parts.Length; i++) w.Add(parts[i]);
        if (!AITestRules.ParseMark(w, out bool begin, out string name)) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai mark begin|end <이름> (이름은 글자·숫자·_-. 40자까지, 띄어쓰기 없음)"); return; }
        Mark(server, begin, name);
    }

    // Also the "mark" line of a command script (AITestScript).
    public static void Mark(World server, bool begin, string name)
    {
        float now = Time.realtimeSinceStartup;
        long tick = -1;
        try
        {
            using (var q = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
                if (q.CalculateEntityCount() == 1) { var t = q.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick; if (t.IsValid) tick = t.TickIndexForValidTick; }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scene mark: server tick not read", e); }
        float dur = -1f;
        if (begin) _sceneBegan[name] = now;
        else if (_sceneBegan.TryGetValue(name, out float t0)) { dur = now - t0; _sceneBegan.Remove(name); }
        // outside a character scope: the line carries no "@name" (one scene for every member)
        using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(AITestRules.SceneLine(begin, name, DateTime.Now, tick, dur));
        AIPlayerSpikeMod.Reply(begin ? $"[시험용] 장면 '{name}' 시작 표식" : dur >= 0f ? $"[시험용] 장면 '{name}' 끝 표식({dur:F1}초)" : $"[시험용] 장면 '{name}' 끝 표식(시작 표식 없음)");
    }

    // /ai upper [off|on] (not a member's command: one switch for everyone)
    public static void UpperCommand(string[] parts)
    {
        string w = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";
        if (w == "off" || w == "끔" || w == "on" || w == "켬")
        {
            bool off = w == "off" || w == "끔";
            SetUpper(AIBody.TestCommandsOn, off, _upperFileOff, "/ai upper");
            if (!off && _upperFileOff) AIPlayerSpikeMod.Reply("[시험용] 위쪽 LLM: 명령은 켬이지만 AIPlayers 폴더에 upper.off 파일이 있어 계속 꺼짐(파일을 지우면 켜짐)");
            else AIPlayerSpikeMod.Reply(off
                ? "[시험용] 위쪽 LLM 끔: 모든 AI의 상위 계획 호출을 막고 그동안의 보고는 버림. 행동 판단과 /ai goal은 그대로. 켜기: /ai upper on"
                : "[시험용] 위쪽 LLM 켬");
        }
        else AIPlayerSpikeMod.Reply($"[시험용] 위쪽 LLM 지금 {(UpperOff ? "꺼짐" : "켜짐")}(명령 {(_upperCmdOff ? "끔" : "켬")}, upper.off 파일 {(_upperFileOff ? "있음" : "없음")}). 사용법: /ai upper off|on");
    }

    // ------------------------------------------------------------------ commands

    public static void Command(World server, Entity player, string arg, string[] parts)
    {
        float now = Time.realtimeSinceStartup;
        if (arg == "nodeath") NoDeathCommand(server, player, parts, now);
        else if (arg == "invincible") InvincibleCommand(server, player, parts);
        else if (arg == "hold") Hold(server, player, parts, now);
        else if (arg == "tp") Teleport(server, player, parts, now);
    }

    private static void Hold(World server, Entity player, string[] parts, float now)
    {
        var a = AIAgent.Cur;
        string w = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";
        bool on;
        if (w == "") on = !a.Hold;
        else if (w == "on" || w == "켬") on = true;
        else if (w == "off" || w == "끔") on = false;
        else { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> hold [on|off] (없으면 켜고 끄기를 바꿈)"); return; }
        if (on == a.Hold) { AIPlayerSpikeMod.Reply($"[시험용] {a.Name} 정지(hold) 이미 {(on ? "켜짐" : "꺼짐")}"); return; }
        a.Hold = on;
        if (on)
        {
            AIBody.Stop(server, player, now, "/ai hold", hard: true);
            AIBrain.CancelPendingChoices("/ai hold");
            AIPlanner.DropRequestForHold("/ai hold");
            AIPlayerSpikeMod.Log($"TEST-ONLY hold ON: {a.Name}: no upper reports, no automatic actions; running skill stopped, request in flight dropped (goal kept: '{AIBrain.Goal.Text}')");
            AIPlayerSpikeMod.Reply($"[시험용] {a.Name} 정지(hold) 켬: 상위 계획 호출과 자동 행동을 멈춤. 풀기: /ai {a.Id} hold off");
        }
        else
        {
            AIBrain.ForgetPlace("정지(hold) 풀림");
            AIPlayerSpikeMod.Log($"TEST-ONLY hold OFF: {a.Name}: deciding again from the current facts (goal '{AIBrain.Goal.Text}')");
            AIPlayerSpikeMod.Reply($"[시험용] {a.Name} 정지(hold) 끔: 지금 상황에서 다시 판단");
        }
    }

    private static void Teleport(World server, Entity player, string[] parts, float now)
    {
        // 폭발 벽 F3: no teleport while the detonation lock holds (the game moves the body ~6 s later; it would stay in the reach)
        if (AIDetonate.Locked) { AIPlayerSpikeMod.Log("DETONATE refused tp (lock)"); AIPlayerSpikeMod.Reply("[시험용] 시한 잠금 중(폭발 벽에서 물러나는 중) — 물러난 뒤 다시"); return; }
        const string usage = "[시험용] 사용법: /ai <멤버> tp <x> <z> · /ai <멤버> tp host (좌표 ~N = AI 기준, ±1000000 안)";
        var a = AIAgent.Cur;
        var em = server.EntityManager;
        if (!em.HasComponent<PlayerState.PlayerStateCD>(player) || !em.HasComponent<PlayerState.TeleportingStateCD>(player))
        {
            AIPlayerSpikeMod.Reply("[시험용] 이 캐릭터는 순간이동 상태가 없음");
            return;
        }
        if (em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0)
        {
            AIPlayerSpikeMod.Reply($"[시험용] {a.Name}이(가) 쓰러져 있어 순간이동하지 않음");
            return;
        }
        int2 me = AIBody.TileOf(AIBody.Pos(server, player));
        int2 aim;
        string what;
        if (parts.Length == 3 && parts[2].Equals("host", StringComparison.OrdinalIgnoreCase))
        {
            aim = AIBody.TileOf(AIBody.HostPosition(server, player));
            what = "호스트 옆";
        }
        else
        {
            var args = new List<string>();
            for (int i = 2; i < parts.Length; i++) args.Add(parts[i]);
            if (args.Count != 2 || !AITestWorldEdit.Pos(args, 0, me, out aim)) { AIPlayerSpikeMod.Reply(usage); return; }
            what = $"({aim.x},{aim.y})";
        }
        bool host = what == "호스트 옆";
        if (!TeleportTo(server, player, aim, host, now, "/ai tp", out int2 to))
        {
            // no walkable tile (a wall block, an unloaded area): the game would treat the body as stuck there and send it
            // to the core spawn (live check: a death and respawn at (0,-0.1)), so do not teleport
            AIPlayerSpikeMod.Log($"TEST-ONLY tp: {a.Name} refused: no walkable tile within 3 of {what} ({aim.x},{aim.y})");
            AIPlayerSpikeMod.Reply($"[시험용] 순간이동 안 함: {what} ({aim.x},{aim.y}) 주변 3칸 안에 걸을 수 있는 칸이 없음(벽 속이거나 아직 읽지 않은 곳). " + usage.Substring("[시험용] ".Length));
            return;
        }
        AIPlayerSpikeMod.Log($"TEST-ONLY tp: {a.Name} from ({me.x},{me.y}) to ({to.x},{to.y}) for {what}; skill stopped, choices dropped, decisions wait for the arrival");
        AIPlayerSpikeMod.Reply($"[시험용] {a.Name} 순간이동 {what} → ({to.x},{to.y}), 약 6초");
    }

    // The teleport itself (/ai tp, and the way back of /ai arena return): to the nearest walkable tile within 3 of aim
    // (skipCenter: not the tile itself). False = no such tile, nothing done. The brain waits for arrival (TpPending, BlocksBrain).
    private static bool TeleportTo(World server, Entity player, int2 aim, bool skipCenter, float now, string why, out int2 to)
    {
        var a = AIAgent.Cur;
        var em = server.EntityManager;
        to = NearestWalkable(server, aim, skipCenter, out bool found);
        if (!found) return false;
        // Stop the skill and cancel the preparation and held choice from the old place.
        AIBody.Stop(server, player, now, why, hard: true);
        AIBrain.CancelPendingChoices(why);
        // the game's own player teleport, as /ai arena go (AIArena.Go)
        var ps = em.GetComponentData<PlayerState.PlayerStateCD>(player);
        ps.SetNextState(PlayerState.PlayerStateEnum.Teleporting, true);
        em.SetComponentData(player, ps);
        var ts = em.GetComponentData<PlayerState.TeleportingStateCD>(player);
        ts.targetPosition = new Vector3(to.x, 0f, to.y);
        em.SetComponentData(player, ts);
        a.TpPending = true; a.TpX = to.x; a.TpZ = to.y; a.TpSince = now;
        NoteTeleport(to);
        return true;
    }

    // The tile a test teleport of the member in scope aims at (also /ai arena go), for the script's "wait tp".
    internal static void NoteTeleport(int2 to) { var a = AIAgent.Cur; a.TestTpSet = true; a.TestTpX = to.x; a.TestTpZ = to.y; }

    // The nearest walkable tile within 3 (ring by ring, AITestRules.NearestWalkable). With skipCenter the center itself
    // is left out (the host stands there). The one rule of every test teleport: /ai tp, /ai arena return and — 실기 1판
    // D1 — /ai hostto x z (the host was sent into a wall tile and killed by the game's stuck resolve).
    internal static int2 NearestWalkable(World server, int2 p, bool skipCenter, out bool found)
    {
        var tr = new AITileReader(server);
        var t = AITestRules.NearestWalkable((x, z) => tr.Walkable(new int2(x, z)), p.x, p.y, AITestRules.TeleportNear, skipCenter, out found);
        return new int2(t.x, t.z);
    }
}
